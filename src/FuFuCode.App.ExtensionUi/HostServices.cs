using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using FuFuCode.Core;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App.Features.Extensions;

/// <summary>宿主运行环境信息（自测隔离、视觉特效降级与数据根），供扩展安全查询而无需引用宿主主程序。</summary>
public interface IExtensionHostEnvironment
{
    bool IsSelfTestMode { get; }
    bool NativeModuleSelfTest { get; }
    string? SelfTestDataRoot { get; }
    string DataRoot { get; }
    bool DisableVisualEffects { get; }
    bool ReducedMotion { get; }
    bool ReduceBackgroundBrowserMemory { get; }
    bool StartHostForTesting { get; }
    event Action? VisualEffectsChanged;
    void ShowSurface(Control surface, double offsetY = -6);
}

/// <summary>进程级默认宿主环境访问器，供直接构造的扩展视图（含无头单测）在无显式 DI 时安全读取。</summary>
public static class ExtensionHostEnvironment
{
    private sealed class FallbackEnvironment : IExtensionHostEnvironment
    {
        public bool IsSelfTestMode => false;
        public bool NativeModuleSelfTest => false;
        public string? SelfTestDataRoot => null;
        public string DataRoot => AppDataLayout.DefaultRoot();
        public bool DisableVisualEffects => false;
        public bool ReducedMotion => false;
        public bool ReduceBackgroundBrowserMemory => true;
        public bool StartHostForTesting => false;
        public event Action? VisualEffectsChanged { add { } remove { } }
        public void ShowSurface(Control surface, double offsetY = -6)
        {
            surface.IsVisible = true;
            surface.Opacity = 1;
        }
    }

    private static IExtensionHostEnvironment _current = new FallbackEnvironment();
    public static IExtensionHostEnvironment Current => _current;
    public static void Configure(IExtensionHostEnvironment environment) =>
        _current = environment ?? throw new ArgumentNullException(nameof(environment));
}

/// <summary>宿主停靠区操作服务：打开/关闭/全宽查看/徽标，彻底取代宿主内对具体页面 ID 的硬编码。</summary>
public interface IWorkspaceDockService
{
    void OpenPage(string pageId, SidebarZone? zone = null);
    void ClosePage(string pageId);
    bool IsPageOpen(string pageId);
    void SetFullView(string pageId, bool full);
    void SetBadge(string pageId, string? badge);
    void NotifyPagesChanged();
}

/// <summary>宿主工作区会话与交互桥接，供文件、变更、本地审查、浏览器等侧栏扩展使用。</summary>
public interface IWorkspaceSessionBridge
{
    string? ProjectPath { get; }
    string? SessionId { get; }
    string? ProjectId { get; }
    string? CurrentModel { get; }
    string? BackendName { get; }
    bool IsMock { get; }
    bool IsChatPage { get; }
    bool IsSettingsPage { get; }

    event Action? ContextChanged;
    event Action? TurnSettled;

    Task<ChangeRangeReport> QueryWorkspaceChangesAsync(CancellationToken ct = default);
    Task<ChangeRangeReport> QuerySessionWritesAsync(CancellationToken ct = default);

    Task<string> InsertChatReferenceAsync(string text, string? imagePath = null);
    void NotifyTimeline(string message);
    Task<bool> ConfirmActionAsync(string title, string message, TimeSpan timeout, CancellationToken ct = default);
    Task ShowReadOnlyFileAsync(string path, int line = 1);
    Task<string?> PickSavePathAsync(string title, string suggestedFileName, string? defaultExtension = null,
        string? fileTypeName = null, IReadOnlyList<string>? patterns = null);
    Task CopyTextAsync(string text);
    void OpenExternal(string pathOrUrl);

    bool IsExtensionAvailable(string extensionId);
    IReadOnlyList<HostDiagramRendererInfo> HostDiagrams { get; }
    Task<HostDiagramRenderResult?> RenderHostDiagramAsync(HostDiagramRenderArgs args, CancellationToken ct = default);

    Control CreateMarkdownView(string markdown, string? basePath = null);
    void ShowImageLightbox(Control owner, Control? source, string filePath);
}

/// <summary>扩展动态注册命令面板动作与快捷键路由的宿主服务。</summary>
public interface IAppActionHostService
{
    IDisposable RegisterAction(
        string id,
        string title,
        string group,
        string shortcut,
        string description,
        Func<Task> execute,
        Func<string?>? disabledReason = null,
        bool hideWhenUnavailable = false);

    void RefreshCapabilities();

    bool TryRouteScopedNativeShortcut(
        string scope,
        uint virtualKey,
        KeyModifiers modifiers,
        IReadOnlyCollection<string> knownActionIds,
        Action<string> dispatch);
}

/// <summary>宿主向扩展开放的设置页插槽（例如桌面浏览器扩展挂载浏览器设置，不写死具体类型）。</summary>
public interface IHostSettingsSlotService
{
    IDisposable AttachBrowserSettings(object? viewModel);
}

/// <summary>由文件扩展提供的文件预览能力，宿主聊天点击产物链接时可选解析。</summary>
public interface IFilePreviewService
{
    bool OpenFilePreview(string filePath);
}

/// <summary>由变更扩展提供的变更定位能力，宿主聊天点击变更摘要卡时可选解析。</summary>
public interface IChangesViewerService
{
    Task ShowTurnChangesAsync(string? filePath);
}

/// <summary>由内置浏览器扩展提供的网页打开与本地文件预览能力，宿主点击链接或产物时可选解析。</summary>
public interface IBrowserHostService
{
    bool IsSupported { get; }
    bool OpenUrl(string url);
    bool TryPreviewFile(string path);
}

/// <summary>宿主暴露给内置浏览器扩展的 Agent 浏览器控制桥挂载服务。</summary>
public interface IBrowserBridgeAttachmentService
{
    IDisposable AttachBrowserBridge(BrowserUseBridge bridge);
}

/// <summary>由宿主提供的侧聊会话工厂，供侧聊扩展承载侧聊停靠页。</summary>
public interface ISideChatHostService
{
    Control CreateSideChatHost();
    Task StartSideChatAsync();
}

/// <summary>由宿主提供的通知中心数据与操作宿主，供通知扩展承载通知停靠页。</summary>
public interface INotificationHostService
{
    Control CreateView();
    int UnreadCount { get; }
    bool DeliversToPage { get; }
    event Action? Changed;
    void MarkOpened();
    void SetVisibilityObserver(Func<bool>? isVisible);
}

/// <summary>Graph 模式侧栏面板描述与宿主桥，供 Graph 面板扩展承载 4 个 Graph 停靠页。</summary>
public sealed record GraphPanelDescriptor(string PageId, string Title, string IconKey, SidebarZone DefaultZone);

public interface IGraphPanelsHostService
{
    bool GraphEnabled { get; }
    IReadOnlyList<GraphPanelDescriptor> Panels { get; }
    Control CreatePanelSlot(string panelId);
    event Action? StateChanged;
}
