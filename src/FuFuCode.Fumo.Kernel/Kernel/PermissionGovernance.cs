using System.Text.Json;

namespace FuFuCode.Core.Backend;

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

/// <summary>
/// 单个权限或功能开关的标准化投影（对齐「前哨 + 三闸门 + 后哨」机制）：
/// 闸门 1（<see cref="ModelExposed"/>）、闸门 2（<see cref="PromptVisible"/>）、闸门 3（<see cref="Locked"/>）。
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
    string? Allowed = null);

/// <summary>模型或宿主经统一权限治理口修改某项权限后的结果回执。</summary>
public sealed record PolicyMutationResult(
    bool Success,
    string Message,
    PolicyEntry? Entry = null);

/// <summary>
/// 统一权限自省与按锁变更契约（由 Core/宿主实现并注入内核元工具与上下文提示构建器）。
/// 所有通过闸门 1 开放给模型的权限均经此接口实现「全可达查询 + 受锁裁决修改」。
/// </summary>
public interface IPermissionGovernance
{
    /// <summary>列出全部模型可见权限的当前值、预填默认值、锁状态（locked）与风险建议等级。</summary>
    IReadOnlyList<PolicyEntry> ListEntries();

    /// <summary>按标准键或别名查找单个开放权限项；未开放给模型时返回 null。</summary>
    PolicyEntry? FindEntry(string key);

    /// <summary>尝试修改权限值。模型侧调用（human=false）在已锁或未开放时拒绝；锁位自身只能由人类修改。</summary>
    PolicyMutationResult SetValue(string key, JsonElement value, bool human = false);

    /// <summary>供预设系统提示词（闸门 2）生成紧凑的一手权限与自省引导摘要。</summary>
    string? BuildPromptSummary() => null;
}
