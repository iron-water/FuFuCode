using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fui;

internal sealed record FuiBrowserSettingDefinition(
    string Key,
    string JsonField,
    string Section,
    string Label,
    FuiSettingKind Kind,
    IReadOnlyList<FuiSettingOption> Options,
    string Detail,
    bool DefaultBool = false,
    string DefaultString = "");

/// <summary>
/// FUI /settings 对 &lt;dataRoot&gt;/browser-settings.json 中 5 项可锁浏览器权限的直连读写目录。
/// 每次修改仅原子更新目标字段，保留文件中其余所有人类偏好与站点列表。
/// </summary>
internal static class FuiBrowserSettingsCatalog
{
    internal const string SectionPermissions = "权限与智能体控制";
    internal const string SectionDeveloper = "开发者模式";

    private static readonly IReadOnlyList<FuiSettingOption> PermissionOptions = BuildPermissionOptions();

    internal static readonly IReadOnlyList<FuiBrowserSettingDefinition> Definitions =
    [
        Def(CapabilityRegistry.BrowserEnabled, "browserUseEnabled", SectionPermissions,
            "让智能体控制内置浏览器", FuiSettingKind.Toggle, [],
            "主开关：允许智能体使用内置浏览器工具；关闭时仍可手动使用。", defaultBool: true),
        Def(CapabilityRegistry.BrowserSiteTools, "enableSiteTools", SectionPermissions,
            "启用站点工具", FuiSettingKind.Toggle, [],
            "允许智能体调用已授权站点的专用浏览器工具。", defaultBool: true),
        Def(CapabilityRegistry.BrowserDefaultBrowse, "defaultBrowsePermission", SectionPermissions,
            "智能体浏览权限", FuiSettingKind.Choice, PermissionOptions,
            "未单独配置的域名的默认浏览放行策略（approval / allow / block）。", defaultString: "allow"),
        Def(CapabilityRegistry.BrowserDefaultDownload, "defaultDownloadPermission", SectionPermissions,
            "智能体下载权限", FuiSettingKind.Choice, PermissionOptions,
            "是否允许智能体触发内置浏览器文件下载（approval / allow / block）。", defaultString: "allow"),
        Def(CapabilityRegistry.BrowserFullCdp, "enableFullCdpAccess", SectionDeveloper,
            "启用完整 CDP 开发者接入", FuiSettingKind.Toggle, [],
            "允许直接通过 Chrome DevTools Protocol 操纵页面与网络。", defaultBool: true),
    ];

    private static FuiBrowserSettingDefinition Def(
        string key,
        string jsonField,
        string section,
        string fallbackLabel,
        FuiSettingKind kind,
        IReadOnlyList<FuiSettingOption> options,
        string fallbackDetail,
        bool defaultBool = false,
        string defaultString = "")
    {
        var reg = CapabilityRegistry.TryResolve(key, out var e) ? e : null;
        return new FuiBrowserSettingDefinition(
            key,
            jsonField,
            section,
            reg?.Title ?? fallbackLabel,
            kind,
            options,
            reg?.Description ?? fallbackDetail,
            defaultBool,
            defaultString);
    }

    private static IReadOnlyList<FuiSettingOption> BuildPermissionOptions()
    {
        if (CapabilityRegistry.TryResolve(CapabilityRegistry.BrowserDefaultBrowse, out var e) &&
            e.Ui?.ChoiceItems is { Count: > 0 } items)
        {
            return items.Select(c => new FuiSettingOption(c.Value, c.Label)).ToArray();
        }
        return
        [
            new("approval", "每次询问 (approval)"),
            new("allow", "允许 (allow)"),
            new("block", "阻止 (block)"),
        ];
    }

    internal static FuiBrowserSettingDefinition? Find(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var canonical = CapabilityRegistry.TryCanonicalize(key.Trim()) ?? key.Trim();
        return Definitions.FirstOrDefault(d => string.Equals(d.Key, canonical, StringComparison.OrdinalIgnoreCase));
    }

    internal static string FilePath(string dataRoot) =>
        Path.Combine(Path.GetFullPath(dataRoot), "browser-settings.json");

