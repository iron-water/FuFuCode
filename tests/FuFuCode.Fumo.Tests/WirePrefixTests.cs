using System.Net;
using System.Text;
using System.Text.Json;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fumo.Tests;

/// <summary>在 HTTP 传输边界截取完整请求，不用重新序列化的对象替代线上字节。</summary>
internal static class WirePrefixTests
{
    public static async Task RunAsync(Checks checks)
    {
        const string url = "http://fixture.invalid/v1";
        foreach (var api in ModelApi.All)
        {
            foreach (var nativeWebSearch in new[] { false, true })
            {
                var capture = new Capture(api.Id);
                using var http = new HttpClient(capture);
                IPureModelClient driver = api.Id switch
                {
                    ModelApi.OpenAiCompletions => new OpenAiCompatibleModelClient(url, "fixture", "offline", http),
                    ModelApi.OpenAiResponses => new OpenAiResponsesModelClient(url, "fixture", "offline", http),
                    ModelApi.AnthropicMessages => new AnthropicMessagesModelClient(url, "fixture", "offline", http),
                    ModelApi.GoogleGenerativeAi => new GoogleGeminiModelClient(url, "fixture", "offline", http),
                    _ => throw new InvalidOperationException(api.Id)
                };
                using var client = (IDisposable)driver;
                var log = new KernelEventLog();
                var tools = ProductionToolDispatcher.GetBuiltinToolDefinitions();
                log.Append(new("message", Message: new(PureAgentRole.System, "稳定规范")));
                log.Append(new("message", Message: new(PureAgentRole.User, "first")));
                async Task Send()
                {
                    var request = new PureModelRequest(new ContextRenderer().Render(log.Read()), tools.Select(d => d.Name).ToArray(),
                        "offline", tools, NativeWebSearch: nativeWebSearch);
                    await driver.GenerateAsync(request);
                }
                await Send();
                log.Append(new("message", Message: new(PureAgentRole.Assistant, "done")));
                log.Append(new("message", Message: new(PureAgentRole.User, "【计划已更新】批准测试\n\n上下文备注")));
                await Send();
                var first = capture.Bodies[0]; var second = capture.Bodies[1];
                using var json = JsonDocument.Parse(first);
                var keys = json.RootElement.EnumerateObject().Select(p => p.Name).ToArray();
                checks.Check(keys.Contains("tools") && keys[^1] is "messages" or "input" or "contents" &&
                    first.AsSpan().EndsWith("]}"u8) && second.Length > first.Length &&
                    first.AsSpan(0, first.Length - 2).SequenceEqual(second.AsSpan(0, first.Length - 2)),
                    $"{api.Id}（nativeWebSearch={nativeWebSearch}）：工具、属性与全部旧消息在 HTTP 上逐字节稳定");
            }

            // 前缀复用压缩（Prefix-Fork Compaction）在线路字节上必须严格延续最近一轮请求的前缀。
            {
                var capture = new Capture(api.Id);
                using var http = new HttpClient(capture);
                IPureModelClient driver = api.Id switch
                {
                    ModelApi.OpenAiCompletions => new OpenAiCompatibleModelClient(url, "fixture", "offline", http),
                    ModelApi.OpenAiResponses => new OpenAiResponsesModelClient(url, "fixture", "offline", http),
                    ModelApi.AnthropicMessages => new AnthropicMessagesModelClient(url, "fixture", "offline", http),
                    ModelApi.GoogleGenerativeAi => new GoogleGeminiModelClient(url, "fixture", "offline", http),
                    _ => throw new InvalidOperationException(api.Id)
                };
                using var client = (IDisposable)driver;
                var tools = ProductionToolDispatcher.GetBuiltinToolDefinitions();
                var engine = new PureCSharpAgentEngine(modelClient: driver)
                {
                    Parameters = new(RecentMessages: 1),
                };
                var seed = new List<PureAgentMessage>
                {
                    new(PureAgentRole.System, "稳定规范"),
                    new(PureAgentRole.User, "任务一"),
                    new(PureAgentRole.Assistant, "已完成一"),
                    new(PureAgentRole.User, "任务二"),
                };
                await engine.RunTurnAsync(new PureModelRequest(
                    seed, tools.Select(d => d.Name).ToArray(), "offline", tools,
                    ReasoningEffort: "high", NativeWebSearch: false));
                var compacted = await engine.CompactNowDetailedAsync("offline");
                checks.Check(compacted.Compacted && capture.Bodies.Count == 2,
                    $"{api.Id}：前缀复用压缩通过单次真实协议请求完成");
                var turnBody = capture.Bodies[0];
                var compactBody = capture.Bodies[1];
                checks.Check(turnBody.AsSpan().EndsWith("]}"u8) &&
                    compactBody.Length > turnBody.Length &&
                    turnBody.AsSpan(0, turnBody.Length - 2).SequenceEqual(compactBody.AsSpan(0, turnBody.Length - 2)),
                    $"{api.Id}：前缀复用压缩与上一轮普通请求在 HTTP 字节上逐字节共享完整前缀");

                if (api.Id == ModelApi.GoogleGenerativeAi)
                {
                    // 验证压缩后下一轮在 Gemini 下连续助手摘要/台账与连续用户消息合并为严格交替轮次。
                    await engine.RunTurnAsync(new PureModelRequest(
                        [new PureAgentMessage(PureAgentRole.User, "继续下一步")],
                        tools.Select(d => d.Name).ToArray(), "offline", tools,
                        ReasoningEffort: "high", NativeWebSearch: false));
                    using var postJson = JsonDocument.Parse(capture.Bodies[2]);
                    var roles = postJson.RootElement.GetProperty("contents").EnumerateArray()
                        .Select(e => e.GetProperty("role").GetString() ?? "").ToArray();
                    var alternating = roles.Length >= 2 && Enumerable.Range(1, roles.Length - 1)
                        .All(i => !string.Equals(roles[i], roles[i - 1], StringComparison.Ordinal));
                    checks.Check(alternating, "google-generative-ai：压缩后连续同角色消息自动合并，contents 严格交替");
                }
            }
        }
    }
    private sealed class Capture(string api) : HttpMessageHandler
    {
        public List<byte[]> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(await request.Content!.ReadAsByteArrayAsync(ct));
            var jsonBody = Encoding.UTF8.GetString(Bodies[^1]);
            var streaming = jsonBody.Contains("\"stream\":true", StringComparison.Ordinal) ||
                            request.RequestUri?.Query.Contains("alt=sse", StringComparison.OrdinalIgnoreCase) == true;
            if (streaming)
            {
                var sse = api switch
                {
                    ModelApi.OpenAiCompletions =>
                        "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"done\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n",
                    ModelApi.OpenAiResponses =>
                        "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"output_index\":0,\"delta\":\"done\"}\n\nevent: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"done\"}]}]}}\n\n",
                    ModelApi.GoogleGenerativeAi =>
                        "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"done\"}]},\"finishReason\":\"STOP\"}]}\n\n",
                    _ =>
                        "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"done\"}}\n\nevent: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"}}\n\nevent: message_stop\ndata: {\"type\":\"message_stop\"}\n\n"
                };
                return new(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
            }
            var response = api switch
            {
                ModelApi.OpenAiCompletions => """{"choices":[{"message":{"role":"assistant","content":"done"},"finish_reason":"stop"}]}""",
                ModelApi.OpenAiResponses => """{"status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"done"}]}]}""",
                ModelApi.GoogleGenerativeAi => """{"candidates":[{"content":{"role":"model","parts":[{"text":"done"}]},"finishReason":"STOP"}]}""",
                _ => """{"type":"message","role":"assistant","content":[{"type":"text","text":"done"}],"stop_reason":"end_turn"}"""
            };
            return new(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
        }
    }
}
