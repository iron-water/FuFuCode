using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using FuFuCode.Core.Services;
using Jint;
using Lua;

namespace FuFuCode.Core.Backend;

public sealed record ScriptTool(string Name, string Description, JsonElement Parameters, string Language, string Source,
    string[]? Requires = null, string[]? Optional = null, string? Topic = null);
public sealed record ScriptNotice(string Publisher, string Topic, string Json);
// 默认只限制脚本自身消耗的资源；仅调用方显式传入正数时才按墙钟计时。
public sealed record ScriptLimits(int Statements = 100_000, int Depth = 48, long AllocatedBytes = 8_388_608, int Milliseconds = Timeout.Infinite);

/// <summary>只向两种解释器公开 JSON 字符串。脚本看不到宿主对象、CLR、文件、网络或事件循环。</summary>
public interface IScriptServices { string? Read(string name); void Emit(string topic, string json); }
public sealed class ScriptRuntime(ScriptLimits? limits = null)
{
    private readonly ScriptLimits _limits = limits ?? new();
    private readonly DynamicCSharp _csharp = new();
    public async Task<string> RunAsync(ScriptTool tool, string json, IScriptServices services, CancellationToken ct, long generation = 1)
    {
        var normalizedJson = string.IsNullOrWhiteSpace(json) ? "{}" : json;
        if (tool.Source.Length > 128_000 || normalizedJson.Length > 262_144) throw new InvalidDataException("脚本或输入过大。");
        ct.ThrowIfCancellationRequested();
        string result;
        try
        {
            result = await Task.Run(async () => tool.Language switch
            {
                "js" => JavaScript(tool, normalizedJson, services, ct),
                "lua" => await LuaScript(tool, normalizedJson, services, ct).ConfigureAwait(false),
                "json" => Declarative(tool, normalizedJson),
                "csharp" => _csharp.Run(tool, generation, normalizedJson, services, _limits, ct),
                _ => throw new NotSupportedException("不支持的脚本语言：" + tool.Language)
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is not OperationCanceledException)
        {
            // 解释器可能将取消包装成自己的执行异常，不能把卸载或用户停止记作脚本故障。
            throw new OperationCanceledException("脚本执行已取消。", ex, ct);
        }
        ct.ThrowIfCancellationRequested();
        if (result.Length > 262_144) throw new InvalidDataException("脚本返回值过大。");
        using var parsed = JsonDocument.Parse(result);
        return parsed.RootElement.GetRawText();
    }
    private string JavaScript(ScriptTool tool, string json, IScriptServices services, CancellationToken ct)
    {
        using var js = new Engine(o =>
        {
            o.LimitMemory(_limits.AllocatedBytes).LimitRecursion(_limits.Depth).MaxStatements(_limits.Statements).CancellationToken(ct);
            if (_limits.Milliseconds > 0) o.TimeoutInterval(TimeSpan.FromMilliseconds(_limits.Milliseconds));
        });
        js.SetValue("input", json);
        js.SetValue("args", new Jint.Native.Json.JsonParser(js).Parse(json));
        js.SetValue("service", new Func<string, string?>(services.Read));
        js.SetValue("emit", new Action<string, string>(services.Emit));
        var result = js.Evaluate("(function(){'use strict';\n" + tool.Source + "\n})()");
        if (result.IsUndefined() || result.IsNull())
            return "null";
        if (result.IsString())
        {
            var raw = result.AsString();
            return IsValidJson(raw) ? raw : JsonSerializer.Serialize(raw);
        }
        var serialized = new Jint.Native.Json.JsonSerializer(js).Serialize(result);
        if (serialized.IsString())
            return serialized.AsString();
        throw new InvalidDataException("脚本返回值无法序列化为 JSON。");
    }
    private async Task<string> LuaScript(ScriptTool tool, string json, IScriptServices services, CancellationToken ct)
    {
        var state = LuaState.Create(); // 不打开标准库，尤其不提供 debug.sethook、io、os、package、load 或协程。
        state.Environment["input"] = json;
        using (var argDoc = JsonDocument.Parse(json))
            state.Environment["args"] = ToLuaValue(argDoc.RootElement);
        state.Environment["service"] = new LuaFunction((context, _) => new(context.Return(services.Read(context.GetArgument<string>(0)) ?? "null")));
        state.Environment["emit"] = new LuaFunction((context, _) => { services.Emit(context.GetArgument<string>(0), context.GetArgument<string>(1)); return new(context.Return()); });
        int instructions = 0; long start = GC.GetAllocatedBytesForCurrentThread();
        var clock = _limits.Milliseconds > 0 ? Stopwatch.StartNew() : null;
        state.SetHook(new LuaFunction((context, _) =>
        {
            ct.ThrowIfCancellationRequested();
            if (++instructions > _limits.Statements || clock?.ElapsedMilliseconds >= _limits.Milliseconds) throw new TimeoutException("Lua 执行预算耗尽。");
            if (state.CallStackFrameCount > _limits.Depth) throw new InvalidOperationException("Lua 递归深度超限。");
            if (GC.GetAllocatedBytesForCurrentThread() - start > _limits.AllocatedBytes) throw new InvalidOperationException("Lua 内存预算耗尽。");
            return new(context.Return());
        }), "", 1);
        var result = await state.DoStringAsync(tool.Source, tool.Name, ct).ConfigureAwait(false);
        if (result.Length == 0)
            return "null";
        if (result.Length > 1)
            throw new InvalidDataException("Lua 脚本只能返回单个值。");
        var value = result[0];
        if (value.Type == LuaValueType.String)
        {
            var raw = value.Read<string>();
            return IsValidJson(raw) ? raw : JsonSerializer.Serialize(raw);
        }
        return SerializeLuaValue(value);
    }

    private static bool IsValidJson(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        try
        {
            using var _ = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static LuaValue ToLuaValue(JsonElement element, int depth = 0)
    {
        if (depth > 48) throw new InvalidDataException("输入 JSON 嵌套过深。");
        switch (element.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return LuaValue.Nil;
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.String:
                return element.GetString() ?? string.Empty;
            case JsonValueKind.Number:
                return element.GetDouble();
            case JsonValueKind.Array:
            {
                var table = new LuaTable();
                var index = 1;
                foreach (var item in element.EnumerateArray())
                    table[index++] = ToLuaValue(item, depth + 1);
                return table;
            }
            case JsonValueKind.Object:
            {
                var table = new LuaTable();
                foreach (var prop in element.EnumerateObject())
                    table[prop.Name] = ToLuaValue(prop.Value, depth + 1);
                return table;
            }
            default:
                return LuaValue.Nil;
        }
    }

    private static string SerializeLuaValue(LuaValue root)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            var visited = new HashSet<LuaTable>(ReferenceEqualityComparer.Instance);
            WriteLuaValue(writer, root, 0, visited);
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteLuaValue(Utf8JsonWriter writer, LuaValue value, int depth, HashSet<LuaTable> visited)
    {
        if (depth > 48) throw new InvalidDataException("Lua 返回值嵌套过深。");
        switch (value.Type)
        {
            case LuaValueType.Nil:
                writer.WriteNullValue();
                break;
            case LuaValueType.Boolean:
                writer.WriteBooleanValue(value.Read<bool>());
                break;
            case LuaValueType.String:
                writer.WriteStringValue(value.Read<string>());
                break;
            case LuaValueType.Number:
            {
                var num = value.Read<double>();
                if (!double.IsFinite(num))
                    throw new InvalidDataException("Lua 脚本不能返回 NaN 或 Infinity。");
                if (num >= long.MinValue && num <= long.MaxValue && Math.Truncate(num) == num)
                    writer.WriteNumberValue((long)num);
                else
                    writer.WriteNumberValue(num);
                break;
            }
            case LuaValueType.Table:
            {
                var table = value.Read<LuaTable>();
                if (!visited.Add(table))
                    throw new InvalidDataException("Lua 返回表存在循环引用，无法序列化为 JSON。");
                try
                {
                    if (table.HashMapCount == 0 && table.ArrayLength > 0)
                    {
                        writer.WriteStartArray();
                        for (var i = 1; i <= table.ArrayLength; i++)
                            WriteLuaValue(writer, table[i], depth + 1, visited);
                        writer.WriteEndArray();
                    }
                    else
                    {
                        writer.WriteStartObject();
                        foreach (var kv in table)
                        {
                            var keyName = kv.Key.Type switch
                            {
                                LuaValueType.String => kv.Key.Read<string>(),
                                LuaValueType.Number => kv.Key.Read<double>().ToString(CultureInfo.InvariantCulture),
                                LuaValueType.Boolean => kv.Key.Read<bool>() ? "true" : "false",
                                _ => throw new InvalidDataException("Lua 返回表包含无法转为 JSON 键的类型。")
                            };
                            writer.WritePropertyName(keyName);
                            WriteLuaValue(writer, kv.Value, depth + 1, visited);
                        }
                        writer.WriteEndObject();
                    }
                }
                finally
                {
                    visited.Remove(table);
                }
                break;
            }
            default:
                throw new InvalidDataException("Lua 返回值无法序列化为 JSON。");
        }
    }
    private static string Declarative(ScriptTool tool, string json)
    {
        // 声明式投影只从输入取值或返回常量；外部效应需走已授权的实际能力，而非脚本自行启动进程。
        using var spec = JsonDocument.Parse(tool.Source); using var args = JsonDocument.Parse(json);
        return spec.RootElement.TryGetProperty("property", out var key) ? args.RootElement.GetProperty(key.GetString()!).GetRawText() : spec.RootElement.GetProperty("constant").GetRawText();
    }
}
