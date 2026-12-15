using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Fui;

internal sealed partial class FumoTuiSession
{
    public ExtensionRuntime Extensions => _runtime.Extensions;

    public FuFuCode.Core.Hosting.RemoteHostClient? HostClient => _runtime.Host;

    public FuFuCode.Core.Hosting.RemoteTeamClient TeamClient => _runtime.Teams;

    public void AttachExtensionInteraction(FuiExtensionInteraction.ISink sink) =>
        _runtime.Interaction.Attach(sink);

    public void DetachExtensionInteraction(FuiExtensionInteraction.ISink sink) =>
        _runtime.Interaction.Detach(sink);

    public IDisposable AttachSidebarStateProvider(ISidebarSessionStateProvider provider) =>
        _runtime.AttachSidebarStateProvider(provider);

    public IReadOnlyDictionary<string, FuFuCode.Core.Hosting.HostExtension>? HostExtensionStates => _runtime.HostExtensionStates;

    public Task SyncHostExtensionsAsync(CancellationToken ct = default) =>
        _runtime.SyncHostExtensionsAsync(ct);

    /// <summary>能力目录按宿主里这条会话的实际运行时事实构建（本轮声明的工具、技能、MCP 与扩展）。</summary>
    public async Task<FuiRuntimeCatalog> ReadRuntimeCatalogAsync(CancellationToken ct)
    {
        using var operation = BeginOperation(ct);
        var facts = await FuiHostCalls.Run(() => _remote.RuntimeAsync(operation.Token));
        return FuiRuntimeCatalogBuilder.Build(FuiRuntimeCatalogInput.From(facts, ExecutionMode == "plan"));
    }

    public async Task<string> ManageDynamicAsync(DynamicCapabilityEntry entry, DynamicCapabilityAction action, CancellationToken ct)
    {
        using var operation = BeginOperation(ct);
        return await FuiHostCalls.Run(() => _remote.ManageDynamicAsync(entry.Kind, action, entry.Name, entry.Scope, operation.Token));
    }

    public async Task<ProjectTrustStatus> SetProjectTrustAsync(ProjectTrustDecision decision, CancellationToken ct)
    {
        using var operation = BeginOperation(ct);
        return await FuiHostCalls.Run(() => _remote.SetProjectTrustAsync(decision, operation.Token));
    }
}
