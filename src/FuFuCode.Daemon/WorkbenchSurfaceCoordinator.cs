using System.Diagnostics;
using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Security;
using FuFuCode.Core.Surfaces;

namespace FuFuCode.Daemon;

/// <summary>
/// 宿主侧元侧边栏与灵动岛实时协调器：
/// 统一托管 <see cref="SurfaceStore"/>、跨端 <c>surface.*</c> 订阅推送流（合帧去抖）、
/// 回合收敛/工具完成/周期触发器重算，以及决策 #3 的原生 C# 扩展编译与重载管道。
/// </summary>
internal sealed class WorkbenchSurfaceCoordinator : ISurfaceController, IDisposable
{
    private readonly SurfaceStore _store;
    private readonly SurfaceScriptRunner _runner = new();
    private readonly ExtensionRuntime _extensions;
    private readonly HostExtensionService _extService;
    private readonly PersistentSessionManager _manager;
    private readonly Func<SessionHub?> _hubAccessor;
    private readonly Func<TeamRuntime?> _teamsAccessor;
    private readonly HostLog _log;
    private readonly SecurityPolicyStore _securityStore;
    private readonly string _epoch = Guid.NewGuid().ToString("N");
    private readonly Lock _watchGate = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Dictionary<string, DateTimeOffset> _lastIntervalRun = new(StringComparer.OrdinalIgnoreCase);
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _watchSessionId;
    private string? _watchProjectRoot;
    private readonly Task _intervalLoop;
    private int _disposed;

