using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fumo.Tests;

/// <summary>
/// 并发回归验收：覆盖 FUMO 内核、时间线锁、工具超时与审批暂停、子代理信号量、
/// 协议客户端每请求状态隔离、会话终态与后台排干、引擎历史快照以及原子图片落盘。
/// 全部离线运行，不触及用户真实会话目录。
/// </summary>
internal static class ConcurrencyRegressionTests
{
    public static async Task RunAsync(Checks checks)
    {
        Console.WriteLine("== concurrency: FUMO kernel, timeline, scheduler, protocols & session ==");
        var scratch = TestTemp.Create("concurrency");
        var previousDataRoot = Environment.GetEnvironmentVariable("FUFUCODE_DATA_ROOT");
        Environment.SetEnvironmentVariable("FUFUCODE_DATA_ROOT", Path.Combine(scratch, "data-root"));
        try
        {
            await WorkspaceTimelineDoesNotSerializeLongActionsAsync(checks, scratch);
            await InvocationDeadlinePreArmAndSuspendTestsAsync(checks, scratch);
            await SubagentConcurrencyStressTestsAsync(checks);
            await ProtocolClientConcurrencyTestsAsync(checks);
            await ChatSessionLifecycleAndEngineHistoryTestsAsync(checks, scratch);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FUFUCODE_DATA_ROOT", previousDataRoot);
            TestTemp.Delete(scratch);
        }
    }

