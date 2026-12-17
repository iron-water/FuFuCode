using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using FuFuCode.Core.Diagnostics;
using FuFuCode.Core.Shell;
namespace FuFuCode.Core.Backend;

/// <summary>
/// 纯 C# 生产级工具调度器：执行文件读写/编辑、代码正则检索、通配发现、目录浏览与受控命令，
/// 具有工作区路径边界守卫与进程树超时清理，零 Python/Node.js 运行时依赖。
/// </summary>
public sealed partial class ProductionToolDispatcher : IPureToolDispatcher, ICapabilityProvider, IPrimitivesDispatcher
{
    private readonly string _workspaceRoot;
    private readonly string _workspacePrefix;
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // 默认检索与遍历时忽略的噪音文件夹（FrozenSet 支持 ReadOnlySpan<char> 零分配查找）
    private static readonly FrozenSet<string> ExcludedDirectories = FrozenSet.ToFrozenSet(
        [
            ".git", ".claude", "bin", "obj", "node_modules", "out", "artifacts", ".vs", ".idea", ".workbuddy",
            "dist", "target", "coverage", "venv", ".venv", ".next", ".gradle", "__pycache__", ".dart_tool",
            ".pytest_cache", ".mypy_cache", ".terraform", "Pods", "DerivedData", ".next-cache"
        ],
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public ProductionToolDispatcher(string? workspaceRoot = null)
    {
        _workspaceRoot = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(workspaceRoot ?? Environment.CurrentDirectory));
        // 驱动器根（"C:\"）本身已带分隔符，不能再补一个；其余路径统一补一个，
        // 避免根目录带尾分隔符时所有子路径被误判为越界。
        _workspacePrefix = Path.EndsInDirectorySeparator(_workspaceRoot)
            ? _workspaceRoot
            : _workspaceRoot + Path.DirectorySeparatorChar;
    }

    public string WorkspaceRoot => _workspaceRoot;
    /// <summary>Only a managed host can supply the short lease for an unmaterialized team member.</summary>
    public Func<WorkspaceBranch.Lease>? LogicalLeaseFactory { get; init; }
    private readonly SemaphoreSlim _logicalGate = new(1, 1);
    private volatile bool _ordinaryFiles;
    /// <summary>记录实际进程的启动与退出，不参与放行决策。</summary>
    public Action<PureToolCall, string, int?>? HostExecutionAudit { get; set; }
    public Security.SecurityPolicyEvaluator? SecurityEvaluator { get; set; }
    /// <summary>覆盖进程级 FUMO 高级设置（测试或独立宿主使用）；null 时读 <see cref="FumoRuntimeSettings"/>。</summary>
    public Func<FumoSettings?>? FumoSettingsProvider { get; set; }
    /// <summary>命令进程使用的环境；null 继承当前进程。见 <see cref="KernelHost.ProcessEnvironment"/>。</summary>
    public IReadOnlyDictionary<string, string>? ProcessEnvironment { get; init; }
    private bool SecurityReadable(string path) => SecurityEvaluator is null ||
        SecurityEvaluator.FileAction(path) == Security.SecurityAction.Allow;

    // 会话级工作区文件索引已移除：单把全局锁 + 30 秒浅 mtime 陈旧期让深层改动最长 30 秒不可见，
    // 索引为空时还要把同一棵树遍历第二遍，而且它只覆盖"检索起点恰好是工作区根"这一种情况。
    // 现在每次检索都直接遍历磁盘（惰性、可剪枝、按遍历序），只有一条事实源，不存在陈旧窗口。

    private string Relative(string fullPath) =>
        Path.GetRelativePath(_workspaceRoot, fullPath).Replace('\\', '/');

    /// <summary>
    /// 为一次检索建立独立上下文：检索根、展示基准与从仓库根到检索根的 .gitignore 分层。
    /// 工作区根只用来决定展示路径，不参与检索坐标。
    /// </summary>
    private SearchScope CreateSearchScope(string targetDirectory, bool includeIgnored) =>
        SearchScope.Create(_workspaceRoot, targetDirectory, includeIgnored, NestedIgnoreRules);

    private volatile PermissionMode _mode = PermissionMode.Default;

    /// <summary>当前会话的权限模式（默认 Default）。Plan 模式下禁止修改文件与执行系统命令。</summary>
    public PermissionMode Mode
    {
        get => _mode;
        set => _mode = value;
    }

