using System.Text.Json;

namespace FuFuCode.Core;

public abstract record PiContentBlock(string Type, JsonElement Raw);
public sealed record PiTextBlock(string Text, JsonElement Source) : PiContentBlock("text", Source);
public sealed record PiThinkingBlock(string Thinking, JsonElement Source) : PiContentBlock("thinking", Source);
public sealed record PiToolCallBlock(string Id, string Name, JsonElement? Arguments, JsonElement Source) : PiContentBlock("toolCall", Source)
{
    public string? ArgumentsJson { get; init; }

    /// <summary>原始 JSON 参数文本（原生历史直接复用原字符串，避免 JsonElement.GetRawText 重复分配）。</summary>
    public string RawArgumentsJson => ArgumentsJson ??
        (Arguments is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } args ? args.GetRawText() : "");
}
public sealed record PiOtherBlock(string BlockType, JsonElement Source) : PiContentBlock(BlockType, Source);

public sealed record PiUsage(long? Input, long? Output, long? CacheRead, long? CacheWrite,
    long? TotalTokens, JsonElement Raw)
{
    public decimal? TotalCost { get; init; }
}

public sealed record PiMessage(string Role, IReadOnlyList<PiContentBlock> Content, string? StopReason,
    string? ErrorMessage, PiUsage? Usage, JsonElement Raw)
{
    public string? Model { get; init; }
    public string? ToolCallId { get; init; }
    public bool? IsError { get; init; }
}

/// <summary>解析历史条目中的完整消息、内容块和用量。</summary>
public static class PiProtocol
{
    public static PiMessage ParseMessage(JsonElement message)
    {
        var role = RequiredString(message, "role");
        var content = new List<PiContentBlock>();
        if (message.TryGetProperty("content", out var value))
        {
            if (value.ValueKind == JsonValueKind.String)
                content.Add(new PiTextBlock(value.GetString()!, default));
            else if (value.ValueKind == JsonValueKind.Array)
                foreach (var block in value.EnumerateArray()) content.Add(ParseBlock(block));
            else throw new RpcException("Message content is neither a string nor an array.");
        }
        return new PiMessage(role, content, OptionalString(message, "stopReason"),
            OptionalString(message, "errorMessage"),
            OptionalObject(message, "usage") is { } usage ? ParseUsage(usage) : null, default)
        {
            Model = OptionalString(message, "model"),
            ToolCallId = OptionalString(message, "toolCallId"),
            IsError = OptionalBool(message, "isError"),
        };
    }

    public static PiContentBlock ParseBlock(JsonElement block)
    {
        if (block.ValueKind != JsonValueKind.Object) throw new RpcException("Message content block is not an object.");
        var type = RequiredString(block, "type");
        return type switch
        {
            "text" => new PiTextBlock(RequiredString(block, "text"), default),
            "thinking" => new PiThinkingBlock(OptionalString(block, "thinking") ?? "", default),
            "toolCall" => new PiToolCallBlock(RequiredString(block, "id"), RequiredString(block, "name"), OptionalAny(block, "arguments"), default),
            _ => new PiOtherBlock(type, block.Clone())
        };
    }

    public static PiUsage ParseUsage(JsonElement usage)
    {
        decimal? totalCost = null;
        if (usage.ValueKind == JsonValueKind.Object &&
            usage.TryGetProperty("cost", out var cost) && cost.ValueKind == JsonValueKind.Object &&
            cost.TryGetProperty("total", out var total) && total.ValueKind == JsonValueKind.Number &&
            total.TryGetDecimal(out var amount))
            totalCost = amount;
        return new PiUsage(
            OptionalLong(usage, "input"), OptionalLong(usage, "output"),
            OptionalLong(usage, "cacheRead"), OptionalLong(usage, "cacheWrite"),
            OptionalLong(usage, "totalTokens"), default)
        {
            TotalCost = totalCost,
        };
    }

    private static string RequiredString(JsonElement obj, string name) =>
        OptionalString(obj, name) ?? throw new RpcException($"History record lacks string {name}.");
    private static string? OptionalString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
    private static JsonElement? OptionalObject(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object
            ? value : null;
    private static JsonElement? OptionalAny(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value.Clone() : null;
    private static bool? OptionalBool(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean() : null;
    private static long? OptionalLong(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var result)
            ? result : null;
}
