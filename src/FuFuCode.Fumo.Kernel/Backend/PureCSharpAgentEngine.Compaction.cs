using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;


using FuFuCode.Core.Diagnostics;

namespace FuFuCode.Core.Backend;

/// <summary>显式上下文压缩的结构化结果（区分真实无需压缩、失败原因与结构化回退）。</summary>
public sealed record CompactionOutcome(
    bool Compacted,
    int BeforeMessages,
    int AfterMessages,
    long BeforeChars,
    long AfterChars,
    string? FailureReason = null,
    bool UsedDeterministicFallback = false);

public sealed partial class PureCSharpAgentEngine
{
    private static readonly TimeSpan NormalSummaryTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan AggressiveSummaryTimeout = TimeSpan.FromSeconds(45);

    /// <summary>主动触发一次上下文压缩（供 /compact 等显式命令使用）。</summary>
    public async Task<(bool Compacted, int BeforeMessages, int AfterMessages, long BeforeChars, long AfterChars)> CompactNowAsync(
        string? modelId = null,
        bool aggressive = false,
        CancellationToken cancellationToken = default)
    {
        var outcome = await CompactNowDetailedAsync(modelId, aggressive, cancellationToken).ConfigureAwait(false);
        return (outcome.Compacted, outcome.BeforeMessages, outcome.AfterMessages, outcome.BeforeChars, outcome.AfterChars);
    }

