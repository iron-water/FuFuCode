using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;
using FuFuCode.Extensions.BrowserUse;

namespace FuFuCode.Extensions.Tests;

/// <summary>
/// Browser Use SDK v2 扩展（agent.browser-use）回归测试：
/// 验证经 ExtensionRuntime / KernelServices 按 ExternalBrowserBridge 反应式启停、
/// 经 NativeSessionFactory 挂载时严格强制 External + ToolEffect.Unknown 边界、
/// 动作别名与 snake_case 平铺参数归一化、browserId 透传与多模态截图抽取。
/// </summary>
internal static class BrowserUseExtensionTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = Path.Combine(Path.GetTempPath(), "fufucode-browser-use-ext-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var dataRoot = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var extRoot = Directory.CreateDirectory(Path.Combine(root, "ext")).FullName;
            var pkgDir = Directory.CreateDirectory(Path.Combine(extRoot, "agent.browser-use")).FullName;
            var manifestSrc = Path.Combine(FindRepoRoot(), "ext", "browser-use", "manifest.json");
            File.Copy(manifestSrc, Path.Combine(pkgDir, "manifest.json"), overwrite: true);

            var bridge = new FakeExternalBrowserBridge();
            await using var runtime = new ExtensionRuntime(new ExtensionRuntimeOptions
            {
                DataRoot = dataRoot,
                Face = null,
                Roots = [extRoot],
                WatchState = false,
                Factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["agent.browser-use"] = () => [new BrowserUseExtension()],
                },
            });
            await runtime.StartAsync(root);

            // 1) 默认随包启用，但宿主尚未提供 ExternalBrowserBridge：激活且声明 0 个工具（不伪造能力）
            checks.Check(runtime.IsActive("agent.browser-use"), "agent.browser-use 默认启用");
            checks.Check(!runtime.Tools.Capabilities.Any(c => c.Descriptor.Name.StartsWith("external_browser_", StringComparison.Ordinal)),
                "宿主尚未提供 ExternalBrowserBridge 时不声明外部浏览器工具");

            // 2) 显式停用后不暴露任何浏览器工具
            await runtime.SetEnabledAsync("agent.browser-use", false);
            checks.Check(!runtime.IsActive("agent.browser-use"), "停用 agent.browser-use 后不再激活");
            checks.Check(!runtime.Tools.Capabilities.Any(c => c.Descriptor.Name.StartsWith("external_browser_", StringComparison.Ordinal)),
                "停用时不向扩展工具表注册 external_browser_* 工具");

            // 2b) 重新启用（无桥接仍不声明工具）
            await runtime.SetEnabledAsync("agent.browser-use", true);
            checks.Check(runtime.IsActive("agent.browser-use"), "启用 agent.browser-use 后进入 Active");
            checks.Check(!runtime.Tools.Capabilities.Any(c => c.Descriptor.Name.StartsWith("external_browser_", StringComparison.Ordinal)),
                "启用但尚未提供 ExternalBrowserBridge 时仍不声明外部浏览器工具");

            // 3) 宿主发布 ExternalBrowserBridge：KernelServices 自动重新激活扩展并挂出 3 个工具
            var bridgeLease = await runtime.ProvideAsync<ExternalBrowserBridge>(bridge);
            var extTools = runtime.Tools.Capabilities
                .Where(c => c.Descriptor.Name.StartsWith("external_browser_", StringComparison.Ordinal))
                .ToArray();
            checks.Equal(3, extTools.Length, "提供 ExternalBrowserBridge 后自动注册 3 个外部浏览器工具");
            checks.Check(runtime.ComposePrompt() is null, "Browser Use 扩展不向系统提示词注入易变实时 URL");
            checks.Check(runtime.Panels.For("agent.browser-use").Count == 1 &&
                         !runtime.Panels.For("agent.browser-use")[0].IsSidebarPanel,
                "Browser Use 面板仅作详情页声明式面板，不泄漏到侧边栏");

            // 4) 经 NativeSessionFactory 接入 FUMO 核心：严格守住 External + ToolEffect.Unknown + ToolSource.Extension 边界
            var settings = new AppSettingsStore(new AppDataLayout(dataRoot));
            var binding = runtime.Bind(new KernelHost("test-session", root)
            {
                Agent = new AgentIdentity("test-session"),
            });
            using var native = (NativeCSharpChatSession)NativeSessionFactory.Create(
                settings,
                sessionId: "test-session",
                workspaceRoot: root,
                extensionTools: binding.Tools,
                extensionPrompt: binding.Prompt,
                host: binding.Host);
            var actionDesc = native.CapabilityBus!.Find(BrowserUseTools.ExternalActionTool);
            checks.Check(actionDesc is
            {
                Effects: ToolEffect.Unknown,
                Trust: TrustTier.External,
                Source: ToolSource.Extension,
                Origin: BrowserUseTools.ExtensionOrigin,
                IsReadOnlyCall: null,
            }, "经 NativeSessionFactory 挂载的工具强制保持 ToolEffect.Unknown / TrustTier.External / ToolSource.Extension");

            // 5) 动作别名 + snake_case 平铺参数 + browser_id 透传 + 多模态截图抽取
            var navResult = await native.CapabilityBus.DispatchAsync(new PureToolCall(
                "c1",
                BrowserUseTools.ExternalActionTool,
                """{"action":"open_url","url":"https://docs.example/next","wait_until":"domcontentloaded","browser_id":"edge-1"}"""));
            checks.Check(navResult.Success && bridge.LastAction == "navigate" && bridge.LastBrowserId == "edge-1" &&
                         bridge.LastObservedAgentId == "test-session",
                "动作别名、browser_id 与 CapabilityBus.CurrentAgentId 全部准确透传");
            using (var argDoc = JsonDocument.Parse(bridge.LastArgumentsJson!))
            {
                checks.Check(argDoc.RootElement.GetProperty("url").GetString() == "https://docs.example/next" &&
                             argDoc.RootElement.GetProperty("waitUntil").GetString() == "domcontentloaded" &&
                             !argDoc.RootElement.TryGetProperty("browserId", out _),
                    "平铺参数与 snake_case 字段正确归一化，browserId 不泄入扩展载荷");
            }

            bridge.NextResult = """{"ok":true,"url":"https://docs.example/next","image":"data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="}""";
            var shotResult = await native.CapabilityBus.DispatchAsync(new PureToolCall(
                "c2",
                BrowserUseTools.ExternalActionTool,
                """{"action":"screenshot","full_page":true,"tab_id":5}"""));
            checks.Check(shotResult.Success && shotResult.Images is { Count: 1 } &&
                         shotResult.Images[0].MimeType == "image/png" &&
                         !shotResult.Content.Contains("iVBORw0KGgo", StringComparison.Ordinal),
                "screenshot 自动抽取多模态 PureToolResult.Images 并清理 JSON 中大段 Base64");

            bridge.NextResult = """{"ok":true,"scope":"selection","content":"selected text"}""";
            var context = await native.CapabilityBus.DispatchAsync(new PureToolCall(
                "context", BrowserUseTools.ExternalActionTool,
                """{"action":"collect","browserId":"edge-1","arguments":{"scope":"selection","tab_id":42}}"""));
            using (var args = JsonDocument.Parse(bridge.LastArgumentsJson!))
                checks.Check(context.Success && context.Content.Contains("selected text", StringComparison.Ordinal) &&
                             bridge.LastAction == ExternalBrowserActions.Collect && bridge.LastObservedAgentId == "test-session" &&
                             bridge.LastBrowserId == "edge-1" && args.RootElement.GetProperty("tabId").GetInt32() == 42 &&
                             args.RootElement.GetProperty("scope").GetString() == "selection",
                    "FUMO 直接通过 browser-use 获取选区，使用同一浏览器、标签与会话，无需 WEB 客户端");

            bridge.NextResult = """{"ok":false,"error":"element not found"}""";
            var failResult = await native.CapabilityBus.DispatchAsync(new PureToolCall(
                "c3",
                BrowserUseTools.ExternalActionTool,
                """{"action":"click","selector":"#missing"}"""));
            checks.Check(!failResult.Success, "扩展返回 ok=false 时工具结果正确标记为失败");

            // 6) 撤回桥或停用扩展时工具可逆卸载
            await bridgeLease.DisposeAsync();
            checks.Check(!runtime.Tools.Capabilities.Any(c => c.Descriptor.Name.StartsWith("external_browser_", StringComparison.Ordinal)),
                "撤回 ExternalBrowserBridge 后扩展自动重新激活并撤回外部浏览器工具");

            await runtime.SetEnabledAsync("agent.browser-use", false);
            checks.Check(!runtime.IsActive("agent.browser-use"), "停用 agent.browser-use 成功");
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static string FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "FuFuCode.sln"))) return dir.FullName;
        throw new DirectoryNotFoundException("未找到 FuFuCode.sln 仓库根目录。");
    }

    private sealed class FakeExternalBrowserBridge : ExternalBrowserBridge
    {
        public override bool IsConnected => true;
        public override string? LastPageHost => "docs.example";

        public string? LastAction { get; private set; }
        public string? LastArgumentsJson { get; private set; }
        public string? LastBrowserId { get; private set; }
        public string? LastObservedAgentId { get; private set; }
        public string NextResult { get; set; } = """{"ok":true}""";

        public override Task<string> ExecuteAsync(string action, string argumentsJson, CancellationToken cancellationToken = default) =>
            ExecuteAsync(action, argumentsJson, null, null, cancellationToken);

        public override Task<string> ExecuteAsync(string action, string argumentsJson,
            string? browserId, string? agentId = null, CancellationToken cancellationToken = default)
        {
            LastAction = action;
            LastArgumentsJson = argumentsJson;
            LastBrowserId = browserId;
            LastObservedAgentId = agentId ?? CapabilityBus.CurrentAgentId;
            return Task.FromResult(NextResult);
        }
    }
}
