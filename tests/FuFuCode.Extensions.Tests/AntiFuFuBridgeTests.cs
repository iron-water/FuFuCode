using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuCode.Extensions.AntiFuFu;

namespace FuFuCode.Extensions.Tests;

/// <summary>
/// AntiFuFu MCP 桥（tool.antifufu）回归测试：用脚本化替身 IAfProcessFactory 驱动，
/// 不需要真实 Python。覆盖：
///   1) StartAsync 按 tools/list 动态登记工具（数量/名称来自服务端，不硬编码）；
///   2) ExecuteAsync 走 tools/call 并回传结果；
///   3) **并发调用**（去掉串行闸门后两个请求能在服务端重叠）；
///   4) StopAsync 清空工具表（不留幽灵工具）。
/// </summary>
internal static class AntiFuFuBridgeTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = Path.Combine(Path.GetTempPath(), "fufucode-antifufu-bridge-" + Guid.NewGuid().ToString("N"));
        var mcpDir = Path.Combine(root, "Tool", "mcp");
        Directory.CreateDirectory(mcpDir);
        var script = Path.Combine(mcpDir, "antifufu_mcp_server.py");
        File.WriteAllText(script, "# fake mcp server script (never executed)\n");
        try
        {
            var factory = new FakeFactory();
            var spec = new AfProcessSpec("python", new[] { script }, root, null);
            var bridge = new AntiFuFuMcpClientBridge(spec, factory);

            var tools = await bridge.StartAsync();
            checks.Equal(2, tools.Count, "StartAsync 从 tools/list 动态登记 2 个工具");
            checks.Check(bridge.IsRunning, "StartAsync 后桥在运行");
            checks.Equal(2, bridge.ToolCount, "ToolCount == 2");

            var r1 = await bridge.ExecuteAsync(new PureToolCall("c1", "af_fake_fast", "{}"), CancellationToken.None);
            checks.Check(r1.Success && r1.Content.Contains("af_fake_fast done"), "ExecuteAsync 回传 tools/call 结果");

            // 并发：slow + fast 同时发 —— 串行实现下第二个请求根本发不出去（服务端看不到重叠）。
            var slow = bridge.ExecuteAsync(new PureToolCall("c2", "af_fake_slow", "{}"), CancellationToken.None);
            var fast = bridge.ExecuteAsync(new PureToolCall("c3", "af_fake_fast", "{}"), CancellationToken.None);
            var done = await Task.WhenAll(slow, fast);
            checks.Check(done[0].Success && done[0].Content.Contains("af_fake_slow"), "并发 slow 调用完成");
            checks.Check(done[1].Success && done[1].Content.Contains("af_fake_fast"), "并发 fast 调用完成");
            checks.Check(factory.Last!.MaxInflight >= 2, "并发调用在服务端重叠（不再被串行闸门阻塞）");

            // 未知工具名如实拒绝
            var unknown = await bridge.ExecuteAsync(new PureToolCall("c4", "af_nope", "{}"), CancellationToken.None);
            checks.Check(!unknown.Success && unknown.Content.Contains("未知"), "未注册的工具名被拒绝");

            await bridge.StopAsync();
            checks.Equal(0, bridge.ToolCount, "StopAsync 后工具表清空");
            checks.Check(!bridge.IsRunning, "StopAsync 后桥不在运行");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* 清理失败不影响断言 */ }
        }
    }

    // ------------------------------------------------------------------ fakes

    private sealed class FakeFactory : IAfProcessFactory
    {
        public FakeMcpProcess? Last { get; private set; }

        public IAfProcess Start(AfProcessSpec spec) => Last = new FakeMcpProcess();
    }

    private sealed class FakeMcpProcess : IAfProcess
    {
        private readonly BlockingCollection<string> _out = new();
        private readonly CallbackWriter _writer;
        private bool _exited;

        public FakeMcpProcess()
        {
            _writer = new CallbackWriter(HandleLine);
            StandardInput = _writer;
            StandardOutput = new QueueReader(_out);
            StandardError = new StringReader(string.Empty);
        }

        public int MaxInflight { get; private set; }
        private int _inflight;

        public bool HasExited => _exited;
        public int? ExitCode => _exited ? 0 : null;
        public int? ProcessId => null;
        public TextWriter StandardInput { get; }
        public TextReader StandardOutput { get; }
        public TextReader StandardError { get; }

        public void Kill() => _exited = true;

        public void Dispose()
        {
            _exited = true;
            try { _out.CompleteAdding(); } catch { /* 幂等 */ }
        }

        private void HandleLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.Number)
                return; // 通知（initialized / cancelled）
            var id = idElement.GetInt32();
            var method = root.GetProperty("method").GetString();
            if (method == "initialize")
            {
                _out.Add($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"protocolVersion\":\"2024-11-05\",\"serverInfo\":{{\"name\":\"fake-antifufu\",\"version\":\"0.1\"}},\"capabilities\":{{}}}}}}");
            }
            else if (method == "tools/list")
            {
                _out.Add($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"tools\":[" +
                         "{\"name\":\"af_fake_slow\",\"description\":\"slow tool\",\"inputSchema\":{\"type\":\"object\"}}," +
                         "{\"name\":\"af_fake_fast\",\"description\":\"fast tool\",\"inputSchema\":{\"type\":\"object\"}}]}}");
            }
            else if (method == "tools/call")
            {
                var name = root.GetProperty("params").GetProperty("name").GetString() ?? "";
                var inflight = Interlocked.Increment(ref _inflight);
                if (inflight > MaxInflight) MaxInflight = inflight;
                // 延迟放到后台：不阻塞写调用方（否则就测不出并发了）。
                _ = Task.Run(() =>
                {
                    if (name == "af_fake_slow") Thread.Sleep(250);
                    Interlocked.Decrement(ref _inflight);
                    if (!_exited)
                        _out.Add($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"content\":[{{\"type\":\"text\",\"text\":\"{name} done\"}}],\"isError\":false}}}}");
                });
            }
        }
    }

    /// <summary>行队列 → TextReader（ReadLine 阻塞取行；队列 CompleteAdding 后返回 null）。</summary>
    private sealed class QueueReader(BlockingCollection<string> lines) : TextReader
    {
        public override string? ReadLine()
        {
            try { return lines.Take(); }
            catch (InvalidOperationException) { return null; }
        }

        public override Task<string?> ReadLineAsync() => Task.Run(ReadLine);
    }

    /// <summary>TextWriter → 每写完一行回调（模拟 stdio 管道）。</summary>
    private sealed class CallbackWriter(Action<string> onLine) : TextWriter
    {
        private readonly StringBuilder _pending = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value) => _pending.Append(value);

        public override void Write(string? value)
        {
            if (value is not null) _pending.Append(value);
        }

        public override void WriteLine(string? value)
        {
            if (value is not null) _pending.Append(value);
            FlushLine();
        }

        public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
        {
            _pending.Append(buffer.Span);
            FlushLine();
            return Task.CompletedTask;
        }

        public override Task WriteLineAsync(string? value)
        {
            WriteLine(value);
            return Task.CompletedTask;
        }

        private void FlushLine()
        {
            var line = _pending.ToString();
            _pending.Clear();
            onLine(line);
        }

        public override void Flush() { }
        public override Task FlushAsync() => Task.CompletedTask;
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