    internal static JsonObject? ReadDocument(string? dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot)) return null;
        var path = FilePath(dataRoot);
        if (!File.Exists(path)) return new JsonObject();
        try
        {
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string ReadRawValue(JsonObject? doc, FuiBrowserSettingDefinition def)
    {
        if (doc is not null && doc.TryGetPropertyValue(def.JsonField, out var node) && node is JsonValue val)
        {
            if (def.Kind == FuiSettingKind.Toggle && val.TryGetValue<bool>(out var b))
                return b ? "true" : "false";
            if (def.Kind == FuiSettingKind.Choice && val.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                return s.Trim().ToLowerInvariant();
        }
        return def.Kind == FuiSettingKind.Toggle
            ? (def.DefaultBool ? "true" : "false")
            : def.DefaultString;
    }

    internal static string FormatValue(JsonObject? doc, FuiBrowserSettingDefinition def)
    {
        var raw = ReadRawValue(doc, def);
        if (def.Kind == FuiSettingKind.Toggle)
            return raw == "true" ? "开启" : "关闭";
        return def.Options.FirstOrDefault(o => string.Equals(o.Value, raw, StringComparison.OrdinalIgnoreCase)) is { } opt
            ? opt.Label
            : raw;
    }

    internal static string FormatDefault(FuiBrowserSettingDefinition def) =>
        def.Kind == FuiSettingKind.Toggle
            ? (def.DefaultBool ? "开启" : "关闭")
            : (def.Options.FirstOrDefault(o => string.Equals(o.Value, def.DefaultString, StringComparison.OrdinalIgnoreCase))?.Label ?? def.DefaultString);

    internal static string CategoryPreview(JsonObject? doc)
    {
        if (doc is null) return "browser-settings.json 不可读";
        string State(string key) => Find(key) is { } d ? (ReadRawValue(doc, d) == "true" ? "开" : "关") : "?";
        string Mode(string key) => Find(key) is { } d ? ReadRawValue(doc, d) : "?";
        return $"控制 {State(CapabilityRegistry.BrowserEnabled)} · 站点 {State(CapabilityRegistry.BrowserSiteTools)} · 浏览 {Mode(CapabilityRegistry.BrowserDefaultBrowse)} · 下载 {Mode(CapabilityRegistry.BrowserDefaultDownload)} · CDP {State(CapabilityRegistry.BrowserFullCdp)}";
    }

    internal static FuiChoice BuildChoice(JsonObject? doc, FuiBrowserSettingDefinition def)
    {
        var valueText = FormatValue(doc, def);
        var raw = ReadRawValue(doc, def);
        FuiChoiceControl control = def.Kind == FuiSettingKind.Toggle
            ? new(FuiChoiceControlKind.Toggle, BoolValue: raw == "true", SettingKey: def.Key)
            : new(FuiChoiceControlKind.Choice, ValueLabel: valueText, SettingKey: def.Key);
        return new FuiChoice(
            def.Key,
            $"{def.Label}  {valueText}",
            def.Detail,
            SearchText: $"{def.Key} browser 浏览器 {def.Label} {raw} {valueText}")
        {
            Control = control,
        };
    }

    internal static string WriteValue(string dataRoot, FuiBrowserSettingDefinition def, string rawValue)
    {
        var path = FilePath(dataRoot);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) PlatformFs.EnsurePrivateDirectory(dir);

        JsonObject doc;
        try
        {
            doc = File.Exists(path)
                ? (JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject())
                : new JsonObject();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"读取 browser-settings.json 失败：{ex.Message}", ex);
        }

        string formatted;
        if (def.Kind == FuiSettingKind.Toggle)
        {
            var enabled = FuFuCode.Core.Security.SecurityPolicyKeys.ParseBool(rawValue, def.Key);
            doc[def.JsonField] = enabled;
            formatted = enabled ? "开启" : "关闭";
        }
        else
        {
            var mode = rawValue.Trim().ToLowerInvariant();
            if (mode is not ("approval" or "allow" or "block"))
                throw new ArgumentException($"{def.Key} 必须为 approval、allow 或 block。");
            doc[def.JsonField] = mode;
            formatted = def.Options.FirstOrDefault(o => o.Value == mode)?.Label ?? mode;
        }
        doc["version"] ??= 1;
        var bytes = Encoding.UTF8.GetBytes(doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        PlatformFs.WritePrivateBytesAtomic(path, bytes);
        return formatted;
    }

    internal static string CycleValue(JsonObject? doc, FuiBrowserSettingDefinition def, int direction)
    {
        var raw = ReadRawValue(doc, def);
        if (def.Kind == FuiSettingKind.Toggle)
        {
            var current = raw == "true";
            var next = direction == 0 ? !current : direction > 0;
            return next ? "true" : "false";
        }
        var modes = new[] { "approval", "allow", "block" };
        var idx = Array.FindIndex(modes, m => string.Equals(m, raw, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) idx = 0;
        var delta = direction == 0 ? 1 : Math.Sign(direction);
        return modes[(idx + delta + modes.Length) % modes.Length];
    }
}
