using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fui;

internal enum FuiChoiceControlKind { Toggle, Slider, Choice, Checkbox }

internal sealed record FuiChoiceControl(
    FuiChoiceControlKind Kind,
    bool BoolValue = false,
    double NumericValue = 0,
    double Min = 0,
    double Max = 100,
    double Step = 1,
    double CoarseStep = 5,
    string ValueLabel = "",
    string? SettingKey = null);

internal sealed record FuiDetailOption(string Key, string Label, string ActionKey, bool Selected, string? Suffix = null);

internal sealed record FuiChoice(string Value, string Label, string? Detail = null,
    string? SearchText = null, IReadOnlyList<string>? Efforts = null, string? CurrentEffort = null,
    long? ContextLength = null)
{
    public FuiChoiceControl? Control { get; init; }
    public DynamicCapabilityEntry? DynamicCapability { get; init; }
    public ProjectTrustDecision? ProjectTrustDecision { get; init; }
    public string? DetailOptionsHeader { get; init; }
    public IReadOnlyList<FuiDetailOption>? DetailOptions { get; init; }
}
internal enum FuiOverlayKind { Picker, Slash, Outline, Transcript, Copy, Context, Capabilities, Extensions, Mcp, Jobs, Help }
internal sealed record FuiOverlay(string Title, string Query, IReadOnlyList<FuiChoice> Items, int Selected,
    string? Message = null, string? Footer = null, FuiOverlayKind Kind = FuiOverlayKind.Picker,
    string? DetailSelectedOption = null, int DetailScroll = 0, bool DetailAutoReveal = false);
internal sealed record FuiActionResult(string? Notice = null, ITuiSession? Replacement = null);

internal static class FuiChoiceGroups
{
    private const string Prefix = "__group__:";

    internal static FuiChoice Header(string label) => new(Prefix + label, label);

    internal static bool IsGroup(FuiChoice choice) =>
        choice.Value.StartsWith(Prefix, StringComparison.Ordinal) ||
        choice.Value.StartsWith("settings-group:", StringComparison.Ordinal) ||
        FuiJobsWorkbench.IsGroupChoice(choice) ||
        FuiContextWorkbench.IsGroupChoice(choice) ||
        FuiRuntimeCatalog.IsGroupChoice(choice);
}

// Selections carry the backend's ID, never a truncated screen label. A replacement is owned by
// the caller only after the action succeeds; a failed switch must leave the active session usable.
internal interface IFuiWorkbenchSession
{
    Task<IReadOnlyList<FuiChoice>> ChoicesAsync(string action, CancellationToken ct);
    Task<FuiActionResult> ExecuteAsync(string action, string argument, CancellationToken ct);
}

internal interface IFuiExtensionSession
{
    FuFuCode.Core.Extensions.ExtensionRuntime Extensions { get; }
    FuFuCode.Core.Hosting.RemoteHostClient? HostClient => null;
    FuFuCode.Core.Hosting.RemoteTeamClient? TeamClient => null;
    FuFuCode.Core.Hosting.RemoteSurfaceClient? SurfaceClient => null;
    void AttachExtensionInteraction(FuiExtensionInteraction.ISink sink);
    void DetachExtensionInteraction(FuiExtensionInteraction.ISink sink);
    IDisposable AttachSidebarStateProvider(FuFuCode.Core.Extensions.ISidebarSessionStateProvider provider) => NoopDisposable.Instance;
    IDisposable AttachSessionHostService(FuFuCode.Core.Extensions.ISessionHostService service) => NoopDisposable.Instance;
    FuFuCode.Core.Extensions.SessionHostSnapshot ReadOwnProjectSessions() => FuFuCode.Core.Extensions.SessionHostSnapshot.Empty;
    void DeleteOwnProjectSession(string sessionId) => throw new NotSupportedException("当前会话不支持删除历史会话。");
    IReadOnlyDictionary<string, FuFuCode.Core.Hosting.HostExtension>? HostExtensionStates => null;
    Task SyncHostExtensionsAsync(CancellationToken ct = default) => Task.CompletedTask;
}

internal sealed class NoopDisposable : IDisposable
{
    internal static readonly NoopDisposable Instance = new();
    public void Dispose() { }
}

internal interface IFuiAppSettingsSession
{
    FuFuCode.Core.AppSettingsStore AppSettings { get; }
}