    public sealed record PlanStep(string Title, string Status);
    public sealed record AgentPlan(IReadOnlyList<PlanStep> Steps, string? Notes);

    private volatile AgentPlan? _currentPlan;

    /// <summary>模型当前维护的结构化计划快照。</summary>
    public AgentPlan? CurrentPlan
    {
        get => _currentPlan;
        private set => _currentPlan = value;
    }

    public string? FormatPlanSnippet()
    {
        var plan = CurrentPlan;
        if (plan is not { Steps.Count: > 0 }) return null;

        var sb = new StringBuilder();
        sb.AppendLine("# 当前执行计划（Task Plan）");
        for (var i = 0; i < plan.Steps.Count; i++)
        {
            var mark = plan.Steps[i].Status switch
            {
                "completed" => "[x]",
                "in_progress" => "[>]",
                _ => "[ ]"
            };
            sb.AppendLine($"{mark} 步骤 {i + 1}: {plan.Steps[i].Title} ({plan.Steps[i].Status})");
        }
        if (!string.IsNullOrEmpty(plan.Notes))
            sb.AppendLine($"备注: {plan.Notes}");
        return sb.ToString().TrimEnd();
    }

    public CapabilityDescriptor? DescribeTool(string name) =>
        Registry.Value.TryGetValue(name, out var item) ? BindDescriptor(item.Descriptor) : null;

    private CapabilityDescriptor BindDescriptor(CapabilityDescriptor descriptor)
    {
        if (descriptor.Name != "run_command") return descriptor;
        var provider = FumoSettingsProvider;
        var current = provider is not null ? provider() : Shell.FumoRuntimeSettings.Current;
        var definition = current?.AllowCommandTimeoutOverride == false
            ? RunCommandDefinitionWithoutTimeout
            : RunCommandDefinitionWithTimeout;
        return descriptor with
        {
            Definition = definition,
            DefaultTimeout = call => ResolveDefaultCommandTimeout(call, provider?.Invoke()),
        };
    }

    private sealed record Primitive(CapabilityDescriptor Descriptor,
        Func<ProductionToolDispatcher, PureToolCall, CancellationToken, Task<PureToolResult>> Execute);
    // 描述符和执行函数由每个原语一起声明；管线没有第二张工具名白名单。
    private static readonly Lazy<IReadOnlyDictionary<string, Primitive>> Registry = new(BuildRegistry);
    private static IReadOnlyDictionary<string, Primitive> BuildRegistry() =>
        new[] { ReadFile, WriteFile, EditFile, ListDir, GrepSearch, GlobFiles, RunCommand, UpdatePlan, AskUser }
            .Select(item => item with { Descriptor = item.Descriptor with { Source = ToolSource.Primitive, Origin = "kernel" } })
            .ToDictionary(item => item.Descriptor.Name, StringComparer.Ordinal);
    public static CapabilityDescriptor Describe(string name) => Registry.Value.TryGetValue(name, out var item)
        ? item.Descriptor : CapabilityDescriptor.External(new(name, "", "{}"));
    public static IReadOnlyList<PureToolDefinition> GetBuiltinToolDefinitions() =>
        Registry.Value.Values.Select(p => p.Descriptor.Definition).ToArray();
    public IEnumerable<Capability> Capabilities => Registry.Value.Values.Select(p => new Capability(BindDescriptor(p.Descriptor), DispatchAsync));

    /// <summary>是否为内核元工具、保留入口或原生原语名（插件不得同名覆盖）。</summary>
    public static bool IsBuiltinToolName(string toolName) =>
        CapabilityNames.IsMeta(toolName) ||
        Registry.Value.ContainsKey(toolName);

    public async Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        cancellationToken.ThrowIfCancellationRequested();

        // Plan 模式权限守卫：只允许明确只读的原生工具与 update_plan / ask_user。
        // 第三方插件/MCP/团队成员无法证明只读，统一按变更性拦截。
        if (Mode == PermissionMode.Plan && !Describe(call.Name).PlanSafe)
        {
            return new PureToolResult(call.Id, false,
                $"【Plan 规划模式拦截】：当前会话处于只读 Plan 模式，禁止执行变更工具 '{call.Name}'。请先使用 update_plan 整理并确认规划，再由用户切换执行模式。");
        }

