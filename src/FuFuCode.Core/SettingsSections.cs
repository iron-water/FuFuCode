using FuFuCode.Core.Backend;

namespace FuFuCode.Core;

/// <summary>设置页一级分类层级：App 与 FUI 共用同一套三级骨架。</summary>
public enum SettingsSectionTier
{
    /// <summary>基础类：外观、关于、网络、键盘、模型、安全、储存、性能、高级。</summary>
    Basic,

    /// <summary>大功能：扩展、浏览器、终端、文件管理。</summary>
    Features,

    /// <summary>其他：通知、后台、配置文件、会话与消息等二级小功能。</summary>
    Other,
}

/// <summary>一个设置分区的身份（id / 标题 / 层级）。</summary>
public sealed record SettingsSectionDefinition(string Id, string Title, SettingsSectionTier Tier);

/// <summary>
/// App 与 FUI 设置页同构的分区目录（唯一真源）：id、标题、层级与先后顺序。
/// 各前端只决定分区里放哪些行，不得自造分区名或改层级；某端没有内容的分区直接不显示（不留占位页）。
/// </summary>
public static class SettingsSections
{
    public const string Appearance = "appearance";
    public const string About = "about";
    public const string Network = "network";
    public const string Shortcuts = "shortcuts";
    public const string Models = "models";
    public const string Security = "security";
    public const string Storage = "storage";
    public const string Performance = "performance";
    public const string Advanced = "advanced";
    public const string Extensions = "marketplace";
    public const string Browser = "browser";
    public const string Terminal = "terminal";
    public const string Notifications = "notifications";
    public const string Background = "background";
    public const string Config = "config";
    public const string Functions = "functions";
    public const string Memory = "memory";

    public static readonly IReadOnlyList<SettingsSectionTier> TierOrder =
        [SettingsSectionTier.Basic, SettingsSectionTier.Features, SettingsSectionTier.Other];

    public static readonly IReadOnlyList<SettingsSectionDefinition> All =
        CapabilityRegistry.GetNavPages()
            .Select(p => new SettingsSectionDefinition(
                p.Ref ?? p.Key["ui.page.".Length..],
                p.Title,
                Enum.TryParse<SettingsSectionTier>(p.Ui?.Tier, ignoreCase: true, out var tier) ? tier : SettingsSectionTier.Other))
            .ToArray();

    public static SettingsSectionDefinition? Find(string? id) =>
        id is null ? null : All.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal));

    public static string TierTitle(SettingsSectionTier tier) => tier switch
    {
        SettingsSectionTier.Basic => "基础类",
        SettingsSectionTier.Features => "大功能",
        _ => "其他",
    };
}
