using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FuFuCode.Core.Backend;

public sealed partial class ScriptCatalog
{
    public const string ToolName = CapabilityNames.Script;

    public static PureToolDefinition Definition { get; } = new(
        ToolName,
        "管理并调用动态脚本（JSON/JS/Lua/C#，默认 list）：list 列已挂载；scaffold 模板；test 试跑；mount 挂载；unmount 卸载；call 执行。JS/Lua 注入 args 对象与 input。",
        """{"type":"object","properties":{"action":{"type":"string","enum":["list","scaffold","test","mount","unmount","call"],"description":"操作（默认 list）：list | scaffold | test | mount | unmount | call"},"language":{"type":"string","enum":["json","js","lua","csharp"],"description":"[scaffold] 语言，默认 js"},"tool":{"type":["object","string"],"description":"[test/mount] 工具定义（含 name/description/source 等，language/parameters 可省）"},"sample":{"type":["object","string"],"description":"[test/scaffold] 样例参数对象或 JSON 字符串"},"scope":{"type":"string","enum":["session","team","project","global"],"description":"[mount/unmount] 默认 session；[list/call] 可选过滤。team 仅限获 ShareTools 的当前团队成员，支持纯 JSON/JS/Lua"},"name":{"type":"string","description":"[unmount/call] 目标脚本名"},"arguments":{"type":["object","string"],"description":"[call] 参数对象或 JSON 字符串"}}}""");