        HostExecutionAudit?.Invoke(call, "dispatching", null);
        try
        {
            if (LogicalLeaseFactory != null && !_ordinaryFiles && call.Name is
                "read_file" or "list_dir" or "glob_files" or "grep_search" or "write_file" or "edit_file" or "run_command")
            {
                var logical = await DispatchLogicalAsync(call, cancellationToken).ConfigureAwait(false);
                if (logical != null)
                {
                    HostExecutionAudit?.Invoke(call, logical.Success ? "completed" : "failed", null);
                    return logical;
                }
            }
#if FUFUREFS_DEFERRED
            if (DeferredRefsFork.IsLocal(_workspaceRoot))
            {
                if (call.Name is "write_file" or "edit_file")
                {
                    var claims = BuildMultiOrSingleWriteClaims(call, _workspaceRoot, allowFilesArray: true);
                    await DeferredRefsFork.BeforeWrite(_workspaceRoot, claims, cancellationToken).ConfigureAwait(false);
                }
                else if (call.Name == "run_command")
                    await DeferredRefsFork.BeforeExecution(_workspaceRoot, cancellationToken).ConfigureAwait(false);
                else if (call.Name is "read_file" or "list_dir" or "glob_files" or "grep_search")
                {
                    var accessTargets = new List<string>();
                    using (var args = JsonDocument.Parse(call.ArgumentsJson))
                    {
                        void AddTarget(string raw)
                        {
                            var normalized = call.Name == "read_file" &&
                                             !File.Exists(Path.IsPathRooted(raw) ? raw : Path.Combine(_workspaceRoot, raw))
                                ? SplitReadSelector(raw).Item1
                                : raw;
                            accessTargets.Add(normalized);
                        }

                        if (ToolJsonArgs.ReadOptionalString(args.RootElement, "path", "file_path")?.Trim() is { Length: > 0 } raw)
                            AddTarget(raw);

                        if (call.Name is "read_file" or "list_dir" && args.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var arrProp in (ReadOnlySpan<string>)["files", "paths"])
                            {
                                if (!args.RootElement.TryGetProperty(arrProp, out var arr) || arr.ValueKind != JsonValueKind.Array)
                                    continue;
                                foreach (var item in arr.EnumerateArray())
                                {
                                    if (item.ValueKind == JsonValueKind.String && item.GetString()?.Trim() is { Length: > 0 } s)
                                        AddTarget(s);
                                    else if (item.ValueKind == JsonValueKind.Object &&
                                             ToolJsonArgs.ReadOptionalString(item, "path", "file_path")?.Trim() is { Length: > 0 } o)
                                        AddTarget(o);
                                }
                            }
                        }
                    }

                    if (accessTargets.Count == 0)
                        await DeferredRefsFork.BeforeAccess(_workspaceRoot, null, cancellationToken).ConfigureAwait(false);
                    else
                    {
                        foreach (var accessTarget in accessTargets)
                            await DeferredRefsFork.BeforeAccess(_workspaceRoot, accessTarget, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
#endif
            var result = Registry.Value.TryGetValue(call.Name, out var primitive)
                ? await primitive.Execute(this, call, cancellationToken).ConfigureAwait(false)
                : new PureToolResult(call.Id, false, $"未知工具：'{call.Name}'。");
            HostExecutionAudit?.Invoke(call, result.Success ? "completed" : "failed", null);
            return result;
        }
        catch (OperationCanceledException)
        {
            HostExecutionAudit?.Invoke(call, Describe(call.Name).ChangesWorkspace ? "effects-unknown" : "cancelled", null);
            throw;
        }
        catch (Exception ex)
        {
            HostExecutionAudit?.Invoke(call, Describe(call.Name).ChangesWorkspace ? "effects-unknown" : "failed", null);
            using var errorSpan = PerfTracer.Step("tool.error", "tool", call.Name);
            errorSpan.Fail(ex.GetType().Name);
            return new PureToolResult(call.Id, false, $"工具执行异常：{ex.Message}");
        }
    }

    /// <summary>For host capabilities that require a real workspace, cross the very same barrier
    /// as run_command. Idempotent on ordinary and already materialized views.</summary>
    public async Task EnsureExecutionRootAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (LogicalLeaseFactory != null && !_ordinaryFiles)
            await DispatchLogicalAsync(null, ct).ConfigureAwait(false);
        if (!Directory.Exists(_workspaceRoot)) throw new DirectoryNotFoundException("成员工作目录不可用。");
    }

    private async Task<PureToolResult?> DispatchLogicalAsync(PureToolCall? call, CancellationToken ct)
    {
        // A trusted batch already holds the exclusive lease for its entire lifetime, including ACKs.
        // Binding is to this exact invocation, never to a model-controlled argument or a path alone.
        if (call != null && WorkspacePowerShellBatch.OwnsExecution(call, _workspaceRoot)) return null;
        await _logicalGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_ordinaryFiles) return null;
            using var lease = LogicalLeaseFactory!();
            if (!WorkspaceFiles.Comparer.Equals(lease.Root, _workspaceRoot))
                throw new IOException("成员租约与当前受管工作区不匹配。");
#if FUFUREFS_LOGICAL
            if (lease.IsLogical && call != null && call.Name != "run_command" &&
                await TryLogicalAsync(lease, call, ct).ConfigureAwait(false) is { } result) return result;
#endif
            // No alternative tree or empty placeholder. Unsupported input (media, encoding, etc.) and
            // external commands cross the same irreversible materialization barrier before dispatch.
            string ready = await lease.GetExecutionRootAsync(ct).ConfigureAwait(false);
            if (!WorkspaceFiles.Comparer.Equals(ready, _workspaceRoot) || !Directory.Exists(ready))
                throw new IOException("执行目录未就绪或已更换。");
            _ordinaryFiles = true;
            return null;
        }
        finally { _logicalGate.Release(); }
    }

    /// <summary>
    /// 可写工具路径解析：极客模式下普通会话允许写入/编辑工作区外的显式路径（与 <see cref="RunCommand"/> 对齐），
    /// 但仍受安全策略（受管工作树边界、内核私有数据目录底线、文件规则与写入隔离）约束。
    /// </summary>
    private string? ResolveWritablePath(string relativeOrAbsolute, out string error)
    {
        var resolved = ResolveReadablePath(relativeOrAbsolute, _workspaceRoot, out error);
        if (resolved is null) return null;

        // 若绑定了受管工作树边界，即使未外包 SecurityToolDispatcher 也维持工作树内约束。
        if (SecurityEvaluator?.ManagedWorkspaceRoot is not null &&
            (!IsWithinWorkspace(resolved) || !IsWithinWorkspace(ResolveRealPath(resolved))))
        {
            error = $"访问被拒绝：路径 '{relativeOrAbsolute}' 超出受管工作区范围。";
            return null;
        }

        if (SecurityEvaluator?.FileAction(resolved, "write") == Security.SecurityAction.Deny)
        {
            error = $"访问被拒绝：{SecurityEvaluator.DescribeFileDenial(resolved, "write")}";
            return null;
        }

        return resolved;
    }

    /// <summary>
    /// 只读工具的解析：允许工作区外的绝对路径。
    ///
    /// 工作区限制读取不是有效安全边界——run_command 里的 shell 从来不受它约束，
    /// 硬拒只会白烧一轮并把模型教成"被拒就换工具绕"（Codex 同样允许读工作区外，
    /// 锁的是写；Claude Code 明确不把自己当安全边界）；敏感路径与受管边界由安全策略统一裁决。
    /// </summary>
    private static string? ResolveReadablePath(string relativeOrAbsolute, string workspaceRoot, out string error) =>
        ResolveReadablePath(relativeOrAbsolute, workspaceRoot, out _, out error);

    private static string? ResolveReadablePath(string relativeOrAbsolute, string workspaceRoot,
        out bool wasTransformed, out string error) =>
        KernelPathResolver.TryResolvePath(relativeOrAbsolute, workspaceRoot, out var resolved, out wasTransformed, out error)
            ? resolved
            : null;

    private bool IsWithinWorkspace(string path) =>
        path.Equals(_workspaceRoot, PathComparison) ||
        path.StartsWith(_workspacePrefix, PathComparison);

    /// <summary>
    /// 逐级解析符号链接/目录联接。只解析叶子或最近的已存在祖先前不够：
    /// 工作区内若存在 link -&gt; C:\outside，已存在的 link\victim.txt 会绕过检查。
    /// </summary>
    internal static string ResolveRealPath(string path) => KernelPathResolver.ResolveRealPath(path);
}
