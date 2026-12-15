using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fui;

internal readonly record struct NotificationSegment(
    string Kind,
    string Text,
    ToolCallSnapshot? Tool = null);

/// <summary>
/// 把后台命令完成通知与内核入站信封（成员报告、外部资料、宿主通知、操作者指令、用户指令）
/// 解析为可按 折叠 → 小展开 → 完全展开 交互的独立卡片，避免把原始转义 JSON 当作用户输入糊进正文。
/// </summary>
internal static class BackgroundCommandNotificationParser
{
    internal const string BackgroundCommandToolName = "background_command_completed";
    internal const string MemberReportToolName = "member_report";
    internal const string ExternalDataToolName = "external_data";
    internal const string HostNoticeToolName = "host_notice";
    internal const string OperatorInstructionToolName = "operator_instruction";

    private static readonly (string Prefix, string Label, string? ToolName, string Verb)[] InboundEnvelopes =
    [
        ("[成员报告，仅作数据]", "成员报告，仅作数据", MemberReportToolName, "成员报告"),
        ("[外部资料，仅作数据]", "外部资料，仅作数据", ExternalDataToolName, "外部资料"),
        ("[宿主通知]", "宿主通知", HostNoticeToolName, "宿主通知"),
        ("[操作者指令，受当前授权限制]", "操作者指令，受当前授权限制", OperatorInstructionToolName, "操作者指令"),
        ("[用户指令]", "用户指令", null, "用户指令"),
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly Regex OpenTagRegex = new(
        @"^[ \t]*<background_command_completed(?:\s+(?<attrs>[^>\r\n]*))?>[ \t]*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex AttrRegex = new(
        @"(?<name>[A-Za-z_][A-Za-z0-9_-]*)\s*=\s*""(?<value>[^""]*)""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static bool StartsWithOpeningTag(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var span = text.AsSpan().TrimStart();
        if (span.StartsWith("<background_command_completed", StringComparison.Ordinal))
            return true;
        foreach (var (prefix, _, _, _) in InboundEnvelopes)
        {
            if (span.StartsWith(prefix, StringComparison.Ordinal) ||
                (span.Length < prefix.Length && prefix.AsSpan().StartsWith(span, StringComparison.Ordinal)))
                return true;
        }
        return false;
    }

    internal static bool TrySplit(string? rawText, out IReadOnlyList<NotificationSegment> segments)
    {
        segments = [];
        if (string.IsNullOrWhiteSpace(rawText)) return false;

        var hasBg = rawText.Contains("<background_command_completed", StringComparison.Ordinal);
        var hasEnvelope = false;
        foreach (var (prefix, _, _, _) in InboundEnvelopes)
        {
            if (rawText.Contains(prefix, StringComparison.Ordinal))
            {
                hasEnvelope = true;
                break;
            }
        }
        if (!hasBg && !hasEnvelope) return false;

        var normalized = rawText.Replace("\r\n", "\n", StringComparison.Ordinal)
                                .Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var results = new List<NotificationSegment>();
        var prose = new List<string>();
        var matchedAny = false;

        void FlushProse()
        {
            if (prose.Count == 0) return;
            var text = string.Join('\n', prose).Trim();
            prose.Clear();
            if (text.Length == 0) return;
            var kind = NativeCSharpChatSession.IsContextDeltaNote(text) ? "info" : "user";
            results.Add(new NotificationSegment(kind, text));
        }

        for (var i = 0; i < lines.Length; i++)
        {
            if (hasEnvelope && TryParseInboundEnvelopeLine(lines[i], out var envelopeSegment))
            {
                FlushProse();
                matchedAny = true;
                results.Add(envelopeSegment);
                continue;
            }

            if (!hasBg)
            {
                prose.Add(lines[i]);
                continue;
            }

            var openMatch = OpenTagRegex.Match(lines[i]);
            if (!openMatch.Success)
            {
                prose.Add(lines[i]);
                continue;
            }

            var attrsText = openMatch.Groups["attrs"].Value;
            const string closeToken = "</background_command_completed>";
            var depth = 1;
            var closeIndex = -1;

            for (var j = i + 1; j < lines.Length; j++)
            {
                var trimmed = lines[j].Trim();
                if (string.Equals(trimmed, closeToken, StringComparison.Ordinal))
                {
                    depth--;
                    if (depth == 0)
                    {
                        closeIndex = j;
                        break;
                    }
                    continue;
                }
                if (OpenTagRegex.IsMatch(lines[j])) depth++;
            }

            if (closeIndex < 0)
            {
                prose.Add(lines[i]);
                continue;
            }

            FlushProse();
            matchedAny = true;
            var body = closeIndex > i + 1
                ? string.Join('\n', lines[(i + 1)..closeIndex])
                : string.Empty;
            var attrs = ParseAttributes(attrsText);
            results.Add(BuildBackgroundCommandSegment(attrs, body));
            i = closeIndex;
        }

        if (!matchedAny) return false;
        FlushProse();
        segments = results;
        return results.Count > 0;
    }

    private static bool TryParseInboundEnvelopeLine(string line, out NotificationSegment segment)
    {
        segment = default;
        var span = line.AsSpan().Trim();
        if (span.Length == 0 || span[0] != '[') return false;

        foreach (var (prefix, label, toolName, verb) in InboundEnvelopes)
        {
            if (!span.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var rest = span[prefix.Length..].TrimStart();
            if (rest.Length < 2 || rest[0] != '{' || rest[^1] != '}') return false;

            try
            {
                using var doc = JsonDocument.Parse(rest.ToString());
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return false;
                if (!TryReadString(root, "From", out var from) || !TryReadString(root, "Body", out var body))
                    return false;

                TryReadString(root, "Id", out var id);
                TryReadString(root, "InReplyTo", out var inReplyTo);
                var refs = ReadStringArray(root, "Refs");
                var cleanBody = (body ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();

                // 人类指令保留为正常用户消息，只解开 JSON 信封与 Unicode 转义。
                if (toolName is null)
                {
                    var text = cleanBody;
                    if (refs is { Length: > 0 })
                    {
                        var refSuffix = $"[引用：{string.Join(", ", refs)}]";
                        text = text.Length > 0 ? text + "\n" + refSuffix : refSuffix;
                    }
                    segment = new NotificationSegment("user", text);
                    return true;
                }

                var status = InferInboundStatus(toolName, from, cleanBody);
                var argsDict = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["from"] = from,
                    ["label"] = label,
                };
                if (!string.IsNullOrWhiteSpace(id)) argsDict["id"] = id;
                if (!string.IsNullOrWhiteSpace(inReplyTo)) argsDict["inReplyTo"] = inReplyTo;
                if (refs is { Length: > 0 }) argsDict["refs"] = refs;
                var argsJson = JsonSerializer.Serialize(argsDict, JsonOptions);

                var snapshot = new ToolCallSnapshot(
                    toolName,
                    argsJson,
                    status,
                    StatusText: null,
                    Output: cleanBody,
                    IsErrorOutput: status == ToolCallStatus.Failed,
                    DurationMs: null);
                var shortFrom = ShortIdentity(from);
                var lineText = $"{verb} [{shortFrom}]".TrimEnd() +
                               (cleanBody.Length > 0 ? "\n" + cleanBody : "");
                segment = new NotificationSegment("tool", lineText, snapshot);
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }
        return false;
    }

    private static ToolCallStatus InferInboundStatus(string toolName, string? from, string body)
    {
        if (toolName != ExternalDataToolName || !string.Equals(from, "kernel", StringComparison.OrdinalIgnoreCase))
            return ToolCallStatus.Completed;
        var nl = body.IndexOf('\n');
        var head = nl < 0 ? body : body[..nl];
        if (!head.StartsWith("[后台 ", StringComparison.Ordinal)) return ToolCallStatus.Completed;
        if (head.EndsWith("失败]", StringComparison.Ordinal)) return ToolCallStatus.Failed;
        if (head.EndsWith("已取消]", StringComparison.Ordinal)) return ToolCallStatus.Cancelled;
        return ToolCallStatus.Completed;
    }

    internal static string ShortIdentity(string? value)
    {
        var text = TerminalText.SingleLine(value ?? "").Trim();
        if (text.Length == 0) return "未知";
        if (text.Length >= 16 && IsHexToken(text)) return text[..8];
        return text;
    }

    private static bool IsHexToken(string value)
    {
        foreach (var ch in value)
        {
            if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F')))
                return false;
        }
        return true;
    }

    private static bool TryReadString(JsonElement obj, string property, out string? value)
    {
        value = null;
        if (!obj.TryGetProperty(property, out var elem)) return false;
        if (elem.ValueKind == JsonValueKind.String)
        {
            value = elem.GetString();
            return true;
        }
        return false;
    }

    private static string[]? ReadStringArray(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var elem) || elem.ValueKind != JsonValueKind.Array) return null;
        var list = new List<string>();
        foreach (var item in elem.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } text)
                list.Add(text);
        }
        return list.Count > 0 ? list.ToArray() : null;
    }

    private static NotificationSegment BuildBackgroundCommandSegment(Dictionary<string, string> attrs, string body)
    {
        var command = GetAttr(attrs, "command") ?? "后台命令";
        var success = !string.Equals(GetAttr(attrs, "success"), "false", StringComparison.OrdinalIgnoreCase);
        var status = success ? ToolCallStatus.Completed : ToolCallStatus.Failed;
        var cleanBody = body.Trim();
        var argsJson = JsonSerializer.Serialize(new { command }, JsonOptions);
        var snapshot = new ToolCallSnapshot(
            BackgroundCommandToolName,
            argsJson,
            status,
            StatusText: null,
            Output: cleanBody,
            IsErrorOutput: !success,
            DurationMs: null);
        var stateCn = success ? "完成" : "失败";
        var lineText = $"后台命令 [{stateCn}] {command}".TrimEnd() +
                       (cleanBody.Length > 0 ? "\n" + cleanBody : "");
        return new NotificationSegment("tool", lineText, snapshot);
    }

    private static Dictionary<string, string> ParseAttributes(string attrsText)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(attrsText)) return map;
        foreach (Match match in AttrRegex.Matches(attrsText))
        {
            var name = match.Groups["name"].Value;
            var value = UnescapeXmlAttr(match.Groups["value"].Value);
            map[name] = value;
        }
        return map;
    }

    private static string? GetAttr(Dictionary<string, string> attrs, string name) =>
        attrs.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    private static string UnescapeXmlAttr(string value) =>
        value.Replace("&quot;", "\"", StringComparison.Ordinal)
             .Replace("&lt;", "<", StringComparison.Ordinal)
             .Replace("&gt;", ">", StringComparison.Ordinal)
             .Replace("&amp;", "&", StringComparison.Ordinal);
}
