using System;
using System.Collections.Generic;
using System.Linq;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App.Views;

/// <summary>仅投影已同步的宿主状态和窗口的真实消息快照；读取面板不发起网络请求。</summary>
internal static class SidebarProjection
{
    internal static SidebarSessionSnapshot Project(SidebarSessionSnapshot window, HostSessionState state,
        HostInspection? inspection, IReadOnlyList<ChatMessage> messages)
    {
        var tools = messages.SelectMany(m => m.Blocks).OfType<ToolCallBlock>()
            .DistinctBy(t => t.ToolCallId).ToArray();
        var snippet = state.PlanSnippet;
        if (string.IsNullOrWhiteSpace(snippet))
            snippet = tools.LastOrDefault(t => t.ToolName == "update_plan" && !t.IsErrorOutput)?.Output;
        var (plan, notes) = ParsePlan(snippet);
        var usage = state.Usage;
        var users = messages.Count(m => m.Role == MessageRole.User);
        return window with
        {
            Model = state.Model ?? window.Model,
            ThinkingLevel = state.ThinkingLevel ?? inspection?.ThinkingLevel,
            ExecutionMode = state.ExecutionMode ?? window.ExecutionMode,
            IsBusy = state.Busy,
            ContextTokens = state.ContextTokens ?? inspection?.Round?.PromptTokens,
            ContextWindow = state.ContextWindow ?? inspection?.ContextWindow ?? inspection?.Round?.Request?.CapacityTokens,
            ContextWindowSource = inspection?.ContextWindowSource,
            ContextWindowUnknownReason = inspection?.ContextWindowUnknownReason,
            CompactionThreshold = state.CompactionThreshold ?? inspection?.CompactionThreshold ?? window.CompactionThreshold,
            Round = inspection?.Round,
            Usage = usage is null ? window.Usage : new SidebarUsageSnapshot(usage.Input.Value, usage.Output.Value,
                usage.TotalTokens.Value, usage.CacheRead.Value, usage.CacheWrite.Value, window.Usage?.Summary),
            UserTurns = users,
            UserMessages = users,
            AssistantMessages = messages.Count(m => m.Role == MessageRole.Assistant),
            ThinkingBlocks = messages.Sum(m => m.Blocks.OfType<ThinkingBlock>().Count()),
            ImageCount = inspection?.Attachments ?? 0,
            ToolCalls = tools.Length,
            Errors = tools.Count(t => t.IsErrorOutput) + (state.LastOutcome == SessionOutcome.Failed ? 1 : 0),
            TopTools = tools.GroupBy(t => t.ToolName, StringComparer.OrdinalIgnoreCase)
                .Select(g => new SidebarToolCount(g.Key, g.Count())).OrderByDescending(g => g.Count)
                .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase).Take(12).ToArray(),
            QueuedItems = state.Queue.Select(q => new SidebarQueuedItem(q.Text, q.Steering)).ToArray(),
            ExternalQueuedCount = state.QueuedCount,
            RecoverableQueueCount = state.RecoverableQueue.Count,
            PlanItems = plan,
            PlanNotes = notes,
            BackgroundCommands = state.BackgroundCommands.Select(c => new SidebarBackgroundCommand(c.Command)).ToArray(),
            CanInspectContext = true,
        };
    }

    // 实时计划为「[>] 步骤 1: 标题 (in_progress)」，恢复历史时工具回执为「[>] 1. 标题」。
    internal static (IReadOnlyList<SidebarPlanItem> Items, string? Notes) ParsePlan(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return ([], null);
        var items = new List<SidebarPlanItem>();
        string? notes = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("备注:", StringComparison.Ordinal) || line.StartsWith("备注：", StringComparison.Ordinal))
            {
                notes = line[3..].Trim();
                continue;
            }
            if (line.Length < 4 || line[0] != '[' || line[2] != ']' || line[1] is not ('x' or 'X' or '>' or ' ')) continue;
            var state = line[1] switch
            {
                'x' or 'X' => SidebarPlanItemState.Completed,
                '>' => SidebarPlanItemState.InProgress,
                _ => SidebarPlanItemState.Pending,
            };
            var title = line[3..].Trim();
            var numbered = title.StartsWith("步骤 ", StringComparison.Ordinal);
            var separator = title.IndexOf(numbered ? ':' : '.');
            if (separator > (numbered ? 3 : 0) && int.TryParse(title[(numbered ? 3 : 0)..separator], out _))
                title = title[(separator + 1)..].Trim();
            var suffix = title.LastIndexOf(" (", StringComparison.Ordinal);
            if (suffix > 0 && title[suffix..] is " (pending)" or " (completed)" or " (in_progress)") title = title[..suffix].Trim();
            if (title.Length != 0) items.Add(new(items.Count + 1, title, state));
        }
        return (items, notes);
    }
}