    /// <summary><c>list</c> 与 <c>scaffold</c>（含省略/空 action）严格只读，可在 Plan 模式执行且不触发检查点。</summary>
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
                   raw.Trim().ToLowerInvariant() is "list" or "scaffold";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>list/scaffold 并发只读；mount/unmount 独占 script 目录锁；test/call 可能触碰工作区，保持双向屏障。</summary>
    public static ResourceClaim BuildClaim(PureToolCall call, string _)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return new("*", ResourceAccess.Barrier);
            if (!doc.RootElement.TryGetProperty("action", out var action) || action.ValueKind == JsonValueKind.Null)
                return new("script", ResourceAccess.Read);
            if (action.ValueKind != JsonValueKind.String)
                return new("*", ResourceAccess.Barrier);
            var raw = action.GetString();
            if (string.IsNullOrWhiteSpace(raw))
                return new("script", ResourceAccess.Read);
            return raw.Trim().ToLowerInvariant() switch
            {
                "list" or "scaffold" => new("script", ResourceAccess.Read),
                "mount" or "unmount" => new("script", ResourceAccess.Exclusive),
                _ => new("*", ResourceAccess.Barrier),
            };
        }
        catch (JsonException)
        {
            return new("*", ResourceAccess.Barrier);
        }
    }

    public Capability Tool() => new(
        CapabilityDescriptor.Meta(Definition, ToolEffect.Unknown) with
        {
            MaxResultChars = 48 * 1024,
            IsReadOnlyCall = IsReadOnlyCall,
            CustomClaim = BuildClaim,
        },
        async (call, ct) =>
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            var args = doc.RootElement;
            if (args.ValueKind != JsonValueKind.Object)
                return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");

            string action;
            if (args.TryGetProperty("action", out var actionElem) && actionElem.ValueKind != JsonValueKind.Null)
            {
                if (actionElem.ValueKind != JsonValueKind.String)
                    return new PureToolResult(call.Id, false, "参数 'action' 必须是字符串（list / scaffold / test / mount / unmount / call）。");
                var raw = actionElem.GetString();
                action = string.IsNullOrWhiteSpace(raw) ? "list" : raw.Trim().ToLowerInvariant();
            }
            else
            {
                action = "list";
            }

            try
            {
                if (action is ("test" or "mount" or "unmount" or "call") && !DynamicToolsAllowed)
                    return new PureToolResult(call.Id, false, DynamicToolsDenied);
                var scope = Scope(args);
                if (action == "call")
                    return await CallResult(call.Id, args, scope, ct).ConfigureAwait(false);

                var output = action switch
                {
                    "list" => await ListScriptsAsync(scope, ct).ConfigureAwait(false),
                    "scaffold" => await Scaffold(args, ct).ConfigureAwait(false),
                    "test" => await Test(scope ?? new("session"), From(args), args, ct).ConfigureAwait(false),
                    "mount" => await Mount(scope ?? new("session"), args, ct).ConfigureAwait(false),
                    "unmount" => await Unmount(scope ?? new("session"), args, ct).ConfigureAwait(false),
                    var unknown => throw new ArgumentException($"未知 action '{unknown}'；支持 list / scaffold / test / mount / unmount / call。")
                };
                return new PureToolResult(call.Id, true, output);
            }
            catch (OperationCanceledException) { throw; }
            catch (KeyNotFoundException ex)
            {
                return new PureToolResult(call.Id, false, $"未找到脚本或作用域项：'{ex.Message}'。");
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or FormatException or NotSupportedException or UnauthorizedAccessException)
            {
                return new PureToolResult(call.Id, false, ex.Message);
            }
        });

    public async Task<string> InspectJsonAsync(CancellationToken ct = default)
    {
        await _change.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var team = CurrentTeam();
            var teamModules = _services.All<ScriptRoute>().Where(r => r.Scope == team).Select(r => r.ModuleId).ToHashSet(StringComparer.Ordinal);
            var sample = log.InspectContext();
            var errors = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, issue) in _manifestIssues)
            {
                if (issue.Status == "blocked" || key.Scope.Name == "team" && key.Scope != team) continue;
                var folder = Folder(key.Scope);
                errors[key.Name.Length == 0 ? folder : Path.Combine(folder, key.Name + ".json")] = issue.Detail;
            }
            var json = JsonSerializer.Serialize(new
            {
                generation = log.CurrentGeneration,
                approval = permissions().Level.ToString(),
                prefix = sample.Request?.Prefix,
                cache = new
                {
                    state = sample.State.ToString(),
                    generation = sample.Generation,
                    sampleSequence = sample.SampleSequence,
                    promptTokens = sample.PromptTokens,
                    cachedTokens = sample.CachedTokens,
                    hitRate = sample.HitRate,
                    reason = sample.CacheUnknownReason
                },
                context = new
                {
                    capacityTokens = sample.Request?.CapacityTokens,
                    remainingTokens = sample.RemainingTokens,
                    windowShare = sample.WindowShare,
                    eventCount = log.Count
                },
                grants = authority.Effective.ToString(),
                tools = Capabilities.Select(c => c.Descriptor.Definition),
                modules = _services.Status.Where(m => !m.Id.StartsWith("team:", StringComparison.Ordinal) || teamModules.Contains(m.Id)),
                errors,
                loadedCSharpVersions = DynamicCSharp.LoadedVersions,
                restartSuggested = DynamicCSharp.LoadedVersions >= 64
            });
            if (team is { } bound) DemandTeam(bound);
            return json;
        }
        finally { _change.Release(); }
    }

    private static Task<string> Scaffold(JsonElement args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var language = args.TryGetProperty("language", out var langElem) && langElem.ValueKind == JsonValueKind.String &&
                       !string.IsNullOrWhiteSpace(langElem.GetString())
            ? langElem.GetString()!.Trim().ToLowerInvariant()
            : "js";
        string code = language switch { "lua" => "return input", "js" or "csharp" => "return input;", "json" => "{\"constant\":true}", _ => throw new NotSupportedException(language) };
        return Task.FromResult(JsonSerializer.Serialize(new
        {
            tool = new { name = "echo_json", description = "返回输入", parameters = new { type = "object" }, language, source = code },
            typescript = ScriptTypes.Generate(lua: false),
            lua = ScriptTypes.Generate(lua: true)
        }));
    }

    private async Task<string> ListScriptsAsync(SourceScope? filter, CancellationToken ct)
    {
        var entries = await ListEntriesAsync(filter, ct).ConfigureAwait(false);
        if (entries.Length == 0) return "当前没有已挂载的动态脚本工具。";
        var sb = new StringBuilder();
        sb.AppendLine($"动态脚本工具（共 {entries.Length} 个）：");
        foreach (var (entry, tool) in entries)
        {
            sb.Append("- ").Append(entry.Name).Append(" [").Append(entry.Scope);
            if (tool is not null) sb.Append(", ").Append(tool.Language);
            sb.Append(", ").Append(entry.Status).Append(']');
            if (tool is not null) sb.Append("：").Append(tool.Description);
            else if (!string.IsNullOrWhiteSpace(entry.Detail)) sb.Append("：").Append(entry.Detail);
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd();
    }

    private static ScriptTool From(JsonElement args)
    {
        if (!args.TryGetProperty("tool", out var toolElem) || toolElem.ValueKind == JsonValueKind.Null)
            throw new InvalidDataException("缺少工具描述符 'tool'。");

        JsonElement rawTool = toolElem;
        JsonDocument? parsedDoc = null;
        if (toolElem.ValueKind == JsonValueKind.String)
        {
            var raw = toolElem.GetString();
            if (string.IsNullOrWhiteSpace(raw))
                throw new InvalidDataException("缺少工具描述符 'tool'。");
            parsedDoc = JsonDocument.Parse(raw);
            rawTool = parsedDoc.RootElement;
        }
        try
        {
            if (rawTool.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("参数 'tool' 必须是 JSON 对象。");
            var normalized = NormalizeToolElement(rawTool);
            var tool = normalized.Deserialize<ScriptTool>(Json) ?? throw new InvalidDataException("缺少工具描述符");
            return Validate(tool);
        }
        finally
        {
            parsedDoc?.Dispose();
        }
    }

    private static JsonElement NormalizeToolElement(JsonElement rawTool)
    {
        var obj = JsonObject.Create(rawTool) ?? [];
        if (obj["name"] is JsonValue nameVal && nameVal.TryGetValue<string>(out var rawName))
            obj["name"] = rawName.Trim();

        if (!obj.TryGetPropertyValue("language", out var langNode) || langNode is null ||
            (langNode is JsonValue lv && lv.TryGetValue<string>(out var ls) && string.IsNullOrWhiteSpace(ls)))
        {
            obj["language"] = "js";
        }
        else if (langNode is JsonValue lvv && lvv.TryGetValue<string>(out var lstr))
        {
            obj["language"] = lstr.Trim().ToLowerInvariant();
        }

        if (!obj.TryGetPropertyValue("parameters", out var paramNode) || paramNode is null ||
            (paramNode is JsonValue pv && pv.TryGetValue<string>(out var ps) && string.IsNullOrWhiteSpace(ps)))
        {
            obj["parameters"] = JsonNode.Parse("""{"type":"object","properties":{}}""");
        }
        else if (paramNode is JsonValue psv && psv.TryGetValue<string>(out var pstr))
        {
            JsonNode? parsedParam;
            try { parsedParam = JsonNode.Parse(pstr); }
            catch (JsonException) { throw new InvalidDataException("tool.parameters 不是合法的 JSON Schema。"); }
            if (parsedParam is not JsonObject paramObj)
                throw new InvalidDataException("tool.parameters 必须是 JSON 对象。");
            if (!paramObj.ContainsKey("type"))
                paramObj["type"] = "object";
            obj["parameters"] = paramObj;
        }
        else if (paramNode is JsonObject existingParam && !existingParam.ContainsKey("type"))
        {
            existingParam["type"] = "object";
        }

        return JsonSerializer.SerializeToElement(obj, Json);
    }

    private static string Sample(JsonElement args) =>
        ReadObjectJson(args, "sample");

    private static string ReadObjectJson(JsonElement args, string key)
    {
        if (!args.TryGetProperty(key, out var elem) || elem.ValueKind == JsonValueKind.Null)
            return "{}";
        if (elem.ValueKind == JsonValueKind.Object)
            return elem.GetRawText();
        if (elem.ValueKind == JsonValueKind.String)
        {
            var raw = elem.GetString();
            if (string.IsNullOrWhiteSpace(raw))
                return "{}";
            using var parsed = JsonDocument.Parse(raw);
            if (parsed.RootElement.ValueKind != JsonValueKind.Object)
                throw new ArgumentException($"参数 '{key}' 必须是 JSON 对象。");
            return raw;
        }
        throw new ArgumentException($"参数 '{key}' 必须是 JSON 对象。");
    }
    private async Task<string> Test(SourceScope scope, ScriptTool tool, JsonElement args, CancellationToken ct)
    {
        DemandScopeTrust(scope);
        ValidateTeamTool(scope, tool);
        authority.Demand(Grant(tool));
        var result = await _runtime.RunAsync(tool, Sample(args), new Bindings(tool, new Snapshot(log, permissions()), new Notifications(new())), ct, log.CurrentGeneration);
        DemandTeam(scope);
        return result;
    }

    private void DemandManifestChange(SourceScope scope)
    {
        DemandDynamicTools();
        DemandScopeTrust(scope);
        if (scope.Name == "project") authority.Demand(ModelGrant.SaveProject);
        if (scope.Name == "global") authority.Demand(ModelGrant.SaveGlobal);
    }

    private async Task<string> Mount(SourceScope scope, JsonElement args, CancellationToken ct)
    {
        var tool = From(args);
        await Test(scope, tool, args, ct);
        await _change.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            DemandManifestChange(scope);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(tool, Json);
            if (scope.Name != "session")
                await SaveManifestAsync(scope, tool.Name, bytes, overwrite: true, ct, () => DemandManifestChange(scope)).ConfigureAwait(false);
            await Register(scope, tool, Convert.ToHexString(SHA256.HashData(bytes)), ct);
            return $"已挂载 {scope.Name}:{tool.Name}；本代使用 script(action=\"call\")。";
        }
        finally { _change.Release(); }
    }

    private async Task<string> Unmount(SourceScope scope, JsonElement args, CancellationToken ct)
    {
        if (!args.TryGetProperty("name", out var nameElem) || nameElem.ValueKind != JsonValueKind.String ||
            nameElem.GetString()?.Trim() is not { Length: > 0 } name)
            throw new ArgumentException("缺少必需字符串参数 'name'。");
        await _change.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (scope.Name == "team") await RefreshScopeAsync(scope, ct).ConfigureAwait(false);
            DemandManifestChange(scope);
            if (!_sources.ContainsKey((scope, name))) throw new KeyNotFoundException(name);
            if (scope.Name != "session") DeleteManifest(scope, Path.Combine(Folder(scope), name + ".json"));
            await Remove(scope, name); return $"已撤回 {scope.Name}:{name}";
        }
        finally { _change.Release(); }
    }

    private async Task<string> SaveManifestAsync(SourceScope scope, string name, byte[] bytes, bool overwrite, CancellationToken ct,
        Action? recheckMember = null)
    {
        if (bytes.Length > MaxManifestBytes) throw new InvalidDataException("脚本清单过大。");
        DemandScopeTrust(scope);
        var folder = Folder(scope);
        EnsureLocal(folder);
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, name + ".json");
        EnsureLocal(target);
        var temp = target + "." + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            recheckMember?.Invoke();
            DemandScopeTrust(scope);
            EnsureLocal(target);
            File.Move(temp, target, overwrite);
            return target;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private void DeleteManifest(SourceScope scope, string file)
    {
        EnsureLocal(file);
        DemandTeam(scope);
        File.Delete(file);
    }

    public async Task<IReadOnlyList<DynamicCapabilityEntry>> ListDynamicAsync(CancellationToken ct) =>
        (await ListEntriesAsync(null, ct).ConfigureAwait(false)).Select(item => item.Entry).ToArray();

    // 状态与脚本描述必须来自同一次受锁快照，不能按公开的 "team" 名称再次查找另一队的同名工具。
    private async Task<(DynamicCapabilityEntry Entry, ScriptTool? Tool)[]> ListEntriesAsync(SourceScope? filter, CancellationToken ct)
    {
        await _change.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await RefreshCatalogAsync(ct).ConfigureAwait(false);
            if (filter is { } requested) DemandTeam(requested);
            var team = CurrentTeam();
            bool Visible(SourceScope scope) => (filter is null || scope == filter) && (scope.Name != "team" || scope == team);
            var routes = Capabilities.ToDictionary(c => c.Descriptor.Name, c => c.Descriptor.Origin, StringComparer.Ordinal);
            var grants = authority.Effective;
            var dynamicAllowed = DynamicToolsAllowed;
            var trusted = IsProjectTrusted;
            var entries = new List<(DynamicCapabilityEntry Entry, ScriptTool? Tool)>();
            foreach (var (key, source) in _sources)
            {
                if (!Visible(key.Scope)) continue;
                var (scope, name) = (key.Scope.Name, key.Name);
                var grant = Grant(source.Tool);
                var (status, detail) = scope == "project" && !trusted ? ("blocked", ProjectBlocked)
                    : !dynamicAllowed ? ("disabled", DynamicToolsDenied)
                    : (grants & grant) != grant ? ("disabled", "该操作需要用户授权：" + grant)
                    : routes.GetValueOrDefault(name) != $"script:{scope}" ? ("shadowed", routes.GetValueOrDefault(name))
                    : ("active", null);
                entries.Add((new(DynamicCapabilityKind.Script, name, scope, status, detail, CanSave: scope == "session", CanRemove: true), source.Tool));
            }
            foreach (var (key, issue) in _manifestIssues)
                if (Visible(key.Scope))
                    entries.Add((new(DynamicCapabilityKind.Script, key.Name, key.Scope.Name, issue.Status, issue.Detail, CanRemove: key.Name.Length > 0), null));
            if (team is { } bound) DemandTeam(bound);
            return entries.OrderBy(e => e.Entry.Name, StringComparer.Ordinal).ThenBy(e => e.Entry.Scope, StringComparer.Ordinal).ToArray();
        }
        finally { _change.Release(); }
    }

    public async Task<string> ManageDynamicAsync(DynamicCapabilityAction action, string name, string scope, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var bound = ResolveScope(scope);
        await _change.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            DemandTeam(bound);
            switch (action)
            {
                case DynamicCapabilityAction.SaveProject:
                case DynamicCapabilityAction.SaveGlobal:
                    if (scope != "session") throw new ArgumentException("只能保存会话脚本。", nameof(scope));
                    if (!_sources.TryGetValue((bound, name), out var source)) throw new KeyNotFoundException(name);
                    var destination = new SourceScope(action == DynamicCapabilityAction.SaveProject ? "project" : "global");
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(source.Tool, Json);
                    var target = await SaveManifestAsync(destination, name, bytes, overwrite: false, ct).ConfigureAwait(false);
                    await LoadManifestAsync(destination, name, target, CancellationToken.None).ConfigureAwait(false);
                    return $"已保存脚本 {destination.Name}:{name}，并保留当前会话版本。";
                case DynamicCapabilityAction.Remove:
                    if (scope == "session")
                    {
                        if (!_sources.ContainsKey((bound, name))) throw new KeyNotFoundException(name);
                    }
                    else
                    {
                        var folder = Folder(bound);
                        EnsureLocal(folder);
                        var file = Directory.Exists(folder)
                            ? Directory.EnumerateFiles(folder, "*.json").FirstOrDefault(path => Path.GetFileNameWithoutExtension(path) == name)
                            : null;
                        if (file is not null) DeleteManifest(bound, file);
                        else if (!_sources.ContainsKey((bound, name))) throw new KeyNotFoundException(name);
                        _manifestIssues.Remove((bound, name));
                    }
                    await Remove(bound, name);
                    return $"已撤回 {scope}:{name}";
                default:
                    throw new ArgumentOutOfRangeException(nameof(action));
            }
        }
        finally { _change.Release(); }
    }

    private async Task<PureToolResult> CallResult(string callId, JsonElement args, SourceScope? filter, CancellationToken ct)
    {
        if (!args.TryGetProperty("name", out var nameElem) || nameElem.ValueKind != JsonValueKind.String ||
            nameElem.GetString()?.Trim() is not { Length: > 0 } name)
            return new PureToolResult(callId, false, "缺少必需参数 'name'。");
        if (filter is { Name: "team" } team)
        {
            await RefreshAsync(ct).ConfigureAwait(false);
            DemandTeam(team);
        }
        var candidates = Routes.Where(r => filter is null || r.Scope == filter).Select(r => r.Capability);
        var c = candidates.FirstOrDefault(c => c.Descriptor.Name == name);
        if (c is null)
        {
            var available = candidates.Select(item => item.Descriptor.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            var hint = available.Length == 0 ? "当前没有已挂载的动态脚本工具。" : $"可用：{string.Join("、", available)}。";
            return new PureToolResult(callId, false, $"未找到已挂载脚本工具 '{name}'；{hint}");
        }
        var argumentsJson = ReadObjectJson(args, "arguments");
        var r = await c.Execute(new(Guid.NewGuid().ToString("N"), name, argumentsJson), ct).ConfigureAwait(false);
        return new PureToolResult(callId, r.Success, r.Content) { Images = r.Images };
    }

    private SourceScope? Scope(JsonElement args) =>
        !args.TryGetProperty("scope", out var s) || s.ValueKind == JsonValueKind.Null ||
        (s.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(s.GetString()))
            ? null
            : ResolveScope(s.GetString()!.Trim().ToLowerInvariant());
}

internal static class ScriptTypes
{
    internal static string Generate(bool lua)
    {
        var text = new StringBuilder(lua
            ? "---@type string\ninput = ''\n---@type table\nargs = {}\n"
            : "declare const input: string;\ndeclare const args: Record<string, any>;\n");
        foreach (var method in typeof(IScriptServices).GetMethods().OrderBy(m => m.Name, StringComparer.Ordinal))
        {
            var name = method.Name == nameof(IScriptServices.Read) ? "service" : "emit";
            var parameters = method.GetParameters();
            if (lua)
            {
                foreach (var p in parameters) text.AppendLine($"---@param {p.Name} string");
                if (method.ReturnType != typeof(void)) text.AppendLine("---@return string?");
                text.AppendLine($"function {name}({string.Join(", ", parameters.Select(p => p.Name))}) end");
            }
            else text.AppendLine($"declare function {name}({string.Join(", ", parameters.Select(p => p.Name + ": string"))}): {(method.ReturnType == typeof(void) ? "void" : "string | null")};");
        }
        return text.ToString();
    }
}
