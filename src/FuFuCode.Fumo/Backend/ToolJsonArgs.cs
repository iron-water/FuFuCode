using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace FuFuCode.Core.Backend;

/// <summary>
/// FUMO 工具统一的 JSON 参数解析与容错辅助：
/// 现代模型（如 GPT / Astra）常把所有可选 Schema 字段填上空串 <c>""</c>、空数组 <c>[]</c> 或默认 <c>null</c>；
/// 本类统一把无意义的占位值视为“未提供”，避免虚假参数冲突，同时保留非法的类型/范围校验。
/// </summary>
internal static class ToolJsonArgs
{
    internal static bool HasNonEmptyArray(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var elem) &&
        elem.ValueKind == JsonValueKind.Array &&
        elem.GetArrayLength() > 0;

    internal static bool HasMeaningfulString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var elem) &&
        elem.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(elem.GetString());

    internal static bool HasAnyMeaningfulString(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
            if (HasMeaningfulString(obj, name))
                return true;
        return false;
    }

    /// <summary>
    /// 读取可选字符串参数；<c>null</c> 或空白字符串视为未提供（<paramref name="value"/> 为 <c>null</c>）。
    /// </summary>
    internal static bool TryGetOptionalString(JsonElement obj, string name, out string? value, out string? error, bool trim = true)
    {
        value = null;
        error = null;
        if (!obj.TryGetProperty(name, out var elem) || elem.ValueKind == JsonValueKind.Null)
            return true;
        if (elem.ValueKind != JsonValueKind.String)
        {
            error = $"参数 '{name}' 必须是字符串。";
            return false;
        }
        var raw = elem.GetString();
        if (string.IsNullOrWhiteSpace(raw))
            return true;
        value = trim ? raw.Trim() : raw;
        return true;
    }

    /// <summary>按顺序从多个别名键读取首个非空字符串；遇到非字符串时返回明确错误。</summary>
    internal static bool TryGetOptionalString(JsonElement obj, out string? value, out string? error, bool trim, params string[] names)
    {
        value = null;
        error = null;
        foreach (var name in names)
        {
            if (!obj.TryGetProperty(name, out var elem) || elem.ValueKind == JsonValueKind.Null)
                continue;
            if (elem.ValueKind != JsonValueKind.String)
            {
                error = $"参数 '{name}' 必须是字符串。";
                return false;
            }
            var raw = elem.GetString();
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            value = trim ? raw.Trim() : raw;
            return true;
        }
        return true;
    }

    /// <summary>读取字符串或字符串数组；空串/空白项/空数组默认按未提供处理。</summary>
    internal static bool TryGetStringOrArray(JsonElement obj, out IReadOnlyList<string>? values, out string? error,
        bool emptyAsOmitted = true, params string[] names)
    {
        values = null;
        error = null;
        foreach (var name in names)
        {
            if (!obj.TryGetProperty(name, out var elem) || elem.ValueKind == JsonValueKind.Null)
                continue;
            if (elem.ValueKind == JsonValueKind.String)
            {
                var text = elem.GetString()?.Trim();
                if (string.IsNullOrEmpty(text))
                {
                    if (emptyAsOmitted) continue;
                    values = Array.Empty<string>();
                    return true;
                }
                values = [text];
                return true;
            }
            if (elem.ValueKind != JsonValueKind.Array)
            {
                error = $"{name} 必须是字符串或字符串数组。";
                return false;
            }
            var list = new List<string>();
            foreach (var item in elem.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    error = $"{name} 的每一项都必须是字符串。";
                    return false;
                }
                var text = item.GetString()?.Trim();
                if (!string.IsNullOrEmpty(text)) list.Add(text);
            }
            if (emptyAsOmitted && list.Count == 0)
                continue;
            values = list.Distinct(StringComparer.Ordinal).ToArray();
            return true;
        }
        return true;
    }

    /// <summary>读取并规范化 action（去首尾空白并转小写）；省略或空白回退到 <paramref name="defaultAction"/>。</summary>
    internal static bool TryGetNormalizedAction(JsonElement obj, string defaultAction, out string action, out string? error)
    {
        if (!TryGetOptionalString(obj, "action", out var raw, out error, trim: true))
        {
            action = defaultAction;
            return false;
        }
        action = string.IsNullOrEmpty(raw) ? defaultAction : raw.ToLowerInvariant();
        return true;
    }

    /// <summary>读取 JSON 对象参数，兼容对象字面量或字符串化 JSON 对象（如 <c>"{...}"</c>）。</summary>
    internal static bool TryGetJsonObjectJson(JsonElement obj, string name, out string? objectJson, out string? error)
    {
        objectJson = null;
        error = null;
        if (!obj.TryGetProperty(name, out var elem) || elem.ValueKind == JsonValueKind.Null)
            return true;
        if (elem.ValueKind == JsonValueKind.Object)
        {
            objectJson = elem.GetRawText();
            return true;
        }
        if (elem.ValueKind == JsonValueKind.String)
        {
            var raw = elem.GetString();
            if (string.IsNullOrWhiteSpace(raw))
                return true;
            try
            {
                using var parsed = JsonDocument.Parse(raw);
                if (parsed.RootElement.ValueKind != JsonValueKind.Object)
                {
                    error = $"参数 '{name}' 必须是 JSON 对象。";
                    return false;
                }
                objectJson = raw;
                return true;
            }
            catch (JsonException)
            {
                error = $"参数 '{name}' 不是合法的 JSON 对象。";
                return false;
            }
        }
        error = $"参数 '{name}' 必须是 JSON 对象。";
        return false;
    }

    /// <summary>读取可选字符串（允许多个别名键，按顺序取首个非空项）。</summary>
    internal static string? ReadOptionalString(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var elem) &&
                elem.ValueKind == JsonValueKind.String &&
                elem.GetString() is { } text &&
                !string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }
        return null;
    }

    internal static bool TryGetOptionalBool(JsonElement obj, out bool? value, out string? error, params string[] names)
    {
        value = null;
        error = null;
        foreach (var name in names)
        {
            if (!obj.TryGetProperty(name, out var elem) || elem.ValueKind == JsonValueKind.Null)
                continue;
            if (elem.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                error = $"{name} 必须是布尔值。";
                return false;
            }
            value = elem.GetBoolean();
            return true;
        }
        return true;
    }

    internal static bool TryGetOptionalInt(JsonElement obj, out int? value, out string? error, params string[] names)
    {
        value = null;
        error = null;
        foreach (var name in names)
        {
            if (!obj.TryGetProperty(name, out var elem) || elem.ValueKind == JsonValueKind.Null)
                continue;
            if (elem.ValueKind != JsonValueKind.Number || !elem.TryGetInt32(out var parsed))
            {
                error = $"{name} 必须是整数。";
                return false;
            }
            value = parsed;
            return true;
        }
        return true;
    }

    internal static bool TryGetOptionalStringArray(JsonElement obj, out IReadOnlyList<string>? values, out string? error,
        bool emptyAsOmitted = true, params string[] names)
    {
        values = null;
        error = null;
        foreach (var name in names)
        {
            if (!obj.TryGetProperty(name, out var elem) || elem.ValueKind == JsonValueKind.Null)
                continue;
            if (elem.ValueKind != JsonValueKind.Array)
            {
                error = $"{name} 必须是字符串数组。";
                return false;
            }
            var list = new List<string>();
            foreach (var item in elem.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    error = $"{name} 的每一项都必须是字符串。";
                    return false;
                }
                var text = item.GetString()?.Trim();
                if (!string.IsNullOrEmpty(text)) list.Add(text);
            }
            if (emptyAsOmitted && list.Count == 0)
                return true;
            values = list.Distinct(StringComparer.Ordinal).ToArray();
            return true;
        }
        return true;
    }
}
