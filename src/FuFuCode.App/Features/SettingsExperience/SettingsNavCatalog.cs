using System;
using System.Collections.Generic;
using System.Linq;
using FuFuCode.Core.Backend;

namespace FuFuCode.App.Features.SettingsExperience;

/// <summary>设置左侧栏的一级分类层级（D2 三级架构）。</summary>
public enum SettingsNavTier
{
    /// <summary>基础类：外观、关于、网络、键盘、模型、储存。</summary>
    Basic,

    /// <summary>大功能：扩展、浏览器、终端、文件管理。</summary>
    Features,

    /// <summary>其他：默认收纳二级小功能配置（通知、配置、性能、工作台模块等）。</summary>
    Other,
}

/// <summary>一条左侧栏条目的定义。Icon 为 Fluent 图标键（不含 <c>Icon.</c> 前缀）。</summary>
public sealed record SettingsNavDefinition(
    string Id,
    string Title,
    SettingsNavTier Tier,
    string SearchTerms,
    string Icon = "Settings",
    string IconColor = "");

/// <summary>二级/三级设置页路由元数据（唯一真源）。</summary>
public sealed record SettingsSubPageDefinition(
    string Id,
    string Title,
    string SearchTerms = "");

/// <summary>
/// 设置左侧栏与子页的权威目录（唯一真源）。三级分类、条目顺序、搜索词与子页标题全部从这里读取；
/// 升降级偏好只在其上做叠加，不改动目录本身。
/// </summary>
public static class SettingsNavCatalog
{
    /// <summary>一级分类的展示顺序与标题。</summary>
    public static readonly IReadOnlyList<SettingsNavTier> TierOrder =
    [
        SettingsNavTier.Basic,
        SettingsNavTier.Features,
        SettingsNavTier.Other,
    ];

    /// <summary>一级目录条目，从 <see cref="CapabilityRegistry"/> 单表投影，按展示顺序排列。</summary>
    public static readonly IReadOnlyList<SettingsNavDefinition> All =
        CapabilityRegistry.GetNavPages()
            .Where(p => !string.Equals(p.Ref ?? p.Key["ui.page.".Length..], FuFuCode.Core.SettingsSections.Terminal, StringComparison.Ordinal))
            .Select(p => new SettingsNavDefinition(
                Id: p.Ref ?? p.Key["ui.page.".Length..],
                Title: p.Title,
                Tier: ParseTier(p.Ui?.Tier),
                SearchTerms: p.Ui?.SearchTerms ?? "",
                Icon: p.Ui?.Icon ?? "Settings",
                IconColor: ResolvePaletteColor(p.Ui?.PaletteKey)))
            .ToArray();

    /// <summary>二级/三级子页清单，从 <see cref="CapabilityRegistry"/> 单表投影（供面包屑与子页搜索复用）。</summary>
    public static readonly IReadOnlyList<SettingsSubPageDefinition> SubPages =
        CapabilityRegistry.GetNavSubPages()
            .Select(p => new SettingsSubPageDefinition(
                Id: p.Ref ?? p.Key["ui.subpage.".Length..],
                Title: p.Title,
                SearchTerms: p.Ui?.SearchTerms ?? ""))
            .ToArray();

    private static SettingsNavTier ParseTier(string? tier) => tier?.ToLowerInvariant() switch
    {
        "basic" => SettingsNavTier.Basic,
        "features" => SettingsNavTier.Features,
        _ => SettingsNavTier.Other,
    };

    private static string ResolvePaletteColor(string? key) => key switch
    {
        "Accent" => SettingsNavPalette.Accent,
        "Neutral" => SettingsNavPalette.Neutral,
        "Green" => SettingsNavPalette.Green,
        "Orange" => SettingsNavPalette.Orange,
        "Purple" => SettingsNavPalette.Purple,
        "Blue" => SettingsNavPalette.Blue,
        "Yellow" => SettingsNavPalette.Yellow,
        "Violet" => SettingsNavPalette.Violet,
        _ => SettingsNavPalette.Neutral,
    };

    /// <summary>默认选中的分类（第一个基础类条目）。</summary>
    public static string DefaultCategoryId => All[0].Id;

    /// <summary>分类标题（一级分类）。</summary>
    public static string TierTitle(SettingsNavTier tier) => tier switch
    {
        SettingsNavTier.Basic => "基础类",
        SettingsNavTier.Features => "大功能",
        _ => "其他",
    };

    public static SettingsNavDefinition? Find(string id) =>
        All.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.Ordinal));

    /// <summary>目录中的原始层级；未知 id 返回 null。</summary>
    public static SettingsNavTier? TierOf(string id) => Find(id)?.Tier;
}
