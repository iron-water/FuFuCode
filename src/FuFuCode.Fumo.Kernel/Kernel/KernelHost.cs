namespace FuFuCode.Core.Backend;

public sealed record KernelBudget(int? Rounds = null, TimeSpan? WallTime = null, long? Tokens = null);
public enum ApprovalLevel { Full, Automatic, Rules, Human }
public interface IKernelPermissions
{
    ApprovalLevel Level { get; }
    bool Locked { get; }
    bool Tighten(ApprovalLevel level);
    bool TrySetByModel(ApprovalLevel level, out string? error);
}

/// <summary>宿主的审批强度控制器。未锁时模型可按授权调整；一旦锁定，只有人类入口可解锁或放宽。</summary>
public sealed class KernelPermissions(ApprovalLevel minimum = ApprovalLevel.Full, bool locked = false) : IKernelPermissions
{
    private readonly Lock _gate = new();
    private readonly ApprovalLevel _minimum = minimum;
    private ApprovalLevel _level = minimum;
    private bool _locked = locked;
    public ApprovalLevel Minimum => _minimum;
    public ApprovalLevel Level { get { lock (_gate) return _level; } }
    public bool Locked { get { lock (_gate) return _locked; } }
    public void SetLocked(bool value) { lock (_gate) _locked = value; }
    public bool Tighten(ApprovalLevel level)
    {
        lock (_gate)
        {
            if (_locked || !Enum.IsDefined(level) || level < _level) return false;
            _level = level;
            return true;
        }
    }
    public bool TrySetByModel(ApprovalLevel level, out string? error)
    {
        lock (_gate)
        {
            if (!Enum.IsDefined(level))
            {
                error = "无效的审批档位（支持 Full、Automatic、Rules、Human）。";
                return false;
            }
            if (_locked)
            {
                error = "审批档位已锁定，仅人类可解锁。";
                return false;
            }
            if (level < _minimum)
            {
                error = "不能突破宿主设定的最低审批底线。";
                return false;
            }
            _level = level;
            error = null;
            return true;
        }
    }
    public void SetByHost(ApprovalLevel level)
    {
        if (!Enum.IsDefined(level) || level < _minimum) throw new UnauthorizedAccessException("不能放宽宿主设定的审批上限。");
        lock (_gate) _level = level;
    }
}

/// <summary>Chat、CLI 或其他宿主为一场会话提供的契约。</summary>
public sealed record KernelHost(string Identity, string Workspace, ToolEffect Allowed = ToolEffect.All)
{
    /// <summary>宿主签发的长期身份。原 Identity 继续作为旧宿主的诊断标签。</summary>
    public AgentIdentity? Agent { get; init; }
    /// <summary>宿主实时解析的最新身份（例如普通根会话动态创建团队后的成员身份）；仅供宿主与内核边界读取。</summary>
    public Func<AgentIdentity?>? ResolveAgent { get; init; }
    internal AgentIdentity? EffectiveAgent => ResolveAgent == null ? Agent : ResolveAgent() ?? throw new UnauthorizedAccessException("宿主无法确认成员身份。");
    /// <summary>只供宿主为当前会话签发协作能力，绝不交给团队成员复用。</summary>
    public Func<IEnumerable<Capability>>? LabmenCapabilities { get; init; }
    public KernelBudget Budget { get; init; } = new();
    public WorkspaceIdentity? WorkspaceIdentity { get; init; }
    /// <summary>是否为受管隔离工作树（如 团队成员 fork）；为 true 时启用工作树读写边界墙。普通会话默认为 false。</summary>
    public bool ManagedWorkspace { get; init; }
    public bool CheckpointPerRound { get; init; }
    public Action<string>? RoundCheckpoint { get; init; }
    /// <summary>宿主单次运行的影子 Git 检查点覆写（auto / on / off）；null 时按项目 .fumo/workspace.json 与全局设置解析。</summary>
    public string? CheckpointsMode { get; init; }
    /// <summary>
    /// 本会话工具命令进程的环境变量；null 继承宿主进程。会话宿主一个进程服务多端，
    /// 用它把「打开该会话的客户端」的环境（PATH、venv、开发 shell）交给工具。
    /// </summary>
    public IReadOnlyDictionary<string, string>? ProcessEnvironment { get; init; }
    public KernelPermissions Permissions { get; init; } = new();
    public ModelGrant GrantCeiling { get; init; } = ModelGrant.All;
    public DispatchPolicy? Dispatch { get; init; }
    public Services.KernelServices? ApplicationServices { get; init; }
    /// <summary>纯 C# 宿主代码按会话注入的受管能力提供者（不得覆盖内核内置原语或元工具，不开放给动态脚本或 ext/ 扩展）。</summary>
    public Func<IEnumerable<ICapabilityProvider>>? CapabilityProviders { get; init; }
    public IEnumerable<Capability> GetLabmenCapabilities()
    {
        if (LabmenCapabilities is null) yield break;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var capability in LabmenCapabilities())
        {
            var descriptor = capability.Descriptor;
            if (!CapabilityNames.IsLabmen(descriptor.Name) || descriptor.Trust != TrustTier.Kernel || !names.Add(descriptor.Name))
                throw new InvalidOperationException($"无效或重复的宿主协作能力 '{descriptor.Name}'。");
            if (descriptor.Name != CapabilityNames.Team && string.IsNullOrWhiteSpace(EffectiveAgent?.TeamId))
                throw new UnauthorizedAccessException("仅团队成员可使用 msg 和 board。");
            yield return capability with { Descriptor = descriptor with { Source = ToolSource.Meta, Origin = "labmen" } };
        }
    }
    public Func<CapabilityDescriptor,bool>? Authorize { get; init; }
    public bool Allows(CapabilityDescriptor tool) => (tool.Effects & ~Allowed) == 0 && (Authorize?.Invoke(tool) ?? true);
}

public interface IApprover { Task<bool> ApproveAsync(PureToolCall call, CancellationToken token); }

/// <summary>外部安全规则在触发显式人工确认时写入的异步局部标记（避免内核反向引用安全实现）。</summary>
public static class ApprovalContext
{
    private static readonly AsyncLocal<bool> RequiredSlot = new();
    public static bool SecurityApprovalRequired
    {
        get => RequiredSlot.Value;
        set => RequiredSlot.Value = value;
    }
}

public sealed class SessionApprover(KernelPermissions permissions, Func<PureToolCall, CapabilityDescriptor> describe,
    Func<PureToolCall, CancellationToken, Task<bool>> ask) : IApprover
{
    private static readonly SemaphoreSlim HumanDialog = new(1, 1);
    public Task<bool> ApproveAsync(PureToolCall call, CancellationToken token) => permissions.Level switch
    {
        ApprovalLevel.Full => Task.FromResult(true),
        ApprovalLevel.Automatic when !ApprovalContext.SecurityApprovalRequired &&
            !describe(call).ExternalEffects => Task.FromResult(true),
        ApprovalLevel.Rules when !ApprovalContext.SecurityApprovalRequired && describe(call).PlanSafeFor(call) => Task.FromResult(true),
        _ => AskOne(call, token)
    };
    private async Task<bool> AskOne(PureToolCall call, CancellationToken token)
    {
        await HumanDialog.WaitAsync(token).ConfigureAwait(false);
        try { return await ask(call, token).ConfigureAwait(false); }
        finally { HumanDialog.Release(); }
    }
}
