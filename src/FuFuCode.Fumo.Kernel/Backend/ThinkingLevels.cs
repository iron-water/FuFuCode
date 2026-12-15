using System;
using System.Collections.Generic;
using System.Linq;

namespace FuFuCode.Core.Backend;

/// <summary>
/// 推理 / 思考强度词汇表与动态排序工具（与 Magpie / Codex / OpenAI / Anthropic / Gemini 词表对齐）：
/// 只作为规范化、中文标签与缺省排序基线；具体模型可选档位以端点目录（/v1/models）声明为准，
/// 未在 <see cref="KnownOrder"/> 列出的插件自定义档位同样透传保留。
/// </summary>
public static class ThinkingLevels
{
    /// <summary>端点未声明模型档位时的 6 档默认基线。</summary>
    public static readonly IReadOnlyList<string> Baseline =
        ["off", "low", "medium", "high", "xhigh", "max"];

    /// <summary>规范弱→强排序（对齐 Magpie EffortRank + Persistent）。</summary>
    public static readonly IReadOnlyList<string> KnownOrder =
        ["off", "minimal", "low", "medium", "high", "xhigh", "max", "ultra", "persistent"];

    public static string Normalize(string? value)
    {
        var raw = (value ?? string.Empty).Trim().ToLowerInvariant();
        return raw switch
        {
            "" or "off" or "none" or "关" or "关闭" => "off",
            "minimal" or "最低" or "极简" => "minimal",
            "low" or "低" => "low",
            "medium" or "med" or "中" => "medium",
            "high" or "高" => "high",
            "xhigh" or "very_high" or "very-high" or "很高" => "xhigh",
            "max" or "highest" or "最高" => "max",
            "ultra" => "ultra",
            "persistent" or "持续" or "持久" or "持久模式" => "persistent",
            _ => raw
        };
    }

    /// <summary>校验安全档位标识符（只允许小写 ASCII 字母、数字、连字符或下划线，长度 1..32）。</summary>
    public static bool IsValidToken(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 32) return false;
        foreach (var c in value)
        {
            if (!(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_'))
                return false;
        }
        return true;
    }

    public static string ChineseLabel(string? value) => Normalize(value) switch
    {
        "off" => "关",
        "minimal" => "最低",
        "low" => "低",
        "medium" => "中",
        "high" => "高",
        "xhigh" => "很高",
        "max" => "最高",
        "ultra" => "Ultra",
        "persistent" => "持续",
        var other => other
    };

    public static string Format(string? value)
    {
        var normalized = Normalize(value);
        var zh = ChineseLabel(normalized);
        return string.Equals(zh, normalized, StringComparison.OrdinalIgnoreCase)
            ? normalized
            : $"{normalized} ({zh})";
    }

    /// <summary>
    /// 将端点/模型声明的推理档位按规范顺序排列并在头部保留 off；
    /// 端点未声明时返回 6 档默认基线；未知的插件自定义档位原样追加保留。
    /// </summary>
    public static IReadOnlyList<string> OrderWithOff(IEnumerable<string>? providerLevels)
    {
        if (providerLevels is null) return Baseline;
        var normalizedInputs = new List<string>();
        foreach (var item in providerLevels)
        {
            if (string.IsNullOrWhiteSpace(item)) continue;
            var normalized = Normalize(item);
            if (normalized.Length > 0 && !normalizedInputs.Contains(normalized, StringComparer.Ordinal))
                normalizedInputs.Add(normalized);
        }
        if (normalizedInputs.Count == 0) return Baseline;

        var seen = new List<string>(normalizedInputs.Count + 1) { "off" };
        foreach (var canonical in KnownOrder)
        {
            if (canonical == "off") continue;
            if (normalizedInputs.Contains(canonical, StringComparer.Ordinal))
                seen.Add(canonical);
        }
        foreach (var raw in normalizedInputs)
        {
            if (!seen.Contains(raw, StringComparer.Ordinal))
                seen.Add(raw);
        }
        return seen;
    }

    public static string ResolveDefault(IEnumerable<string>? supportedLevels, string? explicitDefault = null)
    {
        var normalizedSupported = new List<string>();
        if (supportedLevels is not null)
        {
            foreach (var raw in supportedLevels)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var normalized = Normalize(raw);
                if (IsValidToken(normalized) && !normalizedSupported.Contains(normalized, StringComparer.Ordinal))
                    normalizedSupported.Add(normalized);
            }
        }

        if (!string.IsNullOrWhiteSpace(explicitDefault))
        {
            var normalized = Normalize(explicitDefault);
            if (IsValidToken(normalized) &&
                (normalizedSupported.Count == 0 ||
                 normalized == "off" ||
                 normalizedSupported.Contains(normalized, StringComparer.Ordinal)))
            {
                return normalized;
            }
        }

        if (normalizedSupported.Count == 0)
            return "off";

        if (normalizedSupported.Contains("medium", StringComparer.Ordinal))
            return "medium";

        foreach (var level in normalizedSupported)
        {
            if (level != "off") return level;
        }
        return "off";
    }
}
