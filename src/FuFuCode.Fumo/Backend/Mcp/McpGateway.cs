using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using FuFuCode.Core.Diagnostics;

namespace FuFuCode.Core.Backend;

/// <summary>
/// <c>mcp</c> 集合入口：常驻暴露单个工具，按需查看服务器/工具 Schema、发起调用，
/// 并支持按服务器增量热增删改、启停与重连（无需 <c>/reload</c>，未改动服务器不断连）。
/// </summary>
public sealed class McpGatewayDispatcher(IPureToolDispatcher inner, McpManager manager) : IPureToolDispatcher
{
    public const string ToolName = CapabilityNames.Mcp;
    private const string TrustImmutableMessage =
        "模型不能修改 trustProjectConfig；请由人类在 ~/.fumo/mcp.json 中手动配置。";

    public IPureToolDispatcher Inner => inner;

    public CapabilityDescriptor? DescribeTool(string name) =>
        string.Equals(name, ToolName, StringComparison.Ordinal)
            ? CapabilityDescriptor.External(Definition, ToolSource.Meta, "gateway:mcp") with
            {
                Pools = [new("mcp", 4)],
                MaxResultChars = 48 * 1024,
                IsReadOnlyCall = IsReadOnlyCall,
                CustomClaim = BuildClaim,
            }
            : inner.DescribeTool(name);

    /// <summary>可选授权来源；向 <c>project</c>/<c>global</c> 持久化会校验对应 <see cref="ModelGrant"/>。</summary>
    public ModelAuthority? Authority { get; set; }

    /// <summary>动态配置需要成员授权；查看与调用已有服务器仍由 MCP 使用权限控制。</summary>
    public Func<AgentGrants>? AgentGrantsProvider { get; set; }
    internal static bool ChangesDefinition(string? action) => action is "upsert_server" or "remove_server" or "toggle_server";

    /// <summary>配置变更审计回调：<c>(action, serverName, scope)</c>。</summary>
    public Action<string, string, string>? OnChanged { get; set; }

    public static PureToolDefinition Definition { get; } = new(
        ToolName,
        "访问并热管理 MCP 服务器（默认 list_servers）：list_servers 查状态；list_tools 查工具（可省 server 并用 filter）；call 调用；upsert_server/remove_server/toggle_server 增量变更（默认 session）；reload 重载。",
        """
        {
            "type": "object",
            "properties": {
                "action": { "type": "string", "enum": ["list_servers", "list_tools", "call", "upsert_server", "remove_server", "toggle_server", "reload"], "description": "操作类型（默认 list_servers）" },
                "server": { "type": "string", "description": "服务器名（list_tools/reload 可省；兼容 name）" },
                "filter": { "type": "string", "description": "[list_tools] 按名称/描述筛选" },
                "tool": { "type": "string", "description": "[call] 工具名（兼容 toolName/tool_name）" },
                "arguments": { "type": ["object", "string"], "description": "[call] 工具参数对象或 JSON 字符串" },
                "scope": { "type": "string", "enum": ["session", "project", "global"], "description": "作用域，默认 session" },
                "enabled": { "type": "boolean", "description": "[toggle_server] 启停开关" },
                "config": { "type": ["object", "string"], "description": "[upsert_server] 服务器配置对象或 JSON 字符串" }
            }
        }
        """);

