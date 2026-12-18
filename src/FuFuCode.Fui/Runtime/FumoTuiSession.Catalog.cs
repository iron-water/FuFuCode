using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Fui;

internal sealed partial class FumoTuiSession
{
    public ExtensionRuntime Extensions => _runtime.Extensions;

    public FuFuCode.Core.Hosting.RemoteHostClient? HostClient => _runtime.Host;

    public FuFuCode.Core.Hosting.RemoteTeamClient TeamClient => _runtime.Teams;

    public FuFuCode.Core.Hosting.RemoteSurfaceClient SurfaceClient => _runtime.Surfaces;

    public void AttachExtensionInteraction(FuiExtensionInteraction.ISink sink) =>
        _runtime.Interaction.Attach(sink);

    public void DetachExtensionInteraction(FuiExtensionInteraction.ISink sink) =>
        _runtime.Interaction.Detach(sink);

    public IDisposable AttachSidebarStateProvider(ISidebarSessionStateProvider provider) =>
        _runtime.AttachSidebarStateProvider(provider);

    public IDisposable AttachSessionHostService(ISessionHostService service) =>
        _runtime.AttachSessionHostService(service);

    public SessionHostSnapshot ReadOwnProjectSessions()
    {
        var projectPath = AppDataLayout.NormalizeProjectPath(Project);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var project = _runtime.Metadata.ListProjects()
            .FirstOrDefault(p => string.Equals(AppDataLayout.NormalizeProjectPath(p.Path), projectPath, comparison));
        if (project is null) return new SessionHostSnapshot(Project, Id, []);
        var cards = SessionAttentionCatalog.Load(_runtime.Layout, _runtime.Metadata, project.Id, Id, project.Id);
        var ordered = SessionAttentionCatalog.OrderForAttention(
            cards.Where(c => (c.Resumable || string.Equals(c.Record.Id, Id, StringComparison.Ordinal)) &&
                             SessionAttention.IsOwnProject(c.Record, project)),
            Id);
        var entries = ordered.Select(c => new SessionListEntry(
            c.Record.Id,
            SessionTitles.Display(c.Record),
            c.Project.Path,
            c.Record.LastOpened,
            string.Equals(c.Record.Id, Id, StringComparison.Ordinal),
            c.Resumable,
            c.Summary.Count,
            c.Summary.Preview,
            c.Record.ParentSessionId)).ToArray();
        return new SessionHostSnapshot(Project, Id, entries);
    }

    public void DeleteOwnProjectSession(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (string.Equals(sessionId, Id, StringComparison.Ordinal))
            throw new InvalidOperationException("不能删除当前正在进行的会话；请先新建或切换到其他会话。");
        SessionDeletion.Delete(_runtime.Layout, _runtime.Metadata, Project, sessionId);
    }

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
