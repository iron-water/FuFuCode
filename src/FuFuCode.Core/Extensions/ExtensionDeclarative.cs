namespace FuFuCode.Core.Extensions;

// 声明式设置、数据面板与交互原语：纯数据契约，各端用通用渲染显示，扩展不写界面。

public enum ExtensionSettingKind
{
    Toggle,
    Choice,
    Number,
    Text,
}

public sealed record ExtensionSettingField(
    string Key,
    string Label,
    ExtensionSettingKind Kind,
    Func<string> ReadValue,
    Func<string, CancellationToken, ValueTask> WriteValueAsync,
    IReadOnlyList<string>? Choices = null,
    double? Min = null,
    double? Max = null,
    double? Step = null);

public sealed record ExtensionSettingsSection(
    string Namespace,
    string Title,
    IReadOnlyList<ExtensionSettingField> Fields);

public enum SidebarZone
{
    Left,
    Right,
    Bottom,
}

public enum SidebarPanelTone
{
    Plain,
    Quiet,
    Header,
    Info,
    Success,
    Warning,
    Error,
    Accent,
}

/// <summary>声明式侧栏的一行富文本与可选行级交互动作。</summary>
public sealed record SidebarPanelLine(
    string Text,
    SidebarPanelTone Tone = SidebarPanelTone.Plain,
    string? ActionId = null);

/// <summary>扩展面板在双端侧栏中的呈现元数据。</summary>
public sealed record SidebarPanelOptions(
    bool ShowInSidebar = true,
    string Icon = "◫",
    string AppIconKey = "AppsList",
    string ShortTitle = "",
    SidebarZone DefaultZone = SidebarZone.Right,
    int Order = 100,
    string? FullscreenCommand = null,
    IReadOnlyList<string>? Aliases = null);

public sealed record ExtensionPanelMetric(string Label, string Value);

public sealed record ExtensionPanelAction(
    string Id,
    string Label,
    Func<CancellationToken, ValueTask<string>> ExecuteAsync);

public sealed record ExtensionPanelSnapshot(
    string Title,
    IReadOnlyList<ExtensionPanelMetric> Metrics,
    IReadOnlyList<string> Rows,
    IReadOnlyList<ExtensionPanelAction> Actions,
    string? Badge = null,
    IReadOnlyList<SidebarPanelLine>? Lines = null);

/// <summary>扩展的声明式数据/状态面板（默认仅显示在扩展详情页；须显式设置 <see cref="SidebarPanelOptions.ShowInSidebar"/> 为 true 才挂载到侧边栏）。</summary>
public sealed record ExtensionPanel(
    string PanelId,
    string Title,
    Func<ExtensionPanelSnapshot> BuildSnapshot,
    SidebarPanelOptions? Sidebar = null)
{
    public bool IsSidebarPanel => Sidebar?.ShowInSidebar == true;
}

public enum NoticeLevel
{
    Info,
    Warning,
    Error,
}

/// <summary>宿主无关的交互原语：App、FUI、无头宿主各自实现。</summary>
public interface IExtensionInteraction
{
    Task<string?> SelectAsync(string title, IReadOnlyList<string> options, CancellationToken ct = default);
    Task<bool> ConfirmAsync(string title, string message, CancellationToken ct = default);
    Task<string?> InputAsync(string title, string? placeholder = null, string? initialValue = null, CancellationToken ct = default);
    Task<string?> EditAsync(string title, string? prefill = null, CancellationToken ct = default);
    void Notify(string message, NoticeLevel level = NoticeLevel.Info);
    void SetStatus(string key, string? text);
}
