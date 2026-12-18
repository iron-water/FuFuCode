using System.Text.Json;
using System.Text.Json.Serialization;

namespace FuFuCode.Core.Backend;

/// <summary>统一权限两锁模型状态：未锁（Free）、权限冻结锁（Locked）、范围约束锁（Bounded）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PermissionLockState>))]
public enum PermissionLockState
{
    Free = 0,
    Locked = 1,
    Bounded = 2,
}

/// <summary>单条权限锁记录（<c>locks.json</c>、项目层 <c>.fumo/locks.json</c> 与会话事件共用）。</summary>
public sealed record PermissionLockRecord(
    PermissionLockState State,
    JsonElement? Bound,
    string Layer,
    string SetBy,
    DateTimeOffset? At = null);

/// <summary>后哨行为建议等级：当权限通过三道闸门且允许模型改值时，提示模型应当何时及如何修改。</summary>
public enum PolicyAdvisory
{
    None = 0,
    /// <summary>无风险：工作流或运行参数调优，模型可按需要自主调整。</summary>
    Safe = 1,
    /// <summary>有风险：会扩大持久化或外部副作用面，修改需审慎并在结果中保持透明。</summary>
    Risky = 2,
    /// <summary>建议咨询人类：高敏感边界变更前，建议先通过交互向人类确认。</summary>
    AskHuman = 3,
    /// <summary>仅明确指示时修改：平时保持默认/预填值，仅响应人类用户或项目指令明确要求时更改。</summary>
    ExplicitInstructionOnly = 4,
}

/// <summary>配置项生效时机：即时生效 / 下轮生效 / 下代重建 / 重启生效。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ApplyMode>))]
public enum ApplyMode
{
    Live = 0,
    NextTurn = 1,
    Generation = 2,
    Restart = 3,
}

/// <summary>
/// 单个权限或功能开关的标准化投影（对齐「前哨 + 三闸门 + 后哨」与两锁模型）：
/// 闸门 1（<see cref="ModelExposed"/>）、闸门 2（<see cref="PromptVisible"/>）、闸门 3（<see cref="Locked"/> / <see cref="Bound"/>）。
/// </summary>
public sealed record PolicyEntry(
    string Key,
    string Category,
    string Label,
    object? Value,
    object? Prefill,
    bool ModelExposed,
    bool PromptVisible,
    bool Locked,
    PolicyAdvisory Advisory,
    string? Description = null,
    string? Allowed = null,
    JsonElement? Bound = null,
    string? LockLayer = null,
    string? LockSetBy = null,
    ApplyMode Apply = ApplyMode.Live,
    JsonElement? Schema = null,
    string? Kind = null);

/// <summary>模型或宿主经统一权限治理口修改某项权限后的结果回执。</summary>
public sealed record PolicyMutationResult(
    bool Success,
    string Message,
    PolicyEntry? Entry = null);

/// <summary>人类对单条提权请求的生效范围决定（Deny 为 fail-safe 默认）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ElevationDecisionScope>))]
public enum ElevationDecisionScope
{
    Deny = 0,
    Session = 1,
    Project = 2,
    Global = 3,
}

/// <summary>服务端对模型提权请求核实并富化后的描述符（供各端 UI 诚实展示给人类）。</summary>
public sealed record PreparedElevation(
    string Id,
    string Key,
    string Title,
    string Action,
    string? RequestedValue,
    string? RequestedBound,
    string? CurrentValue,
    string LockState,
    string? CurrentBound,
    string? LockLayer,
    string? LockSetBy,
    string Advisory,
    string? Reason,
    string SuggestedScope,
    IReadOnlyList<string> AllowedScopes,
    bool Supported,
    string? UnsupportedReason = null);

/// <summary>人类在交互问答 UI 中对单条提权请求作出的显式决定。</summary>
public sealed record ElevationDecision(
    string Id,
    string Key,
    ElevationDecisionScope Scope);

/// <summary>宿主执行人类提权决定后的结构化回执。</summary>
public sealed record ElevationApplyResult(
    string Id,
    string Key,
    ElevationDecisionScope Decision,
    bool Applied,
    string Message,
    PolicyEntry? Entry = null);

/// <summary>
/// 统一权限自省与按锁变更契约（由 Core/宿主实现并注入内核元工具与上下文提示构建器）。
/// 所有通过闸门 1 开放给模型的权限均经此接口实现「全可达查询 + 受锁裁决修改」。
/// </summary>
public interface IPermissionGovernance
{
    /// <summary>列出全部模型可见权限的当前值、预填默认值、锁状态（locked）、范围锁（bound）与风险建议等级。</summary>
    IReadOnlyList<PolicyEntry> ListEntries();

    /// <summary>按标准键或别名查找单个开放权限项；未开放给模型时返回 null。</summary>
    PolicyEntry? FindEntry(string key);

    /// <summary>尝试修改权限值。模型侧调用（human=false）在已锁、越界或未开放时拒绝；锁位解锁只能由人类修改。</summary>
    PolicyMutationResult SetValue(string key, JsonElement value, bool human = false);

    /// <summary>模型在 session 层收紧锁（仅允许加锁或收窄 bound，不允许解锁或放宽）。</summary>
    PolicyMutationResult LockByModel(string key, JsonElement? bound = null) =>
        new(false, "当前会话未启用模型自锁通道。");

    /// <summary>供预设系统提示词（闸门 2）生成紧凑的一手权限与自省引导摘要。</summary>
    string? BuildPromptSummary() => null;

    /// <summary>校验并富化模型通过 <c>ask_user</c> 发起的单条提权请求（不应用任何变更）。</summary>
    PreparedElevation PrepareElevation(
        string id,
        string key,
        string action,
        string? requestedValue,
        string? requestedBound,
        string? reason,
        string? suggestedScope) =>
        new(id, key, key, action, requestedValue, requestedBound, null, "Free", null, null, null,
            PolicyAdvisory.AskHuman.ToString(), reason, "session", ["deny"], Supported: false,
            UnsupportedReason: "当前会话未启用结构化提权服务。");

    /// <summary>仅由受信宿主在收到人类明确 UI 答复后调用，按选定范围直接执行提权/解锁/放宽。</summary>
    ElevationApplyResult ApplyHumanElevation(PreparedElevation request, ElevationDecisionScope decision) =>
        new(request.Id, request.Key, decision, Applied: false, "当前会话未启用结构化提权服务。");
}
