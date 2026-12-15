using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;

namespace FuFuCode.App.Features.Extensions;

/// <summary>
/// 停靠区工作页的通用宿主契约。扩展页面可以实现它，也可以只返回裸控件由
/// <see cref="ControlWorkspacePage"/> 包装。终端专属命令已独立拆分至 <see cref="ITerminalWorkspacePage"/>。
/// </summary>
public interface IWorkspacePage : IDisposable
{
    /// <summary>页面标识，与 <see cref="ExtensionPage.PageId"/> 一致。</summary>
    string PageId { get; }

    /// <summary>可放入停靠页的内容控件。</summary>
    Control View { get; }

    /// <summary>页面可见性或状态变化。</summary>
    event EventHandler? StateChanged;

    bool IsVisible { get; }
    void Show();
    void Hide();

    /// <summary>切换项目；页面按项目路径保留自己的页面状态。</summary>
    void SetProject(string? projectPath, bool useMock);

    /// <summary>宿主全局浮层覆盖或解除覆盖时通知原生 HWND 子窗口（如 WebView2）调整遮挡。</summary>
    void SetOccluded(bool occluded) { }

    /// <summary>把当前快捷键绑定写进页面提示。</summary>
    void UpdateShortcutLabels(Func<string, string> binding) { }
}

/// <summary>终端类停靠页的可选扩展命令面；由终端扩展实现，宿主按能力查询而非按页面 ID 特判。</summary>
public interface ITerminalWorkspacePage : IWorkspacePage
{
    /// <summary>终端作用域快捷键匹配。</summary>
    Func<string, KeyEventArgs, bool>? ShortcutMatches { get; set; }

    bool HasTabs { get; }
    bool HasRunningTab { get; }
    bool HasOutputSelection { get; }

    /// <summary>页面内的命令输入框；用于“复制或中断”快捷键在文本选择时放行编辑器复制。</summary>
    Control? CommandInput { get; }

    Task CopySelectionAsync();
    Task PasteToDraftAsync();
    void FindOutput();
    void ReturnToBottom();
    Task CopyOrInterruptAsync();
    void Interrupt();
    void CreateTerminal();
    Task CloseSelectedAsync();
}

/// <summary>把裸控件包装成通用工作页契约；放置与布局由宿主停靠区负责。</summary>
public sealed class ControlWorkspacePage(string pageId, Control view) : IWorkspacePage
{
    public string PageId { get; } = pageId;
    public Control View { get; } = view;
    public bool IsVisible { get; private set; } = true;

    public event EventHandler? StateChanged { add { } remove { } }

    public void Show() => IsVisible = true;
    public void Hide() => IsVisible = false;
    public void SetProject(string? projectPath, bool useMock) { }

    public void Dispose()
    {
        if (View is IDisposable disposable) disposable.Dispose();
    }
}