    /// <summary>
    /// list_servers / list_tools / call 声明共享读锁（并发度由 <c>Pools = [new("mcp", 4)]</c> 限流，不阻断文件工具）；
    /// 服务器增删改与重载独占 mcp 资源锁，避免配置变更期间并发调用读到半更新状态。
    /// </summary>
    public static ResourceClaim BuildClaim(PureToolCall call, string _)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return new("mcp", ResourceAccess.Exclusive);
            if (!doc.RootElement.TryGetProperty("action", out var action) || action.ValueKind == JsonValueKind.Null)
                return new("mcp", ResourceAccess.Read);
            if (action.ValueKind != JsonValueKind.String)
                return new("mcp", ResourceAccess.Exclusive);
            var raw = action.GetString();
            if (string.IsNullOrWhiteSpace(raw))
                return new("mcp", ResourceAccess.Read);
            return raw.Trim().ToLowerInvariant() is "list_servers" or "list_tools" or "call"
                ? new("mcp", ResourceAccess.Read)
                : new("mcp", ResourceAccess.Exclusive);
        }
        catch (JsonException)
        {
            return new("mcp", ResourceAccess.Exclusive);
        }
    }

    /// <summary>判断一次 <c>mcp</c> 调用是否严格只读（仅 <c>list_servers</c> 不会启动外部进程或改配置）。</summary>
    public static bool IsReadOnlyCall(PureToolCall call)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (!doc.RootElement.TryGetProperty("action", out var action) || action.ValueKind == JsonValueKind.Null)
                return true;
            if (action.ValueKind != JsonValueKind.String) return false;
            var raw = action.GetString();
            return string.IsNullOrWhiteSpace(raw) ||
                   string.Equals(raw.Trim(), "list_servers", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(call.Name, ToolName, StringComparison.Ordinal))
            return inner.DispatchAsync(call, cancellationToken);
        return HandleAsync(call, cancellationToken);
    }

    private async Task<PureToolResult> HandleAsync(PureToolCall call, CancellationToken cancellationToken)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");

            if (ContainsTrustFlag(root))
                return new PureToolResult(call.Id, false, TrustImmutableMessage);

            if (!ToolJsonArgs.TryGetNormalizedAction(root, "list_servers", out var action, out var actionErr))
                return new PureToolResult(call.Id, false, actionErr!);
            if (ChangesDefinition(action) && AgentGrantsProvider?.Invoke().HasFlag(AgentGrants.DynamicTools) == false)
                return new PureToolResult(call.Id, false, "当前成员未获 DynamicTools 授权，不能修改 MCP 服务器配置。");

            switch (action)
            {
                case "list_servers":
                {
                    await manager.SyncFromDiskIfChangedAsync(cancellationToken).ConfigureAwait(false);
                    var statuses = manager.ListStatuses();
                    var errors = manager.ConfigErrors;
                    if (statuses.Count == 0 && errors.Count == 0)
                        return new PureToolResult(call.Id, true, "没有配置任何 MCP 服务器。");

                    var sb = new StringBuilder();
                    if (statuses.Count == 0)
                    {
                        sb.AppendLine("没有配置任何 MCP 服务器。");
                    }
                    else
                    {
                        sb.AppendLine("MCP 服务器：");
                        foreach (var status in statuses)
                        {
                            var state = !status.Config.Enabled
                                ? "disabled"
                                : status.Connected ? "connected" : "idle";
                            var summary = McpConfigLoader.RedactServerSummary(status.Config);
                            sb.Append("- ").Append(status.Config.Name)
                                .Append('（').Append(status.Config.Transport)
                                .Append(", ").Append(status.Scope)
                                .Append(", ").Append(state).Append('）');
                            if (summary.Length > 0) sb.Append("：").Append(summary);
                            sb.AppendLine();
                        }
                    }
                    if (errors.Count > 0)
                    {
                        sb.AppendLine("配置警告：");
                        foreach (var err in errors) sb.Append("- ").AppendLine(err);
                    }
                    return new PureToolResult(call.Id, true, sb.ToString().TrimEnd());
                }
                case "list_tools":
                {
                    var server = ToolJsonArgs.ReadOptionalString(root, "server", "name")?.Trim();
                    var filter = String(root, "filter")?.Trim();
                    if (!string.IsNullOrWhiteSpace(server))
                    {
                        var tools = await manager.ListToolsAsync(server, cancellationToken).ConfigureAwait(false);
                        if (tools.Count == 0)
                            return new PureToolResult(call.Id, true, $"服务器 '{server}' 没有声明工具。");

                        var matched = string.IsNullOrEmpty(filter)
                            ? tools
                            : tools.Where(t => t.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                                               t.Description.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
                        if (matched.Count == 0)
                            return new PureToolResult(call.Id, true, $"服务器 '{server}' 中没有匹配 '{filter}' 的工具（共 {tools.Count} 个）。");

                        var builder = new StringBuilder();
                        builder.Append("服务器 ").Append(server).Append(" 的工具（")
                            .Append(string.IsNullOrEmpty(filter) ? $"共 {tools.Count} 个" : $"匹配 {matched.Count}/{tools.Count} 个")
                            .AppendLine("）：");
                        foreach (var tool in matched)
                        {
                            builder.Append("- ").Append(tool.Name);
                            if (tool.Description.Length > 0) builder.Append("：").Append(tool.Description);
                            builder.AppendLine();
                            var schema = tool.InputSchemaJson.Length > 4000
                                ? tool.InputSchemaJson[..SafeSlice(tool.InputSchemaJson, 4000)] + "…"
                                : tool.InputSchemaJson;
                            builder.Append("  inputSchema: ").AppendLine(schema);
                        }
                        return new PureToolResult(call.Id, true, CapHardLimit(builder.ToString()));
                    }

                    await manager.SyncFromDiskIfChangedAsync(cancellationToken).ConfigureAwait(false);
                    var enabledServers = manager.ListStatuses()
                        .Where(s => s.Config.Enabled)
                        .Select(s => s.Config.Name)
                        .ToArray();
                    if (enabledServers.Length == 0)
                        return new PureToolResult(call.Id, true, "当前没有已启用的 MCP 服务器（可用 list_servers 或 upsert_server 查看或配置）。");

                    var scanBuilder = new StringBuilder();
                    var scanErrors = new List<string>();
                    var totalScanned = 0;
                    var totalMatched = 0;
                    foreach (var name in enabledServers)
                    {
                        IReadOnlyList<McpToolInfo> tools;
                        try
                        {
                            tools = await manager.ListToolsAsync(name, cancellationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            scanErrors.Add($"{name}：{ex.Message}");
                            continue;
                        }

                        totalScanned += tools.Count;
                        var matched = string.IsNullOrEmpty(filter)
                            ? tools
                            : tools.Where(t => name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                                               t.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                                               t.Description.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
                        if (matched.Count == 0) continue;

                        totalMatched += matched.Count;
                        scanBuilder.AppendLine($"## {name}（{(string.IsNullOrEmpty(filter) ? $"共 {tools.Count} 个" : $"匹配 {matched.Count}/{tools.Count} 个")}）");
                        foreach (var tool in matched)
                        {
                            scanBuilder.Append("- ").Append(tool.Name);
                            if (tool.Description.Length > 0) scanBuilder.Append("：").Append(tool.Description);
                            scanBuilder.AppendLine();
                            var schema = tool.InputSchemaJson.Length > 4000
                                ? tool.InputSchemaJson[..SafeSlice(tool.InputSchemaJson, 4000)] + "…"
                                : tool.InputSchemaJson;
                            scanBuilder.Append("  inputSchema: ").AppendLine(schema);
                        }
                    }

                    if (totalMatched == 0 && scanErrors.Count == enabledServers.Length)
                        return new PureToolResult(call.Id, false, "扫描已启用 MCP 服务器失败：\n" + string.Join('\n', scanErrors.Select(e => "- " + e)));

                    var header = string.IsNullOrEmpty(filter)
                        ? $"已扫描 {enabledServers.Length} 个已启用 MCP 服务器（共 {totalScanned} 个工具）："
                        : $"已扫描 {enabledServers.Length} 个已启用 MCP 服务器，匹配 '{filter}' 共 {totalMatched}/{totalScanned} 个工具：";
                    var combined = new StringBuilder(header);
                    if (scanBuilder.Length > 0)
                    {
                        combined.AppendLine();
                        combined.Append(scanBuilder);
                    }
                    else
                    {
                        combined.Append("\n（无匹配工具）");
                    }
                    if (scanErrors.Count > 0)
                    {
                        combined.AppendLine("\n部分服务器查询失败：");
                        foreach (var err in scanErrors) combined.Append("- ").AppendLine(err);
                    }
                    return new PureToolResult(call.Id, true, CapHardLimit(combined.ToString().TrimEnd()));
                }
                case "call":
                {
                    var server = ToolJsonArgs.ReadOptionalString(root, "server", "name")?.Trim();
                    var tool = ToolJsonArgs.ReadOptionalString(root, "tool", "toolName", "tool_name")?.Trim();
                    if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(tool))
                        return new PureToolResult(call.Id, false, "call 需要参数 'server' 与 'tool'。");

                    if (!ToolJsonArgs.TryGetJsonObjectJson(root, "arguments", out var argsJson, out var argsErr))
                        return new PureToolResult(call.Id, false, argsErr!);
                    using var parsedArgs = JsonDocument.Parse(argsJson ?? "{}");
                    var arguments = parsedArgs.RootElement;

                    McpCallResult result;
                    using (var mcpSpan = PerfTracer.Step("mcp.call", "server", server))
                    {
                        mcpSpan.Tag("tool", tool);
                        result = await manager.CallAsync(server!, tool!, arguments.Clone(), cancellationToken)
                            .ConfigureAwait(false);
                        mcpSpan.Tag("ok", result.Success);
                        mcpSpan.Tag("resultChars", result.Content?.Length ?? 0);
                        if (!result.Success) mcpSpan.Fail("mcp_failed");
                    }
                    // MCP 输出视为不可信数据，显式标注来源。完整文本保留至硬上限（供事件日志与 recall 检索），
                    // 回填上下文的预算由 NativeAgentLoop 按 CapabilityDescriptor.MaxResultChars 统一裁剪。
                    var content = $"[MCP {server}/{tool}]\n{result.Content}";
                    return new PureToolResult(call.Id, result.Success, CapHardLimit(content));
                }
                case "upsert_server":
                {
                    var server = ToolJsonArgs.ReadOptionalString(root, "server", "name")?.Trim();
                    if (!McpConfigLoader.IsValidServerName(server))
                        return new PureToolResult(call.Id, false,
                            "upsert_server 需要合法参数 'server'（^[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}$ 且不含 '..'）。");
                    if (!TryReadScope(root, out var scope, out var scopeError))
                        return new PureToolResult(call.Id, false, scopeError!);
                    if (!ToolJsonArgs.TryGetJsonObjectJson(root, "config", out var configJson, out var configErr) || configJson is null)
                        return new PureToolResult(call.Id, false, configErr ?? "upsert_server 需要对象参数 'config'。");
                    using var configDoc = JsonDocument.Parse(configJson);
                    var configElem = configDoc.RootElement;
                    if (scope != "session")
                        Authority?.Demand(scope == "project" ? ModelGrant.SaveProject : ModelGrant.SaveGlobal);
                    var parsed = McpConfigLoader.ParseServerElement(server!, configElem);
                    var message = await manager.UpsertServerAsync(parsed, configElem, scope, cancellationToken)
                        .ConfigureAwait(false);
                    OnChanged?.Invoke("upsert_server", server!, scope);
                    return new PureToolResult(call.Id, true, message);
                }
                case "remove_server":
                {
                    var server = ToolJsonArgs.ReadOptionalString(root, "server", "name")?.Trim();
                    if (!McpConfigLoader.IsValidServerName(server))
                        return new PureToolResult(call.Id, false, "remove_server 需要合法参数 'server'。");
                    if (!TryReadScope(root, out var scope, out var scopeError))
                        return new PureToolResult(call.Id, false, scopeError!);
                    if (scope != "session")
                        Authority?.Demand(scope == "project" ? ModelGrant.SaveProject : ModelGrant.SaveGlobal);
                    var message = await manager.RemoveServerAsync(server!, scope, cancellationToken)
                        .ConfigureAwait(false);
                    OnChanged?.Invoke("remove_server", server!, scope);
                    return new PureToolResult(call.Id, true, message);
                }
                case "toggle_server":
                {
                    var server = ToolJsonArgs.ReadOptionalString(root, "server", "name")?.Trim();
                    if (!McpConfigLoader.IsValidServerName(server))
                        return new PureToolResult(call.Id, false, "toggle_server 需要合法参数 'server'。");
                    if (!root.TryGetProperty("enabled", out var enabledElem) ||
                        enabledElem.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return new PureToolResult(call.Id, false, "toggle_server 需要布尔参数 'enabled'。");
                    if (!TryReadScope(root, out var scope, out var scopeError))
                        return new PureToolResult(call.Id, false, scopeError!);
                    if (scope != "session")
                        Authority?.Demand(scope == "project" ? ModelGrant.SaveProject : ModelGrant.SaveGlobal);
                    var enabled = enabledElem.GetBoolean();
                    var message = await manager.ToggleServerAsync(server!, enabled, scope, cancellationToken)
                        .ConfigureAwait(false);
                    OnChanged?.Invoke(enabled ? "enable_server" : "disable_server", server!, scope);
                    return new PureToolResult(call.Id, true, message);
                }
                case "reload":
                {
                    var server = ToolJsonArgs.ReadOptionalString(root, "server", "name")?.Trim();
                    var message = await manager.ReloadAsync(string.IsNullOrEmpty(server) ? null : server, cancellationToken)
                        .ConfigureAwait(false);
                    return new PureToolResult(call.Id, true, message);
                }
                default:
                    return new PureToolResult(call.Id, false,
                        $"未知 action '{action}'；支持 list_servers / list_tools / call / upsert_server / remove_server / toggle_server / reload。");
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (UnauthorizedAccessException error)
        {
            return new PureToolResult(call.Id, false, error.Message);
        }
        catch (McpException error)
        {
            return new PureToolResult(call.Id, false, "MCP 错误：" + error.Message);
        }
        catch (Exception error)
        {
            return new PureToolResult(call.Id, false, "MCP 调用失败：" + error.Message);
        }
    }

    private static bool ContainsTrustFlag(JsonElement root)
    {
        if (HasTrustProperty(root)) return true;
        if (root.TryGetProperty("config", out var cfg))
        {
            if (cfg.ValueKind == JsonValueKind.Object && HasTrustProperty(cfg))
                return true;
            if (cfg.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(cfg.GetString()))
            {
                try
                {
                    using var doc = JsonDocument.Parse(cfg.GetString()!);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object && HasTrustProperty(doc.RootElement))
                        return true;
                }
                catch (JsonException) { }
            }
        }
        return false;
    }

    private static bool HasTrustProperty(JsonElement obj)
    {
        foreach (var prop in obj.EnumerateObject())
            if (string.Equals(prop.Name, "trustProjectConfig", StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static bool TryReadScope(JsonElement root, out string scope, out string? error)
    {
        scope = "session";
        error = null;
        if (!root.TryGetProperty("scope", out var elem) || elem.ValueKind == JsonValueKind.Null)
            return true;
        if (elem.ValueKind != JsonValueKind.String)
        {
            error = "参数 'scope' 必须是字符串（session / project / global）。";
            return false;
        }
        var raw = elem.GetString()?.Trim();
        if (string.IsNullOrEmpty(raw))
            return true;
        var normalized = raw.ToLowerInvariant();
        if (normalized is "session" or "project" or "global")
        {
            scope = normalized;
            return true;
        }
        error = $"无效作用域 '{raw}'；仅支持 session / project / global。";
        return false;
    }

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    // 仅防极端大响应撑爆内存/事件日志；常规上下文裁剪交给 NativeAgentLoop（带 recall 指针），避免双重截断丢原文。
    internal const int HardResultLimitChars = 512 * 1024;

    internal static string CapHardLimit(string text)
    {
        if (text.Length <= HardResultLimitChars) return text;
        var cut = text.LastIndexOf('\n', HardResultLimitChars - 1);
        if (cut < HardResultLimitChars / 2) cut = HardResultLimitChars;
        cut = SafeSlice(text, cut);
        var omitted = text.Length - cut;
        return $"{text[..cut]}\n... [MCP 输出超过 {HardResultLimitChars / 1024}K 硬上限，已截断省略末尾 {omitted} 字符]";
    }

    private static int SafeSlice(string text, int length) =>
        length > 0 && length < text.Length && char.IsHighSurrogate(text[length - 1]) ? length - 1 : Math.Clamp(length, 0, text.Length);
}
