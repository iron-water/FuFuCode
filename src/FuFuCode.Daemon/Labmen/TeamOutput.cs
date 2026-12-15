using System.Globalization;
using System.Text.Json;
using FuFuCode.Core.Backend;

namespace FuFuCode.Daemon;

/// <summary>成员模板的 JSON Schema 子集。召集前拒绝无效或不支持的约束，交卷时只返回诊断，不改写原始答复。</summary>
internal static class TeamOutput
{
    private static readonly JsonDocumentOptions Json = new() { AllowDuplicateProperties = false };

    internal static string Prompt(string prompt, string? schema) => string.IsNullOrWhiteSpace(schema)
        ? prompt : $"{prompt}\n\n最终答复必须是符合以下 JSON Schema 的纯 JSON（不要代码块、不要额外说明）：\n{schema}";

    internal static void ValidateSchema(string? schema)
    {
        if (!string.IsNullOrWhiteSpace(schema)) _ = ParseSchema(schema);
    }

    // 两档均报告不匹配；完成逻辑决定 strict 失败或 permissive 保留原文并附警告。
    internal static string? Validate(string? result, string? schema, MemberSchemaMode mode)
    {
        if (string.IsNullOrWhiteSpace(schema)) return null;
        if (string.IsNullOrWhiteSpace(result)) return "结构化输出为空，缺少 JSON。";
        try
        {
            var definition = ParseSchema(schema);
            var text = mode == MemberSchemaMode.Permissive ? result.Trim() : result;
            // 兼容旧模板的单个 JSON 围栏，不从任意说明文字里截取花括号。
            if (mode == MemberSchemaMode.Permissive && text.StartsWith("```", StringComparison.Ordinal) &&
                text.EndsWith("```", StringComparison.Ordinal))
            {
                var first = text.IndexOf('\n');
                if (first > 0 && text[..first].TrimEnd() is "```" or "```json" or "```JSON")
                    text = text[(first + 1)..^3];
            }
            return Mismatch(JsonElement.Parse(text, Json), definition, "$");
        }
        catch (ArgumentException ex) { return ex.Message; }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return $"结构化输出不是合法 JSON：{ex.Message}";
        }
    }

    private static JsonElement ParseSchema(string schema)
    {
        try
        {
            var root = JsonElement.Parse(schema, Json);
            CheckDefinition(root, "outputSchema");
            return root;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new ArgumentException($"outputSchema 不是合法 JSON：{ex.Message}", nameof(schema), ex);
        }
    }

    private static void CheckDefinition(JsonElement schema, string path)
    {
        if (schema.ValueKind != JsonValueKind.Object) throw new ArgumentException($"{path} 必须是 JSON 对象。");
        foreach (var keyword in schema.EnumerateObject())
        {
            var value = keyword.Value;
            var field = $"{path}.{keyword.Name}";
            switch (keyword.Name)
            {
                case "type":
                    if (value.ValueKind != JsonValueKind.String || value.GetString() is not
                        ("object" or "array" or "string" or "boolean" or "number" or "integer" or "null"))
                        throw new ArgumentException($"{field} 必须是有效的单一 JSON Schema 类型。");
                    break;
                case "required":
                    var names = new HashSet<string>(StringComparer.Ordinal);
                    if (value.ValueKind != JsonValueKind.Array || value.EnumerateArray().Any(item =>
                            item.ValueKind != JsonValueKind.String || !names.Add(item.GetString()!)))
                        throw new ArgumentException($"{field} 必须是无重复的字符串数组。");
                    break;
                case "properties":
                    if (value.ValueKind != JsonValueKind.Object) throw new ArgumentException($"{field} 必须是对象。");
                    foreach (var property in value.EnumerateObject()) CheckDefinition(property.Value, $"{field}.{property.Name}");
                    break;
                case "additionalProperties" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    break;
                case "additionalProperties" or "items":
                    CheckDefinition(value, field);
                    break;
                case "enum":
                    if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0)
                        throw new ArgumentException($"{field} 必须是非空数组。");
                    break;
                case "$schema" or "$id" or "$comment" or "title" or "description":
                    if (value.ValueKind != JsonValueKind.String) throw new ArgumentException($"{field} 必须是字符串。");
                    break;
                case "examples":
                    if (value.ValueKind != JsonValueKind.Array) throw new ArgumentException($"{field} 必须是数组。");
                    break;
                case "const" or "default":
                    break;
                default:
                    throw new ArgumentException($"不支持的 JSON Schema 关键字：{field}。");
            }
        }
    }

    private static string? Mismatch(JsonElement value, JsonElement schema, string path)
    {
        var hasProperties = schema.TryGetProperty("properties", out var properties);
        var hasRequired = schema.TryGetProperty("required", out var required);
        var hasExtra = schema.TryGetProperty("additionalProperties", out var extra);
        var hasItems = schema.TryGetProperty("items", out var items);
        // 旧模板常只写 required，不允许用非对象绕过必填字段。
        var type = schema.TryGetProperty("type", out var declared) ? declared.GetString() :
            hasProperties || hasRequired || hasExtra ? "object" : hasItems ? "array" : null;
        var matches = type switch
        {
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "string" => value.ValueKind == JsonValueKind.String,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => value.ValueKind == JsonValueKind.Number && IsInteger(value),
            "null" => value.ValueKind == JsonValueKind.Null,
            _ => true,
        };
        if (!matches) return $"结构化输出 {path} 应为 {type}。";
        if (schema.TryGetProperty("enum", out var choices) && !choices.EnumerateArray().Any(v => JsonElement.DeepEquals(v, value)))
            return $"结构化输出 {path} 不在 enum 允许值中。";
        if (schema.TryGetProperty("const", out var fixedValue) && !JsonElement.DeepEquals(fixedValue, value))
            return $"结构化输出 {path} 与 const 不匹配。";
        if (value.ValueKind == JsonValueKind.Object)
        {
            if (hasRequired)
                foreach (var item in required.EnumerateArray())
                    if (!value.TryGetProperty(item.GetString()!, out _)) return $"结构化输出 {path} 缺少必需字段 '{item.GetString()}'。";
            foreach (var property in value.EnumerateObject())
            {
                if (!hasProperties || !properties.TryGetProperty(property.Name, out var child)) child = extra;
                if (child.ValueKind == JsonValueKind.False) return $"结构化输出 {path} 不允许额外字段 '{property.Name}'。";
                if (child.ValueKind == JsonValueKind.Object && Mismatch(property.Value, child, $"{path}.{property.Name}") is { } error)
                    return error;
            }
        }
        if (hasItems && value.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in value.EnumerateArray())
                if (Mismatch(item, items, $"{path}[{index++}]") is { } error) return error;
        }
        return null;
    }

    // JSON 整数以数值判断；不能把 1e-40 先转为 decimal 舍入成 0，也不能截断大整数。
    private static bool IsInteger(JsonElement number)
    {
        if (number.TryGetInt64(out _)) return true;
        var raw = number.GetRawText();
        var e = raw.AsSpan().IndexOfAny('e', 'E');
        var mantissa = e < 0 ? raw : raw[..e];
        var dot = mantissa.IndexOf('.');
        var scale = dot < 0 ? 0 : mantissa.Length - dot - 1;
        var digits = mantissa.TrimStart('-').Replace(".", "");
        var trailingZeros = digits.Length - digits.TrimEnd('0').Length;
        var exponent = e < 0 ? 0 : double.Parse(raw.AsSpan(e + 1), CultureInfo.InvariantCulture);
        return trailingZeros == digits.Length || exponent >= scale - trailingZeros;
    }
}