    /// <summary>
    /// 主动触发一次上下文压缩并返回结构化结果（区分“无需压缩”与摘要失败/异常），
    /// 供 /compact 与 /compact force 使用。大历史在手动压缩下最多连续推进 4 轮，
    /// 避免单次 transcriptBudget 只消化冰山一角；aggressive 模式下摘要模型超时/失败时自动退回确定性结构化摘要。
    /// </summary>
    public async Task<CompactionOutcome> CompactNowDetailedAsync(
        string? modelId = null,
        bool aggressive = false,
        CancellationToken cancellationToken = default)
    {
        await _turnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var effectiveModel = modelId ?? _modelId;
            await ResolveContextTokensAsync(effectiveModel, cancellationToken).ConfigureAwait(false);
            var beforeMessages = _history.Count;
            var beforeChars = TotalChars(_history);

            var compactedAny = false;
            var usedFallback = false;
            string? failureReason = null;
            var limit = _contextResolved ? _resolvedContextTokens : null;
            var targetChars = limit is { } context
                ? (long)(context * (aggressive ? 0.25 : 0.45) * 3)
                : (aggressive ? 60_000 : 180_000);

            const int maxPasses = 4;
            for (var pass = 0; pass < maxPasses; pass++)
            {
                var passBeforeChars = TotalChars(_history);
                var step = await CompactCoreAsync(
                    _history, effectiveModel, cancellationToken,
                    force: true,
                    aggressive: aggressive,
                    allowDeterministicFallback: aggressive,
                    adaptiveClip: true,
                    summaryTimeout: aggressive ? AggressiveSummaryTimeout : NormalSummaryTimeout).ConfigureAwait(false);
                if (!step.Compacted)
                {
                    if (!compactedAny) failureReason = step.FailureReason;
                    break;
                }
                compactedAny = true;
                usedFallback |= step.UsedDeterministicFallback;
                _compactionDeferred = true;
                var passAfterChars = TotalChars(_history);
                if (passAfterChars <= targetChars || passAfterChars >= passBeforeChars)
                    break;
            }

            return new CompactionOutcome(
                compactedAny,
                beforeMessages,
                _history.Count,
                beforeChars,
                TotalChars(_history),
                compactedAny ? null : failureReason,
                usedFallback);
        }
        finally
        {
            _turnGate.Release();
        }
    }

    /// <summary>
    /// 请求前准备：按“模型真实窗口 × 实际 prompt tokens”判断是否需要压缩。
    /// 窗口未知时才退回到物理字符保护；不再用 400k 字符猜测所有模型。
    /// </summary>
    private async Task PrepareRequestAsync(string? modelId, CancellationToken cancellationToken)
    {
        if (_compactionDeferred) return;

        var limit = await ResolveContextTokensAsync(modelId, cancellationToken).ConfigureAwait(false);
        if (limit is > 0)
        {
            // 真实窗口来自模型目录解析；只上报已知值，未知时保持无标签。
            using var windowSpan = PerfTracer.Step("context.window", "tokens", PerfTracer.Invariant(limit.Value));
        }
        var chars = TotalChars(_history);
        bool needed;
        if (limit is > 0)
        {
            // 已知窗口：优先用上一次真实 usage。恢复的历史没有 usage 时，
            // 用 chars/2 的保守估算（中英混排下不会低估太多），宁可提前压缩也不让请求超限。
            var estimate = _lastPromptTokens > 0 ? _lastPromptTokens : chars / 2;
            needed = estimate >= limit.Value * CompactionThreshold;
        }
        else
        {
            needed = chars >= PhysicalHistoryChars;
        }

        if (!needed) return;
        if (await CompactIfNeededAsync(_history, modelId, cancellationToken, force: true)
                .ConfigureAwait(false))
            _compactionDeferred = true;
    }

    private void OnModelUsage(PureUsage usage)
    {
        _lastPromptTokens = usage.InputTokens
                            ?? (usage.TotalTokens is { } total && usage.OutputTokens is { } output
                                ? total - output
                                : 0);
        _compactionDeferred = false;
    }

    private async Task<long?> ResolveContextTokensAsync(string? modelId, CancellationToken cancellationToken)
    {
        if (ContextLengthResolver is null) return null;
        if (_contextResolved && string.Equals(_resolvedContextModel, modelId, StringComparison.Ordinal))
            return _resolvedContextTokens;

        try
        {
            _resolvedContextTokens = await ContextLengthResolver(modelId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // 目录查询失败不应影响主回合；退回物理保护。
            _resolvedContextTokens = null;
        }
        _resolvedContextModel = modelId;
        _contextResolved = true;
        return _resolvedContextTokens;
    }

    private async Task<bool> RecoverFromContextOverflowAsync(string? modelId, CancellationToken cancellationToken)
    {
        var beforeChars = TotalChars(_history);
        bool compacted;
        try
        {
            compacted = await CompactIfNeededAsync(_history, modelId, cancellationToken,
                force: true, aggressive: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
        if (!compacted) return false;
        // The compaction result is authoritative: ledger/pinned inserts can keep the
        // message count flat. Require a real byte reduction before retrying the request.
        var afterChars = TotalChars(_history);
        _compactionDeferred = true;
        return afterChars < beforeChars;
    }

    private static long TotalChars(List<PureAgentMessage> history)
    {
        long total = 0;
        foreach (var message in history) total += SizeOf(message);
        return total;
    }

    private async Task<bool> CompactIfNeededAsync(List<PureAgentMessage> history, string? modelId,
        CancellationToken cancellationToken, bool force = false, bool aggressive = false)
    {
        var result = await CompactCoreAsync(
            history, modelId, cancellationToken,
            force: force,
            aggressive: aggressive,
            allowDeterministicFallback: false,
            adaptiveClip: false,
            summaryTimeout: NormalSummaryTimeout).ConfigureAwait(false);
        return result.Compacted;
    }

    private readonly record struct CompactionPassResult(bool Compacted, string? FailureReason = null, bool UsedDeterministicFallback = false);

    private async Task<CompactionPassResult> CompactCoreAsync(List<PureAgentMessage> history, string? modelId,
        CancellationToken cancellationToken, bool force, bool aggressive, bool allowDeterministicFallback,
        bool adaptiveClip, TimeSpan? summaryTimeout)
    {
        var limit = _contextResolved ? _resolvedContextTokens : null;
        // 压缩窗口同样按真实窗口缩放：未知时才使用固定的保守窗口。
        var keepRecent = aggressive ? Math.Max(1, Parameters.RecentMessages / 2) : Parameters.RecentMessages;
        var keepRecentChars = limit is { } context
            ? (long)(context * (aggressive ? 0.08 : 0.15) * 3)
            : (aggressive ? 30_000 : 120_000);
        // 摘要输入上限控制在 120k 字符以内，避免单次摘要 prompt 过大触发中转网关读超时。
        var transcriptBudget = limit is { } contextBudget
            ? Math.Clamp((long)(contextBudget * 0.25 * 3), 30_000, 120_000)
            : 60_000;
        // 摘要输入必须逐条截断：单个超大工具结果若原样渲染，会永久挤不进 transcriptBudget，
        // 导致 coveredThrough 停在它之前、整个大组被原样保留，尾预算形同虚设。
        // 仅在手动 /compact force（allowDeterministicFallback）下进一步收紧单条截断，
        // 保持自动 overflow 恢复与 Case02/Case06 的 6000/800 截断语义一致。
        var summaryContentChars = allowDeterministicFallback ? 2_000 : 6_000;
        var summaryArgumentsChars = allowDeterministicFallback ? 400 : 800;

        var total = TotalChars(history);
        if (history.Count <= keepRecent + 1) return new(false);
        if (!force && total <= PhysicalHistoryChars) return new(false);

        var system = history.Count > 0 && history[0].Role == PureAgentRole.System ? history[0] : null;
        var start = system is null ? 0 : 1;

        // 用户指令是最容易在压缩中丢失、又最昂贵的信息：目标与硬约束一旦丢失，
        // 后续所有工作都会偏离。它们在预算内逐字保留，不交给摘要模型改写。
        var pinned = FindPinnedInstructions(history, start);

        var groups = NativeHistoryGroups.Enumerate(history, start);
        if (groups.Count < 2) return new(false);
        if (groups.Any(group => !group.Complete))
            return new(false, "历史中存在未配对的工具调用记录，暂无法安全压缩。");
        // 至少保留最新完整组；该组自身超预算时也不拆开工具配对。
        var firstRecentGroup = groups.Count - 1;
        long recentChars = groups[firstRecentGroup].Characters;
        var recentCount = groups[firstRecentGroup].End - groups[firstRecentGroup].Start;
        while (firstRecentGroup > 1)
        {
            var previous = groups[firstRecentGroup - 1];
            if (recentCount + previous.End - previous.Start > keepRecent ||
                recentChars + previous.Characters > keepRecentChars) break;
            firstRecentGroup--;
            recentChars += previous.Characters;
            recentCount += previous.End - previous.Start;
        }
        if (adaptiveClip && firstRecentGroup > 0)
        {
            var candidateMessages = groups[firstRecentGroup - 1].End - start;
            if (candidateMessages > 16)
            {
                // 手动 /compact 面对几百条超大历史时，按候选条数自适应收紧单条截断，
                // 让 1~2 次流式摘要调用就能消化整段积压，而不是反复发多次大请求。
                var targetPerMessage = (int)Math.Clamp(transcriptBudget / Math.Max(1, candidateMessages) - 64, 320, summaryContentChars);
                summaryContentChars = Math.Min(summaryContentChars, targetPerMessage);
                summaryArgumentsChars = Math.Min(summaryArgumentsChars, Math.Clamp(targetPerMessage / 2, 160, summaryArgumentsChars));
            }
        }
        // Summary coverage is a prefix of complete groups. A group is retired only when its
        // entire transcript fit the budget; an oversized group and every later message stay live.
        var coveredThrough = start;
        var transcript = new StringBuilder();
        var filesTouched = new List<string>();
        var commands = new List<(string Command, string? ExitCode)>();
        var pendingCommands = new Dictionary<string, int>(StringComparer.Ordinal);
        var failedTools = 0;
        foreach (var group in groups.Take(firstRecentGroup))
        {
            // Cost the group before rendering so one oversized group cannot build an
            // unbounded string. The estimate and the renderer must count the same fields.
            long groupCost = 0;
            for (var i = group.Start; i < group.End; i++)
            {
                var message = history[i];
                groupCost += message.Role.ToString().Length + 2 +
                             ClipForSummary(message.Content ?? string.Empty, summaryContentChars).Length +
                             Environment.NewLine.Length;
                if (message.ToolCalls is { Count: > 0 } calls)
                {
                    foreach (var call in calls)
                        groupCost += "  [tool_call] ".Length + call.Name.Length + 1 +
                                     ClipForSummary(call.ArgumentsJson, summaryArgumentsChars).Length +
                                     Environment.NewLine.Length;
                }
            }
            if (transcript.Length + groupCost > transcriptBudget) break;

            for (var i = group.Start; i < group.End; i++)
            {
                var message = history[i];
                // ToolCallId is scoped to one assistant tool-call batch, not the whole history.
                if (message.Role != PureAgentRole.Tool) pendingCommands.Clear();
                transcript.Append(message.Role).Append(": ").AppendLine(
                    ClipForSummary(message.Content ?? string.Empty, summaryContentChars));
                if (message.ToolCalls is { Count: > 0 } calls)
                {
                    foreach (var call in calls)
                    {
                        CollectTouchedFile(call, filesTouched);
                        CollectCommand(call, commands, pendingCommands);
                        transcript.Append("  [tool_call] ").Append(call.Name).Append(' ')
                            .AppendLine(ClipForSummary(call.ArgumentsJson, summaryArgumentsChars));
                    }
                }
                if (message.Role == PureAgentRole.Tool && message.Content is { Length: > 0 } toolText)
                {
                    if (toolText.Contains("tool_use_error", StringComparison.Ordinal)) failedTools++;
                    if (message.ToolCallId is { } id && pendingCommands.Remove(id, out var commandIndex))
                        commands[commandIndex] = (commands[commandIndex].Command, TryReadExitCode(toolText));
                }
            }
            coveredThrough = group.End;
        }

        var omitted = coveredThrough - start;
        if (omitted == 0)
        {
            if (allowDeterministicFallback && firstRecentGroup > 0)
            {
                // /compact force 兜底：若最旧整组仍大于单次摘要文本预算，按确定性台账直接收束早先完整组。
                coveredThrough = groups[firstRecentGroup - 1].End;
                omitted = coveredThrough - start;
                for (var i = start; i < coveredThrough; i++)
                {
                    var message = history[i];
                    if (message.Role != PureAgentRole.Tool) pendingCommands.Clear();
                    if (message.ToolCalls is { Count: > 0 } calls)
                    {
                        foreach (var call in calls)
                        {
                            CollectTouchedFile(call, filesTouched);
                            CollectCommand(call, commands, pendingCommands);
                        }
                    }
                    if (message.Role == PureAgentRole.Tool && message.Content is { Length: > 0 } toolText)
                    {
                        if (toolText.Contains("tool_use_error", StringComparison.Ordinal)) failedTools++;
                        if (message.ToolCallId is { } id && pendingCommands.Remove(id, out var commandIndex))
                            commands[commandIndex] = (commands[commandIndex].Command, TryReadExitCode(toolText));
                    }
                }
            }
            else
            {
                return new(false, "最旧的消息组体积超过单次摘要预算，未修改历史；请改用 /compact force 强制压缩。");
            }
        }

        var fileHint = filesTouched.Count > 0
            ? $"涉及文件（按出现顺序，最多 20 个）：{string.Join(", ", filesTouched.Take(20))}"
            : "涉及文件：未从工具调用中识别";

        // 确定性状态台账：这些事实不依赖摘要模型的可靠性，压缩后必须原样存在。
        var ledger = BuildStateLedger(filesTouched, commands, failedTools);

        string summary;
        var usedDeterministicFallback = false;
        if (transcript.Length == 0 && allowDeterministicFallback)
        {
            summary = BuildDeterministicSummary(history, start, coveredThrough, omitted, fileHint, ledger,
                "最旧消息组超过单次摘要预算");
            usedDeterministicFallback = true;
        }
        else
        {
            string? summarizerError = null;
            string? modelSummary = null;
            using var summaryTimeoutCts = summaryTimeout is { } st && st > TimeSpan.Zero
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : null;
            if (summaryTimeoutCts is not null && summaryTimeout is { } timeoutSpan)
                summaryTimeoutCts.CancelAfter(timeoutSpan);
            var summaryToken = summaryTimeoutCts?.Token ?? cancellationToken;

            try
            {
                // 压缩摘要是一次隐藏的模型调用：优先走流式 + low 推理强度，避免 non-streaming 长时间静默触发网关 502/524 超时。
                using var summarizeSpan = PerfTracer.Step("model.summarize", "omittedMessages", PerfTracer.Invariant(omitted));
                var summaryRequest = new PureModelRequest(
                    new[]
                    {
                        new PureAgentMessage(PureAgentRole.System,
                            "你是编码 Agent 的上下文压缩器。把以下对话压缩为可继续工作的交接摘要。" +
                            "必须按以下标题输出，信息不足时写“无”，不要编造：\n" +
                            "## 1. 用户目标与硬约束\n逐条列出，用户明确给出的路径/命名/格式/禁止事项保留原文。\n" +
                            "## 2. 已完成工作\n已创建/修改/删除的文件，以及每个文件的关键改动点。\n" +
                            "## 3. 关键决策与理由\n选择了什么方案，放弃了什么，为什么。\n" +
                            "## 4. 错误与修复\n遇到的报错、失败命令、被拒绝的工具调用，以及是否已修复。\n" +
                            "## 5. 验证状态\n实际运行过的测试/命令及结果；未验证项必须明确标注。\n" +
                            "## 6. 待办与下一步\n按优先级列出未完成项与下一步动作。\n" +
                            "## 7. 关键事实\n继续工作所需的符号名、行号、接口签名、数据形状；只写已经确认过的事实。\n" +
                            "只输出摘要，不要评论，不要使用代码块包裹整个答复。"),
                        new PureAgentMessage(PureAgentRole.User,
                            $"{fileHint}\n{ledger}\n\n--- 对话记录 ---\n{transcript}")
                    },
                    Array.Empty<string>(), modelId, ReasoningEffort: "low");
                var response = _modelClient is IStreamingModelClient streamingClient
                    ? await streamingClient.GenerateStreamingAsync(summaryRequest, ModelStreamCallbacks.None, summaryToken).ConfigureAwait(false)
                    : await _modelClient.GenerateAsync(summaryRequest, summaryToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(response.Text))
                    modelSummary = response.Text;
                else
                    summarizerError = "摘要模型返回了空内容";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                summarizerError = $"摘要模型请求超时（超过 {(int)(summaryTimeout?.TotalSeconds ?? 90)} 秒）";
            }
            catch (Exception ex)
            {
                summarizerError = SummarizeException(ex);
            }

            if (!string.IsNullOrWhiteSpace(modelSummary))
            {
                summary = $"[上下文摘要：早先 {omitted} 条消息已压缩]\n{modelSummary}";
            }
            else if (allowDeterministicFallback)
            {
                summary = BuildDeterministicSummary(history, start, coveredThrough, omitted, fileHint, ledger,
                    summarizerError ?? "摘要模型不可用");
                usedDeterministicFallback = true;
            }
            else
            {
                // The summarizer failed: keep the full history so a later attempt can retry,
                // and surface the actual reason instead of falsely claiming compaction wasn't needed.
                var reason = summarizerError ?? "摘要模型返回空内容";
                return new(false, $"上下文压缩失败：{reason}（历史未修改；可改用 /compact force 按结构化台账强制压缩）。");
            }
        }

        var ids = history.Skip(start).Take(omitted).Select(m => m.EntryId).ToHashSet();
        var covered = Events.Read().Where(e => e.Message is { } m && ids.Contains(m.EntryId)).ToArray();
        if (covered.Length != 0) summary += $"\n[原文：recall from={covered[0].Sequence} to={covered[^1].Sequence}]";
        var note = new PureAgentMessage(PureAgentRole.Assistant, summary);
        // 未决请求保留所属完整批次，允许更晚的组继续被压缩。拿到结果但尚未消费答复时仍需保留。
        var batches = Events.ProtectedBatches();
        var kept = new List<PureAgentMessage>();
        if (batches.Count != 0)
        {
            foreach (var group in groups.TakeWhile(g => g.End <= coveredThrough))
            {
                if (batches.Contains(history[group.Start].EntryId))
                    kept.AddRange(history.GetRange(group.Start, group.End - group.Start));
            }
        }
        kept.AddRange(history.Skip(coveredThrough));

        // 计划是结构化待办，且不在对话文本里——摘要模型看不到它。
        // 压缩后必须原样保留，否则模型会忘记剩余步骤并重复已完成的工作。
        var planSnapshot = CurrentPlanSnippet;

        // 历史是实时列表：压缩结果一次性换入，GetState 不会读到清空到一半的状态。
        lock (_gate)
        {
            history.Clear();
            if (system is not null) history.Add(GenerationPrefix?.Invoke() ?? system);
            history.Add(note);
            // 台账用 Assistant 角色：它是内核自己记录的状态，不是用户新指令，
            // 避免模型把台账内容误当成用户要求。
            history.Add(new PureAgentMessage(PureAgentRole.Assistant, ledger));
            foreach (var instruction in pinned)
            {
                if (!kept.Contains(instruction)) history.Add(instruction);
            }
            if (!string.IsNullOrWhiteSpace(planSnapshot))
                history.Add(new PureAgentMessage(PureAgentRole.Assistant,
                    $"[压缩时保留的计划快照]\n{planSnapshot}"));
            history.AddRange(kept);
            _lastPromptTokens = 0;
            ActivatePendingClient();
            NewGeneration("compact", history, _requestedFrame ?? Events.Frame);
        }
        return new(true, UsedDeterministicFallback: usedDeterministicFallback);
    }

    private static string SummarizeException(Exception ex)
    {
        var msg = ex.GetBaseException().Message?.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (string.IsNullOrWhiteSpace(msg)) return ex.GetType().Name;
        return msg.Length <= 180 ? msg : msg[..180] + "…";
    }

    private static string BuildDeterministicSummary(
        List<PureAgentMessage> history,
        int start,
        int coveredThrough,
        int omitted,
        string fileHint,
        string ledger,
        string fallbackReason)
    {
        var sb = new StringBuilder(2048);
        sb.Append("[上下文摘要（结构化回退）：早先 ").Append(omitted)
          .Append(" 条消息已压缩；原因：").Append(fallbackReason).AppendLine("]");
        sb.AppendLine(fileHint);

        var recentUserNotes = new List<string>(6);
        var recentAssistantNotes = new List<string>(6);
        for (var i = start; i < coveredThrough; i++)
        {
            var m = history[i];
            if (string.IsNullOrWhiteSpace(m.Content)) continue;
            var text = m.Content.Trim();
            if (text.StartsWith("【", StringComparison.Ordinal) ||
                text.StartsWith("[压缩时保留的", StringComparison.Ordinal) ||
                text.StartsWith("[预算提示]", StringComparison.Ordinal))
                continue;
            if (m.Role == PureAgentRole.User)
            {
                if (recentUserNotes.Count == 6) recentUserNotes.RemoveAt(0);
                recentUserNotes.Add(ClipForSummary(text.Replace('\r', ' ').Replace('\n', ' '), 320));
            }
            else if (m.Role == PureAgentRole.Assistant)
            {
                if (recentAssistantNotes.Count == 6) recentAssistantNotes.RemoveAt(0);
                recentAssistantNotes.Add(ClipForSummary(text.Replace('\r', ' ').Replace('\n', ' '), 360));
            }
        }

        if (recentUserNotes.Count > 0)
        {
            sb.AppendLine("## 早先用户指令摘录");
            foreach (var note in recentUserNotes)
                sb.Append("- ").AppendLine(note);
        }
        if (recentAssistantNotes.Count > 0)
        {
            sb.AppendLine("## 早先助手结论摘录");
            foreach (var note in recentAssistantNotes)
                sb.Append("- ").AppendLine(note);
        }
        sb.AppendLine(ledger);
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 摘要输入逐条截断；标记显式给出省略字符数，成本估算与最终渲染共用同一结果。
    /// 只作用于将被摘要替换的前缀，保留尾组的原文不受影响。
    /// </summary>
    private static string ClipForSummary(string text, int max)
    {
        if (text.Length <= max) return text;
        return string.Concat(text.AsSpan(0, max), $"…[truncated {text.Length - max} chars]");
    }

    private static int SizeOf(PureAgentMessage message)
    {
        var size = (message.Content?.Length ?? 0) + (message.ReasoningContent?.Length ?? 0);
        if (message.ToolCalls is { Count: > 0 } calls)
            size += calls.Sum(call => call.ArgumentsJson.Length);
        return size;
    }

    /// <summary>
    /// 收集需要逐字保留的用户指令。
    ///
    /// 只钉住"第一条足够长的用户消息"是不够的：用户常在后续回合追加硬约束
    /// （"不要动 main 分支"、"只用标准库"），这些恰恰是压缩后最容易丢失的信息。
    /// 这里按顺序保留所有用户消息，总量受字符预算约束，不做内容判断——
    /// 判断"哪句重要"需要语义理解，而代码只能保证不丢。
    /// </summary>
    private static List<PureAgentMessage> FindPinnedInstructions(List<PureAgentMessage> history, int start)
    {
        const int budgetChars = 8_000;
        var pinned = new List<PureAgentMessage>();
        var used = 0;
        for (var i = start; i < history.Count; i++)
        {
            var message = history[i];
            if (message.Role != PureAgentRole.User) continue;
            if (string.IsNullOrWhiteSpace(message.Content)) continue;
            var content = message.Content;
            // 跳过内核自己注入的痕迹，否则第二次压缩会把台账/提示当成用户指令。
            // `【…】` 是尾部差量注记（技能/MCP/子代理/计划/工作区）的标记，同样不是用户指令。
            if (content.StartsWith("【", StringComparison.Ordinal)) continue;
            if (content.StartsWith("[上下文摘要", StringComparison.Ordinal)) continue;
            if (content.StartsWith("[压缩时保留的状态台账]", StringComparison.Ordinal)) continue;
            if (content.StartsWith("[预算提示]", StringComparison.Ordinal)) continue;
            if (content.StartsWith("[压缩时保留的计划快照]", StringComparison.Ordinal)) continue;

            if (used + content.Length > budgetChars && pinned.Count > 0) break;
            pinned.Add(message);
            used += content.Length;
        }
        return pinned;
    }

    /// <summary>
    /// 构造确定性状态台账：已改文件、执行过的命令与退出码、失败工具次数。
    /// 摘要模型可能漏项，而这些是继续工作必需的事实，必须由代码保证保留。
    /// </summary>
    private static string BuildStateLedger(List<string> files,
        List<(string Command, string? ExitCode)> commands, int failedTools)
    {
        var builder = new StringBuilder();
        builder.AppendLine("[压缩时保留的状态台账]");
        builder.Append("已改文件：").AppendLine(files.Count == 0
            ? "无（或未识别）"
            : string.Join(", ", files.Take(20)));

        if (commands.Count > 0)
        {
            builder.AppendLine("命令调用及退出码（最近 8 条；未知不代表已执行）：");
            var startIndex = Math.Max(0, commands.Count - 8);
            for (var i = startIndex; i < commands.Count; i++)
            {
                var code = commands[i].ExitCode ?? "未知";
                var value = commands[i].Command;
                var command = value.Length > 160 ? value[..160] + "…" : value;
                builder.Append("- `").Append(command).Append("` → ExitCode ").AppendLine(code);
            }
        }

        builder.Append("失败工具结果：").Append(failedTools).AppendLine(" 次");
        return builder.ToString().TrimEnd();
    }

    private static void CollectCommand(PureToolCall call,
        List<(string Command, string? ExitCode)> commands, Dictionary<string, int> pendingCommands)
    {
        if (!string.Equals(call.Name, "run_command", StringComparison.Ordinal)) return;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(call.ArgumentsJson);
            if (document.RootElement.TryGetProperty("command", out var command) &&
                command.GetString() is { Length: > 0 } value)
            {
                pendingCommands[call.Id] = commands.Count;
                commands.Add((value.Replace('\n', ' '), null));
            }
        }
        catch
        {
            // 参数非法时跳过，不影响压缩。
        }
    }

    /// <summary>从 run_command 结果头部读取退出码（跳过写入隔离/超时横幅行后匹配 `ExitCode: N`）。</summary>
    private static string? TryReadExitCode(string content)
    {
        const string prefix = "ExitCode:";
        var pos = 0;
        for (var lineIndex = 0; lineIndex < 3 && pos < content.Length; lineIndex++)
        {
            var newline = content.IndexOf('\n', pos);
            var end = newline < 0 ? content.Length : newline;
            var line = content.AsSpan(pos, end - pos).TrimEnd('\r');
            if (line.StartsWith(prefix, StringComparison.Ordinal))
            {
                var value = line[prefix.Length..].Trim();
                return value.Length == 0 ? null : value.ToString();
            }
            if (!line.StartsWith("[此命令在写入隔离下执行]", StringComparison.Ordinal) &&
                !line.StartsWith("命令执行超时", StringComparison.Ordinal) &&
                !line.StartsWith("命令在启动阶段超时", StringComparison.Ordinal))
                return null;
            if (newline < 0) break;
            pos = newline + 1;
        }
        return null;
    }

    private static void CollectTouchedFile(PureToolCall call, List<string> files)
    {
        if (call.Name is not ("read_file" or "write_file" or "edit_file")) return;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(call.ArgumentsJson);
            if (!document.RootElement.TryGetProperty("path", out var path)) return;
            if (path.GetString() is not { Length: > 0 } value) return;
            if (!files.Contains(value, StringComparer.OrdinalIgnoreCase)) files.Add(value);
        }
        catch
        {
            // 参数不是合法 JSON 时只跳过文件名提取，不影响压缩本身。
        }
    }

    /// <summary>未配置模型端点时的显式失败客户端；不伪造任何模型回复。</summary>
    private sealed class UnconfiguredModelClient : IPureModelClient
    {
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request,
            CancellationToken cancellationToken = default) =>
            throw new ModelClientException(ModelClientErrorKind.InvalidRequest,
                "未配置模型端点：请在设置中填写 Base URL 与模型后再发送消息。");
    }
}
