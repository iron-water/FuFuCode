namespace FuFuCode.App.Features.SettingsExperience;

/// <summary>
/// 设置侧栏分类图标调色板（Win11 设置式彩色分类图标）。
/// 设计规范 [settings-design-spec.md](../../../../../../docs/design/settings-design-spec.md) §9 已声明
/// 这是「唯一允许的硬编码分类色」例外：不随主题变化、颜色集中在此单点维护。
/// 新增分类只能从这里取色，禁止在任何视图里另写裸 hex。
/// </summary>
internal static class SettingsNavPalette
{
    /// <summary>主题青（外观 / 终端 / 后台与托盘）。</summary>
    public const string Accent = "#4CC2FF";

    /// <summary>中性灰（关于 / 键盘 / 储存 / 高级）。</summary>
    public const string Neutral = "#8A8A8E";

    /// <summary>安全绿（网络 / 安全中心 / 性能监控）。</summary>
    public const string Green = "#6CCB5F";

    /// <summary>暖橙（模型 / 性能与内存）。</summary>
    public const string Orange = "#FF9E4C";

    /// <summary>紫（扩展）。</summary>
    public const string Purple = "#8B5CF6";

    /// <summary>蓝（浏览器）。</summary>
    public const string Blue = "#3399FF";

    /// <summary>黄（文件 / 通知）。</summary>
    public const string Yellow = "#FFC83D";

    /// <summary>淡紫（配置文件 / 记忆）。</summary>
    public const string Violet = "#B48CFF";
}