    // 1. Bug #1：WorkspaceTimeline._writes 仅包住前后快照与事件落盘，绝不跨 action(ct) 持锁。
    private static async Task WorkspaceTimelineDoesNotSerializeLongActionsAsync(Checks checks, string scratch)
    {
        var ws = Path.Combine(scratch, "tl-ws");
        var data = Path.Combine(scratch, "tl-data");
        Directory.CreateDirectory(ws);
        Directory.CreateDirectory(data);
        await File.WriteAllTextAsync(Path.Combine(ws, "seed.txt"), "seed\n");

        var log = new KernelEventLog();
        var timeline = new WorkspaceTimeline(new(ws, data), log);
        checks.Check(timeline.IsAvailable, "并发测试工作区影子检查点可用");
        await timeline.EnsureBaseline(CancellationToken.None);

        var longEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLong = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // 模拟后台/慢速写入动作（如 shared_rw 子代理或被剥离的长命令）：暂停在 action 内部。
        var longTask = timeline.RunTrackedAsync(
            new PureToolCall("long-1", "run_command", """{"command":"slow"}"""),
            async ct =>
            {
                longEntered.TrySetResult();
                await releaseLong.Task.WaitAsync(ct);
                return new PureToolResult("long-1", true, "long-done");
            });

        await longEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // 慢动作仍在运行期间，前台写入应立即通过，不能被 longTask 卡住。
        var dispatcher = new ProductionToolDispatcher(ws);
        var writeDesc = dispatcher.DescribeTool("write_file")
            ?? throw new InvalidOperationException("write_file descriptor missing");
        var writeCap = timeline.Track(new Capability(
            writeDesc,
            (call, ct) => dispatcher.DispatchAsync(call, ct)));

        var fastTask = writeCap.Execute(
            new PureToolCall("fast-write", "write_file", JsonSerializer.Serialize(new
            {
                path = "fg.txt",
                content = "foreground-ok\n",
            })),
            CancellationToken.None);

        var fastRes = await fastTask.WaitAsync(TimeSpan.FromSeconds(10));
        checks.Check(fastRes.Success && !longTask.IsCompleted,
            "慢速 RunTrackedAsync 运行期间前台 write_file 不阻塞且先完成");
        checks.Equal("foreground-ok\n", await File.ReadAllTextAsync(Path.Combine(ws, "fg.txt")),
            "前台写入内容已落盘");

        // 再来一次嵌套/重入式写动作（同样在 longTask 未完成时触发，验证无自死锁）。
        var editRes = await timeline.RunTrackedAsync(
            new PureToolCall("fast-nested", "write_file", """{"path":"fg2.txt"}"""),
            async ct =>
            {
                await File.WriteAllTextAsync(Path.Combine(ws, "fg2.txt"), "nested-ok\n", ct);
                return new PureToolResult("fast-nested", true, "ok");
            }).WaitAsync(TimeSpan.FromSeconds(10));
        checks.Check(editRes.Success && !longTask.IsCompleted,
            "第二笔并发 tracked 动作同样不因首位未结束而阻塞或自死锁");

        releaseLong.TrySetResult();
        var longRes = await longTask.WaitAsync(TimeSpan.FromSeconds(10));
        checks.Check(longRes.Success, "阻塞释放后慢动作正常完成");

        await timeline.EndRound(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        var events = log.Read();
        checks.Check(events.Any(e => e.Kind == "before" && e.Call?.Id == "fast-write") &&
                     events.Any(e => e.Kind == "checkpoint" && e.Call?.Id == "fast-write") &&
                     events.Any(e => e.Kind == "before" && e.Call?.Id == "long-1") &&
                     events.Any(e => e.Kind == "checkpoint" && e.Call?.Id == "long-1"),
            "并发前后快照事件均成对记录");
    }

    // 2. Bug #2：InvocationDeadline 在进入资源池前武装 + Suspend 暂停审批计时 + SetDefault 不重装。
    private static async Task InvocationDeadlinePreArmAndSuspendTestsAsync(Checks checks, string scratch)
    {
        // 2a. SetDefault 对已在调度前武装（initial != null）的 deadline 为幂等空操作。
        {
            var preArmedScheduler = new KernelScheduler();
            var preArmedDesc = new CapabilityDescriptor(
                new PureToolDefinition("pre_armed", "pre armed", """{"type":"object"}"""),
                ToolEffect.Write)
            {
                DefaultTimeout = _ => TimeSpan.FromMilliseconds(160),
            };
            var sw = Stopwatch.StartNew();
            var preRes = await preArmedScheduler.RunAsync(
                [new PureToolCall("sd1", "pre_armed", "{}")],
                _ => preArmedDesc,
                scratch,
                async (call, ct) =>
                {
                    InvocationDeadline.Active!.SetDefault(TimeSpan.FromSeconds(30));
                    try { await Task.Delay(TimeSpan.FromSeconds(5), ct); }
                    catch (OperationCanceledException) when (InvocationDeadline.Active.IsTimedOut)
                    { return new PureToolResult(call.Id, false, "timed-out-not-extended"); }
                    return new PureToolResult(call.Id, true, "unexpected");
                },
                new LoopOptions(),
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            sw.Stop();
            checks.Check(!preRes[0].Success && preRes[0].Content == "timed-out-not-extended" && sw.ElapsedMilliseconds < 2000,
                $"SetDefault 不覆盖已在调度前武装的超时（elapsed={sw.ElapsedMilliseconds}ms）");
        }

        // 2b. 等待 ProcessCapacity 池期间 InvocationDeadline 已开始倒计时：池满时必须超时退出。
        var poolName = "concurrency-pool-" + Guid.NewGuid().ToString("N");
        var poolClaim = new CapacityClaim(poolName, 1);
        using (await ProcessCapacity.EnterAsync(poolClaim, CancellationToken.None))
        {
            var bodyEntered = 0;
            var scheduler = new KernelScheduler();
            var descriptor = new CapabilityDescriptor(
                new PureToolDefinition("pooled_cmd", "pooled", """{"type":"object"}"""),
                ToolEffect.Write)
            {
                Pools = [poolClaim],
                DefaultTimeout = _ => TimeSpan.FromMilliseconds(150),
            };
            var sw = Stopwatch.StartNew();
            var res = await scheduler.RunAsync(
                [new PureToolCall("p1", "pooled_cmd", "{}")],
                _ => descriptor,
                scratch,
                (_, _) =>
                {
                    Interlocked.Increment(ref bodyEntered);
                    return Task.FromResult(new PureToolResult("p1", true, "should-not-run"));
                },
                new LoopOptions(),
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            sw.Stop();
            checks.Check(!res[0].Success && Volatile.Read(ref bodyEntered) == 0 && sw.ElapsedMilliseconds < 2500,
                $"等待 ProcessCapacity 期间超时在入池前触发并取消等待（elapsed={sw.ElapsedMilliseconds}ms）");
        }

        // 2c. 人工审批期间 Suspend() 暂停倒计时，不因审批耗时较长而误杀短 timeout_seconds 命令；
        //     审批通过后恢复倒计时，若执行真正卡死仍会超时。
        var cmdDesc = new CapabilityDescriptor(
            new PureToolDefinition("short_write", "short write", """{"type":"object"}"""),
            ToolEffect.Write)
        {
            DefaultTimeout = _ => TimeSpan.FromMilliseconds(220),
        };
        var slowApproveDispatch = new DelegateDispatcher(
            _ => cmdDesc,
            async (call, ct) =>
            {
                await Task.Delay(50, ct);
                return new PureToolResult(call.Id, true, "approved-executed");
            });
        var loop1 = new NativeAgentLoop(
            new FixedToolCallClient(new PureToolCall("a1", "short_write", "{}"), "done-1"),
            slowApproveDispatch,
            maxIterations: 4);
        var turn1 = await loop1.ExecuteLoopAsync(
            [new PureAgentMessage(PureAgentRole.User, "go")],
            ["short_write"],
            "offline",
            new LoopOptions
            {
                Describe = _ => cmdDesc,
                ApprovalGate = async (_, ct) =>
                {
                    await Task.Delay(380, ct); // 故意长于 220ms 命令超时
                    return true;
                },
            }).WaitAsync(TimeSpan.FromSeconds(5));
        checks.Check(turn1.ToolResults.Count == 1 && turn1.ToolResults[0].Success &&
                     turn1.ToolResults[0].Content.Contains("approved-executed", StringComparison.Ordinal),
            "人工审批等待时间被 Suspend() 扣除，不消耗 timeout_seconds 预算");

        var hangAfterApprove = new DelegateDispatcher(
            _ => cmdDesc,
            async (call, ct) =>
            {
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) when (InvocationDeadline.Active?.IsTimedOut == true)
                { return new PureToolResult(call.Id, false, "timeout-after-approval"); }
                return new PureToolResult(call.Id, true, "unreachable");
            });
        var loop2 = new NativeAgentLoop(
            new FixedToolCallClient(new PureToolCall("a2", "short_write", "{}"), "done-2"),
            hangAfterApprove,
            maxIterations: 4);
        var turn2 = await loop2.ExecuteLoopAsync(
            [new PureAgentMessage(PureAgentRole.User, "go")],
            ["short_write"],
            "offline",
            new LoopOptions
            {
                Describe = _ => cmdDesc,
                ApprovalGate = (_, _) => Task.FromResult(true),
            }).WaitAsync(TimeSpan.FromSeconds(5));
        checks.Check(turn2.ToolResults.Count == 1 && !turn2.ToolResults[0].Success &&
                     turn2.ToolResults[0].Content == "timeout-after-approval",
            "审批通过后恢复 InvocationDeadline 倒计时并在真正卡死时超时终止");

        // 2d. 真实 ProductionToolDispatcher 为 run_command 解析 timeout_seconds 生成 DefaultTimeout。
        var realWs = Path.Combine(scratch, "pd-ws");
        Directory.CreateDirectory(realWs);
        var pd = new ProductionToolDispatcher(realWs);
        var rcDesc = pd.DescribeTool("run_command");
        checks.Equal(TimeSpan.FromSeconds(12),
            rcDesc?.DefaultTimeout?.Invoke(new PureToolCall("r1", "run_command", """{"command":"echo 1","timeout_seconds":12}""")),
            "ProductionToolDispatcher.DescribeTool(run_command) 预先提取 timeout_seconds 作为 DefaultTimeout");
    }

    // 3. Bug #3：SubagentConcurrency DynamicGate 与 Slot.YieldWhileWaitingAsync 并发压测，无死锁不漏许可。
    private static async Task SubagentConcurrencyStressTestsAsync(Checks checks)
    {
        var type = typeof(SubagentRuntime).Assembly.GetType("FuFuCode.Core.Backend.SubagentConcurrency")
            ?? throw new InvalidOperationException("SubagentConcurrency type missing");
        var enterMethod = type.GetMethod("EnterAsync", BindingFlags.Public | BindingFlags.Static)
            ?? throw new InvalidOperationException("SubagentConcurrency.EnterAsync missing");
        var slotType = type.GetNestedType("Slot", BindingFlags.NonPublic | BindingFlags.Public)
            ?? throw new InvalidOperationException("SubagentConcurrency.Slot missing");
        var yieldMethod = slotType.GetMethod("YieldWhileWaitingAsync", BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Slot.YieldWhileWaitingAsync missing");
        var yieldTask = yieldMethod.MakeGenericMethod(typeof(int));

        static async Task<IAsyncDisposable> EnterAsync(MethodInfo m, int? limit, CancellationToken ct)
        {
            var task = (Task)m.Invoke(null, [limit, ct])!;
            await task.ConfigureAwait(false);
            return (IAsyncDisposable)task.GetType().GetProperty("Result")!.GetValue(task)!;
        }

        const int limit = 3;
        var errors = new ConcurrentQueue<Exception>();

        // 3a. 高竞争获取 + 极短取消竞争 + 正常释放。
        var workers = Enumerable.Range(0, 48).Select(i => Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource();
                if (i % 3 == 0) cts.CancelAfter((i % 5) + 1);
                await using var slot = await EnterAsync(enterMethod, limit, cts.Token);
                if (i % 4 == 1)
                {
                    await (Task<int>)yieldTask.Invoke(slot, [(Func<Task<int>>)(async () =>
                    {
                        await Task.Delay(2);
                        return i;
                    }), CancellationToken.None])!;
                }
                else
                {
                    await Task.Delay(2);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { errors.Enqueue(ex); }
        })).ToArray();

        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(15));
        checks.Equal(0, errors.Count, "SubagentConcurrency 48 并发获取/取消/让出零异常");

        // 3b. YieldWhileWaitingAsync 与 DisposeAsync 刻意交错竞争（绝不能丢许可或双释放）。
        for (var round = 0; round < 16; round++)
        {
            var slot = await EnterAsync(enterMethod, limit, CancellationToken.None);
            var insideYield = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finishYield = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var yieldRun = Task.Run(async () =>
            {
                await (Task<int>)yieldTask.Invoke(slot, [(Func<Task<int>>)(async () =>
                {
                    insideYield.TrySetResult();
                    await finishYield.Task;
                    return 1;
                }), CancellationToken.None])!;
            });

            await insideYield.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var disposeTask = Task.Run(async () => await slot.DisposeAsync());
            finishYield.TrySetResult();
            await Task.WhenAll(yieldRun, disposeTask).WaitAsync(TimeSpan.FromSeconds(5));
        }

        // 3c. 验证全部 limit 个许可都完整归还且可立即同时获取。
        var held = new List<IAsyncDisposable>();
        try
        {
            using var drainCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            for (var i = 0; i < limit; i++)
                held.Add(await EnterAsync(enterMethod, limit, drainCts.Token));
            checks.Equal(limit, held.Count, "SubagentConcurrency 压测后全部 3 个许可完整归还、无泄漏");
        }
        finally
        {
            foreach (var h in held) await h.DisposeAsync();
        }
    }

    // 4. Bug #4：四大协议客户端在共享实例并发请求下隔离每请求与每尝试状态，不互相污染。
    private static async Task ProtocolClientConcurrencyTestsAsync(Checks checks)
    {
        // 4a. OpenAiCompatibleModelClient（官方 DeepSeek）：Req A 开搜索并遇 400 降级为 web_search，
        //     并发 Req B 不开搜索且无 tools；Req B 绝不能读到 Req A 的搜索/重试状态。
        var compatHandler = new ConcurrentRouterHandler(async (idx, body, ct) =>
        {
            var root = body.RootElement;
            var hasTools = root.TryGetProperty("tools", out var tools);
            if (hasTools && tools.GetArrayLength() > 0 &&
                tools[0].GetProperty("type").GetString() == "deepseek_web_search")
            {
                return JsonResp(400, """{"error":{"message":"deepseek_web_search is unavailable"}}""");
            }
            if (hasTools && tools.GetArrayLength() > 0 &&
                tools[0].GetProperty("type").GetString() == "web_search")
            {
                await Task.Delay(25, ct);
                return JsonResp(200, """{"choices":[{"message":{"role":"assistant","content":"search-recovered"},"finish_reason":"stop"}]}""");
            }
            return JsonResp(200, """{"choices":[{"message":{"role":"assistant","content":"plain-ok"},"finish_reason":"stop"}]}""");
        });
        using var compatClient = new OpenAiCompatibleModelClient(
            "http://127.0.0.1:3425/v1", "k", "deepseek/deepseek-flash", new HttpClient(compatHandler))
        { MaxAttempts = 1 };

        var compatTasks = new[]
        {
            compatClient.GenerateAsync(new PureModelRequest([new(PureAgentRole.User, "q1")], Array.Empty<string>(), "deepseek/deepseek-flash", NativeWebSearch: true)),
            compatClient.GenerateAsync(new PureModelRequest([new(PureAgentRole.User, "q2")], Array.Empty<string>(), "deepseek/deepseek-flash", NativeWebSearch: false)),
        };
        var compatResults = await Task.WhenAll(compatTasks).WaitAsync(TimeSpan.FromSeconds(10));
        checks.Check(compatResults[0].Text == "search-recovered" && compatResults[1].Text == "plain-ok" &&
                     compatHandler.Captured.All(r => r.Body.RootElement.TryGetProperty("messages", out _) &&
                         (r.Body.RootElement.GetProperty("messages")[0].GetProperty("content").GetString() != "q2" ||
                          !r.Body.RootElement.TryGetProperty("tools", out _))),
            "OpenAiCompatibleModelClient 并发搜索降级不污染同客户端无搜索请求");

        // 4b. AnthropicMessagesModelClient：Req A 携带失效 thinking ProviderState 遇 400 降级，
        //     并发 Req B 不带思考签名且使用重叠请求周期。
        var anthGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var anthHandler = new ConcurrentRouterHandler(async (idx, body, ct) =>
        {
            var json = body.RootElement.GetRawText();
            if (json.Contains("SIG-BAD", StringComparison.Ordinal))
            {
                anthGate.TrySetResult();
                return JsonResp(400, """{"error":{"type":"invalid_request_error","message":"Invalid signature in thinking block"}}""");
            }
            await anthGate.Task.WaitAsync(ct);
            return JsonResp(200, """{"id":"m1","role":"assistant","content":[{"type":"text","text":"anth-ok"}],"stop_reason":"end_turn","usage":{"input_tokens":5,"output_tokens":2}}""");
        });
        using var anthClient = new AnthropicMessagesModelClient("https://api.anthropic.com", "k", "claude-opus-5-5", new HttpClient(anthHandler))
        { MaxAttempts = 1 };

        var badState = """{"api":"anthropic-messages","content":[{"type":"thinking","thinking":"t","signature":"SIG-BAD"},{"type":"text","text":"prev"}]}""";
        var anthTasks = new[]
        {
            anthClient.GenerateAsync(new PureModelRequest(
                [new(PureAgentRole.User, "a"), new(PureAgentRole.Assistant, "prev") { ProviderState = badState }, new(PureAgentRole.User, "next")],
                Array.Empty<string>(), "claude-opus-5-5")),
            anthClient.GenerateAsync(new PureModelRequest([new(PureAgentRole.User, "clean")], Array.Empty<string>(), "claude-opus-5-5")),
        };
        var anthResults = await Task.WhenAll(anthTasks).WaitAsync(TimeSpan.FromSeconds(10));
        checks.Check(anthResults.All(r => r.Text == "anth-ok"),
            "AnthropicMessagesModelClient 并发思考块 400 恢复与同客户端清洁请求互不干扰");

        // 4c. OpenAiResponsesModelClient：Req A 触发 encrypted reasoning 降级，同时 Req B 开 NativeWebSearch。
        var respHandler = new ConcurrentRouterHandler(async (idx, body, ct) =>
        {
            var json = body.RootElement.GetRawText();
            if (json.Contains("ENC-BAD", StringComparison.Ordinal))
                return JsonResp(400, """{"error":{"message":"Invalid reasoning encrypted_content"}}""");
            await Task.Delay(15, ct);
            var hasSearch = body.RootElement.TryGetProperty("tools", out var tools) &&
                            tools.EnumerateArray().Any(t => t.GetProperty("type").GetString() == "web_search");
            return JsonResp(200, JsonSerializer.Serialize(new
            {
                id = "resp",
                status = "completed",
                output = new[]
                {
                    new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = hasSearch ? "resp-search-ok" : "resp-recovered" } } }
                },
            }));
        });
        using var respClient = new OpenAiResponsesModelClient("https://api.openai.com/v1", "k", "gpt-5.5", new HttpClient(respHandler))
        { MaxAttempts = 1 };

        var respBadState = """{"api":"openai-responses","reasoning":[{"type":"reasoning","id":"rs_1","encrypted_content":"ENC-BAD"}]}""";
        var respResults = await Task.WhenAll(
            respClient.GenerateAsync(new PureModelRequest(
                [new(PureAgentRole.User, "a"), new(PureAgentRole.Assistant, "prev") { ProviderState = respBadState }, new(PureAgentRole.User, "b")],
                Array.Empty<string>(), "gpt-5.5")),
            respClient.GenerateAsync(new PureModelRequest(
                [new(PureAgentRole.User, "search")], Array.Empty<string>(), "gpt-5.5", NativeWebSearch: true)))
            .WaitAsync(TimeSpan.FromSeconds(10));
        checks.Check(respResults[0].Text == "resp-recovered" && respResults[1].Text == "resp-search-ok",
            "OpenAiResponsesModelClient 并发推理状态降级不影响并发 web_search 请求");

        // 4d. GoogleGeminiModelClient：Req A 触发 thoughtSignature 降级，同时 Req B 开 NativeWebSearch。
        var gemHandler = new ConcurrentRouterHandler(async (idx, body, ct) =>
        {
            var json = body.RootElement.GetRawText();
            if (json.Contains("GEM-BAD", StringComparison.Ordinal))
                return JsonResp(400, """{"error":{"message":"Invalid thought_signature in parts"}}""");
            await Task.Delay(15, ct);
            var hasSearch = body.RootElement.TryGetProperty("tools", out _);
            return JsonResp(200, JsonSerializer.Serialize(new
            {
                candidates = new[]
                {
                    new
                    {
                        content = new { role = "model", parts = new[] { new { text = hasSearch ? "gem-search-ok" : "gem-recovered" } } },
                        finishReason = "STOP",
                    }
                }
            }));
        });
        using var gemClient = new GoogleGeminiModelClient("https://generativelanguage.googleapis.com/v1beta", "k", "gemini-2.5-pro", new HttpClient(gemHandler))
        { MaxAttempts = 1 };

        var gemBadState = """{"api":"google-generative-ai","parts":[{"text":"hi","thoughtSignature":"GEM-BAD"}]}""";
        var gemResults = await Task.WhenAll(
            gemClient.GenerateAsync(new PureModelRequest(
                [new(PureAgentRole.User, "a"), new(PureAgentRole.Assistant, "hi") { ProviderState = gemBadState }, new(PureAgentRole.User, "b")],
                Array.Empty<string>(), "gemini-2.5-pro")),
            gemClient.GenerateAsync(new PureModelRequest(
                [new(PureAgentRole.User, "search")], Array.Empty<string>(), "gemini-2.5-pro", NativeWebSearch: true)))
            .WaitAsync(TimeSpan.FromSeconds(10));
        checks.Check(gemResults[0].Text == "gem-recovered" && gemResults[1].Text == "gem-search-ok",
            "GoogleGeminiModelClient 并发 thought_signature 降级不影响并发 google_search 请求");
    }

    // 5. Bug #5/#6/#7：NativeCSharpChatSession 终态顺序 + StopAsync 排干后台剥离工具 + GetState/图片落盘并发安全。
    private static async Task ChatSessionLifecycleAndEngineHistoryTestsAsync(Checks checks, string scratch)
    {
        // 5a. TurnSettled / PromptHandled 回调期仍持有回合所有权以便同步重入 SendAsync 安全排队，
        //     全部排空后自然回落到 Idle 并允许 CompactContextAsync 执行（且 Compacting 期间并发 SendAsync 也会被排队续跑）。
        var sessionFile = Path.Combine(scratch, "session.jsonl");
        var ws5 = Path.Combine(scratch, "cs-ws");
        Directory.CreateDirectory(ws5);
        var engine5a = new PureCSharpAgentEngine(new ProductionToolDispatcher(ws5), new FixedTextClient("ok"));
        await using (var session = new NativeCSharpChatSession(engine5a, modelId: "m", persistFilePath: sessionFile))
        {
            var activityInPromptHandled = SessionActivity.Idle;
            var settledCount = 0;
            var secondTurnDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? reentrantSend = null;

            session.Event += (_, e) =>
            {
                if (e is SessionEvent.TurnSettled)
                {
                    if (Interlocked.Increment(ref settledCount) == 1)
                        reentrantSend = session.SendAsync("reentrant-second");
                    else
                        secondTurnDone.TrySetResult();
                }
            };
            session.PromptHandled += () => activityInPromptHandled = session.Activity;

            await session.SendAsync("first");
            await secondTurnDone.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (reentrantSend is not null) await reentrantSend.WaitAsync(TimeSpan.FromSeconds(10));
            var swIdle = Stopwatch.StartNew();
            while (session.Activity != SessionActivity.Idle && swIdle.Elapsed < TimeSpan.FromSeconds(5))
                await Task.Delay(5);
            var compactResult = await session.CompactContextAsync().WaitAsync(TimeSpan.FromSeconds(10));

            checks.Check(activityInPromptHandled != SessionActivity.Idle &&
                         settledCount == 2 &&
                         session.Activity == SessionActivity.Idle &&
                         !string.IsNullOrEmpty(compactResult),
                "终态回调维持工作线程所有权以让同步重入 SendAsync 排队，结束后回落 Idle 且支持 CompactContextAsync");
        }

        // 5b. 被 Steer 剥离到后台的长工具未退出时调用 StopAsync / DisposeAsync：
        //     必须等待后台观测完成，且绝不因提前 Dispose _backgroundToolsCts 抛 ObjectDisposedException。
        var startedTool = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var detachedObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupCompleted = 0;
        var toolDesc = new CapabilityDescriptor(
            new PureToolDefinition("run_command", "detachable", """{"type":"object"}"""),
            ToolEffect.Write,
            Detachable: true);

        var detachDispatcher = new DelegateDispatcher(
            _ => toolDesc,
            async (call, ct) =>
            {
                startedTool.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    await Task.Delay(60); // 模拟子进程树收敛收尾
                    Volatile.Write(ref cleanupCompleted, 1);
                    return new PureToolResult(call.Id, false, "bg-cancelled-cleanly");
                }
                return new PureToolResult(call.Id, true, "unreachable");
            });

        var model5b = new ScriptedTurnModel(
            new PureToolCall("dc1", "run_command", """{"command":"slow"}"""),
            "steered-done");
        var engine5b = new PureCSharpAgentEngine(detachDispatcher, model5b, maxIterations: 4);
        var sessionErrors = new ConcurrentQueue<string>();
        await using (var session5b = new NativeCSharpChatSession(engine5b, modelId: "m"))
        {
            var secondTurnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session5b.BackgroundCommandsChanged += (commands, _) =>
            {
                if (commands.Count > 0) detachedObserved.TrySetResult();
            };
            session5b.Event += (_, e) =>
            {
                if (e is SessionEvent.SessionError err) sessionErrors.Enqueue(err.Message);
                if (e is SessionEvent.TurnSettled)
                    secondTurnStarted.TrySetResult();
            };

            await session5b.SendAsync("start-long");
            await startedTool.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await session5b.SteerAsync("move-it-to-background");
            await detachedObserved.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await secondTurnStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await session5b.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
            checks.Equal(1, Volatile.Read(ref cleanupCompleted),
                "StopAsync 等待已剥离后台工具收敛结束且无 ObjectDisposedException");
            checks.Equal(0, sessionErrors.Count, "StopAsync 过程未产生会话错误");
        }

        // 5c. PureCSharpAgentEngine.GetState() 与运行中 NativeAgentLoop 历史写入并发执行无异常；
        //     ProductionToolDispatcher.CurrentPlan 可见且 SessionImageStore.Save 原子覆盖无破损。
        var loopClient = new RepeatingToolCallClient(
            new PureToolCall("rep", "write_file", JsonSerializer.Serialize(new { path = "rep.txt", content = "x" })),
            rounds: 8,
            finalText: "loop-finished");
        var concurrentWs = Path.Combine(scratch, "hist-ws");
        Directory.CreateDirectory(concurrentWs);
        var concurrentPd = new ProductionToolDispatcher(concurrentWs);
        var concurrentEngine = new PureCSharpAgentEngine(concurrentPd, loopClient, maxIterations: 12);
        using var stopReader = new CancellationTokenSource();
        var readerErrors = new ConcurrentQueue<Exception>();
        var lastCount = 0;
        var readerTask = Task.Run(() =>
        {
            while (!stopReader.IsCancellationRequested)
            {
                try
                {
                    var state = concurrentEngine.GetState();
                    var history = state.History;
                    if (history is not null)
                    {
                        var count = 0;
                        foreach (var _ in history) count++;
                        lastCount = Math.Max(lastCount, count);
                    }
                }
                catch (Exception ex) { readerErrors.Enqueue(ex); break; }
            }
        });
        var loopRes = await concurrentEngine.RunTurnAsync(
            new PureModelRequest([new(PureAgentRole.User, "run")], ["write_file"], "offline"));
        await stopReader.CancelAsync();
        await readerTask.WaitAsync(TimeSpan.FromSeconds(5));
        checks.Check(loopRes.Status == PureAgentTurnStatus.Completed && readerErrors.IsEmpty && lastCount >= 1,
            "PureCSharpAgentEngine.GetState() 并发枚举历史零异常（lastCount=" + lastCount + "）");

        var pngBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("FAKE-PNG-PAYLOAD-ATOMIC-CHECK"));
        var imgTasks = Enumerable.Range(0, 12).Select(_ => Task.Run(() =>
            SessionImageStore.Save(sessionFile, pngBase64, "image/png"))).ToArray();
        var paths = await Task.WhenAll(imgTasks).WaitAsync(TimeSpan.FromSeconds(5));
        var firstPath = paths[0];
        checks.Check(!string.IsNullOrEmpty(firstPath) && paths.All(p => p == firstPath) && File.Exists(firstPath) &&
                     Encoding.UTF8.GetString(await File.ReadAllBytesAsync(firstPath!)) == "FAKE-PNG-PAYLOAD-ATOMIC-CHECK",
            "SessionImageStore.Save 并发写入同名附件保持原子完整");
    }

    // ───────────────────────── 本地测试辅助类型 ─────────────────────────

    private sealed class DelegateDispatcher(
        Func<string, CapabilityDescriptor?> describe,
        Func<PureToolCall, CancellationToken, Task<PureToolResult>> execute) : IPureToolDispatcher
    {
        public CapabilityDescriptor? DescribeTool(string name) => describe(name);
        public Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken ct = default) => execute(call, ct);
    }

    private sealed class ScriptedTurnModel(PureToolCall firstCall, string followUpText) : IPureModelClient
    {
        private int _calls;

        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref _calls) == 1)
                return Task.FromResult(PureModelResponse.FromToolCalls([firstCall]));
            return Task.FromResult(PureModelResponse.FromText(followUpText));
        }
    }

    private sealed class ConcurrentRouterHandler(
        Func<int, JsonDocument, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private int _seq;
        public ConcurrentQueue<(string Url, Dictionary<string, string> Headers, JsonDocument Body)> Captured { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var idx = Interlocked.Increment(ref _seq);
            var headers = request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => string.Join(",", h.Value));
            var raw = request.Content is null ? "{}" : await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var doc = JsonDocument.Parse(raw);
            Captured.Enqueue((request.RequestUri!.ToString(), headers, doc));
            return await respond(idx, doc, ct).ConfigureAwait(false);
        }
    }

    private static HttpResponseMessage JsonResp(int status, string json) =>
        new((HttpStatusCode)status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
