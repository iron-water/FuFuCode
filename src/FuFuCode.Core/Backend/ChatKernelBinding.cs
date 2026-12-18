using FuFuCode.Core.Backend;

namespace FuFuCode.Core;

/// <summary>
/// 组合根在打开会话时提供的绑定。扩展与会话工具走 <see cref="Tools"/>，一律按外部能力登记；
/// <see cref="Prompt"/> 是扩展 System 段，每轮拉取。
/// </summary>
public sealed record ChatKernelBinding(KernelHost Host, Func<IEnumerable<Capability>>? Tools = null, Func<string?>? Prompt = null)
{
    /// <summary>仅逻辑 fork 会话使用。每次通过宿主绑定取得短租约，由调用方释放。</summary>
    public Func<WorkspaceBranch.Lease>? LogicalLeaseFactory { get; init; }

    /// <summary>宿主或组合根注入的扩展运行时，供统一权限治理读写启停与锁状态。</summary>
    public Extensions.ExtensionRuntime? Extensions { get; init; }

    /// <summary>宿主注入的扩展侧栏面板注册表。</summary>
    public Extensions.ISidebarPanelRegistry? SidebarPanels { get; init; }

    /// <summary>宿主或会话注入的元界面控制器（meta-sidebar / dynamic island / native compile）。</summary>
    public Surfaces.ISurfaceController? Surfaces { get; init; }
}