    public WorkbenchSurfaceCoordinator(
        string dataRoot,
        ExtensionRuntime extensions,
        HostExtensionService extService,
        PersistentSessionManager manager,
        Func<SessionHub?> hubAccessor,
        Func<TeamRuntime?> teamsAccessor,
        HostLog log)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        _store = new SurfaceStore(dataRoot);
        _securityStore = new SecurityPolicyStore(dataRoot);
        _extensions = extensions ?? throw new ArgumentNullException(nameof(extensions));
        _extService = extService ?? throw new ArgumentNullException(nameof(extService));
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));
        _hubAccessor = hubAccessor ?? throw new ArgumentNullException(nameof(hubAccessor));
        _teamsAccessor = teamsAccessor ?? throw new ArgumentNullException(nameof(teamsAccessor));
        _log = log ?? throw new ArgumentNullException(nameof(log));

        _store.Changed += NotifyChanged;
        _extensions.Changed += NotifyChanged;
        _intervalLoop = Task.Run(RunIntervalLoopAsync);
    }

    public SurfaceStore Store => _store;

    public string Epoch => _epoch;

    public void NotifyChanged()
    {
        TaskCompletionSource prev;
        lock (_watchGate)
        {
            if (_disposed != 0) return;
            prev = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        prev.TrySetResult();
    }

    public (HostSurfaceStateSnapshot Snapshot, Task Changed) CaptureSurfaceWatch(string? projectRoot = null, string? sessionId = null)
    {
        Task changed;
        string? resolvedProject;
        string? resolvedSession;
        lock (_watchGate)
        {
            if (!string.IsNullOrWhiteSpace(sessionId)) _watchSessionId = sessionId.Trim();
            if (!string.IsNullOrWhiteSpace(projectRoot)) _watchProjectRoot = projectRoot.Trim();
            resolvedSession = _watchSessionId ?? _hubAccessor()?.FocusedSessionId;
            resolvedProject = _watchProjectRoot ?? _extensions.Project.Path;
            // 必须在读取快照之前捕获 changed 令牌：若捕获后发生写入，prev.TrySetResult() 保证不漏推。
            changed = _changed.Task;
        }
        var snapshot = InspectSnapshot(resolvedProject, resolvedSession);
        return (snapshot, changed);
    }

    public HostSurfaceStateSnapshot InspectSnapshot(string? projectRoot = null, string? sessionId = null)
    {
        var resolvedSession = string.IsNullOrWhiteSpace(sessionId) ? _hubAccessor()?.FocusedSessionId : sessionId.Trim();
        var resolvedProject = string.IsNullOrWhiteSpace(projectRoot) ? ResolveProjectPath(resolvedSession) : projectRoot.Trim();
        return CreateController(resolvedProject, resolvedSession).CaptureSnapshot(_epoch, resolvedProject, resolvedSession);
    }

    public Task<SurfaceMutationResult> ExecuteAsync(SurfaceCommand command, SurfaceEvalContext context,
        bool isModelCall, CancellationToken ct = default)
    {
        var controller = CreateController(context.ProjectRoot, context.SessionId);
        return controller.ExecuteAsync(command, EnrichContext(context), isModelCall, ct);
    }

    public Task<SurfaceMutationResult> ExecuteHumanCommandAsync(HostSurfaceCommandArgs args, CancellationToken ct = default)
    {
        var resolvedSession = string.IsNullOrWhiteSpace(args.SessionId) ? _hubAccessor()?.FocusedSessionId : args.SessionId.Trim();
        var resolvedProject = string.IsNullOrWhiteSpace(args.ProjectRoot) ? ResolveProjectPath(resolvedSession) : args.ProjectRoot.Trim();
        var ctx = BuildContext(resolvedSession, resolvedProject);
        return ExecuteAsync(args.Command, ctx, isModelCall: false, ct);
    }

    public Task<SurfaceMutationResult> RunHumanActionAsync(HostSurfaceActionArgs args, CancellationToken ct = default)
    {
        var resolvedSession = string.IsNullOrWhiteSpace(args.SessionId) ? _hubAccessor()?.FocusedSessionId : args.SessionId.Trim();
        var resolvedProject = string.IsNullOrWhiteSpace(args.ProjectRoot) ? ResolveProjectPath(resolvedSession) : args.ProjectRoot.Trim();
        var ctx = BuildContext(resolvedSession, resolvedProject);
        var cmd = new SurfaceCommand
        {
            Action = "action",
            Id = args.SurfaceId,
            ActionId = args.ActionId,
            Value = args.Value,
            Values = args.Values,
            State = args.Payload,
        };
        return ExecuteAsync(cmd, ctx, isModelCall: false, ct);
    }

    public void OnSessionClosed(string sessionId) => _store.ClearSession(sessionId);

    public async Task OnTurnSettledAsync(string sessionId, string? projectRoot)
    {
        await EvaluateReactiveAsync(sessionId, projectRoot, "turn_settled").ConfigureAwait(false);
        NotifyChanged();
    }

    public void ScheduleReactiveRefresh(string? sessionId, string? projectRoot, string trigger)
    {
        if (_disposeCts.IsCancellationRequested) return;
        _ = Task.Run(async () =>
        {
            try { await EvaluateReactiveAsync(sessionId, projectRoot, trigger).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _log.Write("surface reactive refresh failed: " + ex.Message); }
        });
    }

    private LocalSurfaceController CreateController(string? projectRoot, string? sessionId)
    {
        var locks = new PermissionLockStore(_store.DataRoot, projectRoot);
        return new LocalSurfaceController(
            _store,
            locks,
            () => IsProjectTrusted(projectRoot),
            () => ResolveEffectiveGrants(projectRoot, sessionId),
            () => _extensions.SidebarPanels.All,
            CompileNativeExtensionAsync);
    }

    private SurfaceEvalContext BuildContext(string? sessionId, string? projectRoot) =>
        EnrichContext(new SurfaceEvalContext(sessionId, projectRoot));

    private SurfaceEvalContext EnrichContext(SurfaceEvalContext context)
    {
        var sid = string.IsNullOrWhiteSpace(context.SessionId) ? _hubAccessor()?.FocusedSessionId : context.SessionId;
        var proj = string.IsNullOrWhiteSpace(context.ProjectRoot) ? ResolveProjectPath(sid) : context.ProjectRoot;
        var controls = _store.LoadControls();
        var allowCSharp = controls.NativeCompile &&
                          IsProjectTrusted(proj) &&
                          ResolveEffectiveGrants(proj, sid).HasFlag(ModelGrant.SessionCSharp);
        var innerRead = context.ReadService;

        return context with
        {
            SessionId = sid,
            ProjectRoot = proj,
            AllowNativeCSharp = allowCSharp,
            ReadService = name => innerRead?.Invoke(name) ?? ReadHostTelemetry(name, sid, proj),
        };
    }

    private string? ReadHostTelemetry(string name, string? sessionId, string? projectRoot)
    {
        var hub = _hubAccessor();
        var live = !string.IsNullOrWhiteSpace(sessionId) ? hub?.FindLive(sessionId) : null;
        return name.Trim().ToLowerInvariant() switch
        {
            "session.id" => sessionId,
            "project.root" => projectRoot,
            "project.trusted" => IsProjectTrusted(projectRoot) ? "true" : "false",
            "session.model" => live?.Session.Chat.CurrentModel,
            "session.activity" => live?.Session.Chat.Activity.ToString().ToLowerInvariant(),
            "team.summary" => _teamsAccessor()?.CaptureTeamWatch().Snapshot is { } teamSnap
                ? JsonSerializer.Serialize(new { teams = teamSnap.Teams.Length }, HostProtocol.Json)
                : null,
            "hub.sessions" => hub is null ? "0" : hub.Live().Count.ToString(),
            _ => null,
        };
    }

    private string? ResolveProjectPath(string? sessionId)
    {
        var hub = _hubAccessor();
        if (!string.IsNullOrWhiteSpace(sessionId) && hub?.FindLive(sessionId) is { } live)
            return live.Info.ProjectPath;
        return _extensions.Project.Path;
    }

    private bool IsProjectTrusted(string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot)) return false;
        try { return ProjectTrustState.Inspect(_manager.Metadata, _store.DataRoot, projectRoot).Decision == ProjectTrustDecision.Trust; }
        catch { return false; }
    }

    private ModelGrant ResolveEffectiveGrants(string? projectRoot, string? sessionId)
    {
        var projectGrants = string.IsNullOrWhiteSpace(projectRoot)
            ? _securityStore.Current.ModelGrants
            : _securityStore.Current.GrantsFor(projectRoot);
        var member = !string.IsNullOrWhiteSpace(sessionId) ? _teamsAccessor()?.Binding(sessionId) : null;
        if (member?.Identity is { } identity)
            projectGrants &= identity.Permissions.ModelGrants;
        return projectGrants;
    }

    private async Task EvaluateReactiveAsync(string? sessionId, string? projectRoot, string trigger)
    {
        var surfaces = _store.ListSurfaces(projectRoot, sessionId);
        foreach (var spec in surfaces)
        {
            if (spec.Disabled || string.Equals(spec.Language, "json", StringComparison.OrdinalIgnoreCase)) continue;
            if (!spec.Triggers.Any(t => string.Equals(t, trigger, StringComparison.OrdinalIgnoreCase))) continue;

            var ctx = BuildContext(sessionId ?? spec.SessionId, projectRoot);
            var res = await _runner.RenderAsync(spec, ctx, _store.Revision + 1, _disposeCts.Token).ConfigureAwait(false);
            if (res.Success)
            {
                _store.UpsertSurface(spec with
                {
                    FaultCount = 0,
                    LastError = null,
                    Disabled = false,
                    State = res.NextState ?? spec.State,
                    UpdatedAtUtc = DateTimeOffset.UtcNow,
                }, res.Snapshot, projectRoot);
            }
            else
            {
                _store.UpsertSurface(spec with
                {
                    FaultCount = res.Snapshot.FaultCount,
                    LastError = res.Snapshot.LastError,
                    Disabled = res.Snapshot.Disabled,
                }, res.Snapshot, projectRoot);
            }
        }
    }

    private async Task RunIntervalLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(_disposeCts.Token).ConfigureAwait(false))
            {
                var sid = _hubAccessor()?.FocusedSessionId;
                var proj = ResolveProjectPath(sid);
                var now = DateTimeOffset.UtcNow;
                var surfaces = _store.ListSurfaces(proj, sid);
                foreach (var spec in surfaces)
                {
                    if (spec.Disabled) continue;
                    var intervalTrigger = spec.Triggers.FirstOrDefault(t =>
                        t.StartsWith("interval:", StringComparison.OrdinalIgnoreCase));
                    if (intervalTrigger is null) continue;
                    if (!TryParseIntervalSeconds(intervalTrigger, out var seconds)) continue;
                    if (_lastIntervalRun.TryGetValue(spec.Id, out var prev) && (now - prev).TotalSeconds < seconds)
                        continue;

                    _lastIntervalRun[spec.Id] = now;
                    var ctx = BuildContext(sid ?? spec.SessionId, proj);
                    var res = await _runner.RenderAsync(spec, ctx, _store.Revision + 1, _disposeCts.Token).ConfigureAwait(false);
                    if (res.Success)
                    {
                        _store.UpsertSurface(spec with
                        {
                            FaultCount = 0,
                            LastError = null,
                            Disabled = false,
                            State = res.NextState ?? spec.State,
                            UpdatedAtUtc = DateTimeOffset.UtcNow,
                        }, res.Snapshot, proj);
                    }
                    else
                    {
                        _store.UpsertSurface(spec with
                        {
                            FaultCount = res.Snapshot.FaultCount,
                            LastError = res.Snapshot.LastError,
                            Disabled = res.Snapshot.Disabled,
                        }, res.Snapshot, proj);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested) { }
        catch (Exception ex) { _log.Write("surface interval loop exited: " + ex.Message); }
    }

    private static bool TryParseIntervalSeconds(string trigger, out int seconds)
    {
        seconds = 5;
        var span = trigger.AsSpan("interval:".Length).Trim();
        if (span.EndsWith("s", StringComparison.OrdinalIgnoreCase))
            span = span[..^1];
        if (!int.TryParse(span, out var parsed)) return false;
        seconds = Math.Clamp(parsed, 1, 3600);
        return true;
    }

    private async Task<(bool Ok, string Message)> CompileNativeExtensionAsync(string id, string source, string outputDir)
    {
        var normId = MetaSurfaceSpec.NormalizeId(id);
        var extRoot = Path.Combine(_store.DataRoot, "extensions");
        var targetDir = !string.IsNullOrWhiteSpace(outputDir) && Directory.Exists(outputDir) &&
                        _extensions.Catalog.Roots.Any(r => Path.GetFullPath(outputDir).StartsWith(Path.GetFullPath(r), StringComparison.OrdinalIgnoreCase))
            ? Path.GetFullPath(outputDir)
            : Path.Combine(extRoot, "native-" + normId);
        var tempWorkDir = Path.Combine(_store.DataRoot, "tmp-native-compile", normId + "-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(targetDir);
            Directory.CreateDirectory(tempWorkDir);
            string projectFile;
            string asmName = "NativeSurface." + normId.Replace('.', '_').Replace('-', '_');

            if (Directory.Exists(source))
            {
                projectFile = Directory.GetFiles(source, "*.csproj", SearchOption.TopDirectoryOnly).FirstOrDefault()
                    ?? throw new InvalidOperationException($"源码目录 '{source}' 中未找到 .csproj。");
                asmName = Path.GetFileNameWithoutExtension(projectFile);
                var existingManifest = Path.Combine(source, "manifest.json");
                if (File.Exists(existingManifest))
                    File.Copy(existingManifest, Path.Combine(targetDir, "manifest.json"), overwrite: true);
            }
            else if (File.Exists(source) && source.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                projectFile = source;
                asmName = Path.GetFileNameWithoutExtension(projectFile);
            }
            else
            {
                var baseDir = AppContext.BaseDirectory;
                var abstractionsDll = Path.Combine(baseDir, "FuFuCode.App.Abstractions.dll");
                var coreDll = Path.Combine(baseDir, "FuFuCode.Core.dll");
                var kernelDll = Path.Combine(baseDir, "FuFuCode.Fumo.Kernel.dll");
                if (!File.Exists(coreDll))
                    return (false, $"缺少核心程序集参考 '{coreDll}'，无法执行内联 C# 原生编译。");

                var csproj = $"""
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup>
                        <TargetFramework>net11.0</TargetFramework>
                        <ImplicitUsings>enable</ImplicitUsings>
                        <Nullable>enable</Nullable>
                        <AssemblyName>{asmName}</AssemblyName>
                      </PropertyGroup>
                      <ItemGroup>
                        <Reference Include="FuFuCode.App.Abstractions"><HintPath>{abstractionsDll}</HintPath></Reference>
                        <Reference Include="FuFuCode.Core"><HintPath>{coreDll}</HintPath></Reference>
                        <Reference Include="FuFuCode.Fumo.Kernel"><HintPath>{kernelDll}</HintPath></Reference>
                      </ItemGroup>
                    </Project>
                    """;
                projectFile = Path.Combine(tempWorkDir, asmName + ".csproj");
                await File.WriteAllTextAsync(projectFile, csproj, _disposeCts.Token).ConfigureAwait(false);
                await File.WriteAllTextAsync(Path.Combine(tempWorkDir, "Extension.cs"), source, _disposeCts.Token).ConfigureAwait(false);
            }

            var manifestPath = Path.Combine(targetDir, "manifest.json");
            if (!File.Exists(manifestPath))
            {
                var manifestJson = JsonSerializer.Serialize(new
                {
                    sdk = ExtensionManifest.Sdk,
                    id = "native." + normId,
                    version = "1.0.0",
                    name = "Native Surface: " + normId,
                    description = "由 ui.surface.native-compile 编译挂载的原生扩展。",
                    enabledByDefault = true,
                    fumo = asmName + ".dll",
                }, HostProtocol.Json);
                await File.WriteAllTextAsync(manifestPath, manifestJson, _disposeCts.Token).ConfigureAwait(false);
            }

            var psi = new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("build");
            psi.ArgumentList.Add(projectFile);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("Release");
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add(targetDir);
            psi.ArgumentList.Add("--nologo");

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 dotnet 编译进程。");
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(_disposeCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(_disposeCts.Token);
            await proc.WaitForExitAsync(_disposeCts.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);

            if (proc.ExitCode != 0)
                return (false, $"原生扩展编译失败（exit={proc.ExitCode}）：\n{stderr}\n{stdout}".Trim());

            await _extService.RescanAsync(_disposeCts.Token).ConfigureAwait(false);
            NotifyChanged();
            return (true, $"原生扩展 'native.{normId}' 已编译并重新加载：{targetDir}");
        }
        finally
        {
            try { if (Directory.Exists(tempWorkDir)) Directory.Delete(tempWorkDir, recursive: true); } catch { }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _store.Changed -= NotifyChanged;
        _extensions.Changed -= NotifyChanged;
        _disposeCts.Cancel();
        lock (_watchGate) _changed.TrySetCanceled();
        try { _intervalLoop.Wait(TimeSpan.FromSeconds(1)); } catch { }
        _disposeCts.Dispose();
    }
}
