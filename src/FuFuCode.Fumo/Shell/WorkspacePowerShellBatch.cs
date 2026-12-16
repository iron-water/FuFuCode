using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace FuFuCode.Core.Backend;

/// <summary>Runs one trusted, foreground PowerShell batch on a leased Windows workspace.</summary>
public static partial class WorkspacePowerShellBatch
{
    private static readonly AsyncLocal<Invocation?> Current = new();
    private static readonly ConcurrentDictionary<string, byte> Running = new(WorkspaceFiles.Comparer);

    /// <summary>
    /// Submit one complete PowerShell 7 script to the host's normal run_command pipeline. Pass the
    /// lease owner's in-process foreground dispatcher, with blocking approval and no background
    /// handoff. The host must hold the lease exclusively until this task finishes. Each trusted
    /// step must finish all its writers before returning.
    /// </summary>
    /// <remarks>
    /// Steps share process state and a single command deadline. Never combine independent tool calls.
    /// After each successful step the shell waits for checkpoint (one-based step number). The caller
    /// controls capture, publication and verification. Throw to stop without releasing the next step.
    /// Checkpoints must honor the cancellation token. The batch waits for a pending callback
    /// even on timeout. Earlier checkpoints and the caller's directory survive failure.
    /// </remarks>
    /// <returns>Normal command receipt. Only Success with ExitCode == 0 confirms the whole batch.
    /// A nonzero command exit stops the batch without acknowledging the failed step.</returns>
    public static async Task<PureToolResult> RunAsync(WorkspaceBranch.Lease lease,
        Func<PureToolCall, CancellationToken, Task<PureToolResult>> dispatch, IReadOnlyList<string> steps,
        Func<int, CancellationToken, Task> checkpoint, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(dispatch);
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(checkpoint);
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("批次执行需要 Windows Job。");
        var scripts = steps.ToArray();
        if (scripts.Length == 0 || scripts.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("批次需要至少一个步骤，且每步都须包含脚本。", nameof(steps));

        var root = await lease.GetExecutionRootAsync(ct).ConfigureAwait(false);
        if (!Running.TryAdd(root, 0)) throw new InvalidOperationException("该工作区已有批次在执行。");
        try
        {
            var name = "fumo-batch-" + Guid.NewGuid().ToString("N");
            using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
            var call = new PureToolCall(Guid.NewGuid().ToString("N"), "run_command", JsonSerializer.Serialize(new
            {
                shell = "pwsh", cwd = root, command = BuildScript(name, scripts)
            }));
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var finished = new CancellationTokenSource();
            var batch = new Invocation(call, lease, root, pipe, scripts.Length, checkpoint, stop, finished.Token);
            var prior = Current.Value;
            Current.Value = batch;
            PureToolResult result;
            try
            {
                result = await dispatch(call, stop.Token).ConfigureAwait(false);
                if (result.Suspension is not null)
                {
                    // The controller is bound to this lease and cannot be replayed from a tool log.
                    stop.Cancel();
                    return new(call.Id, false, "工作区批次仅支持前台执行及同步审批，不能挂起或移交后台。");
                }
            }
            finally
            {
                Current.Value = prior;
                // Refusal, launch failure and early exit may leave no pipe client. Join both sides
                // before the caller can retire the lease, including when a checkpoint threw.
                finished.Cancel();
                if (batch.Monitor is { } monitor) await monitor.ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            if (result.Success && !result.Cancelled && (result.ExitCode is null or 0) && batch.Completed != scripts.Length)
                return result with { Success = false, Content = $"批次提前结束，已确认 {batch.Completed}/{scripts.Length} 步。\n" + result.Content };
            return result;
        }
        finally { Running.TryRemove(root, out _); }
    }

    // Only the matching in-process invocation can attach a controller. Tool arguments and stdout
    // carry no authority to request a host checkpoint. Use the actual process and command deadline.
    internal static bool OwnsExecution(PureToolCall call, string root) => Current.Value is { } batch &&
        batch.Call == call && WorkspaceFiles.Comparer.Equals(batch.ExecutionRoot, root);

    internal static void OnProcessStarted(PureToolCall call, ICommandProcess process, string cwd, CancellationToken ct)
    {
        if (Current.Value is { } batch && batch.Call == call) batch.Attach(process, cwd, ct);
    }

    private sealed class Invocation(PureToolCall call, WorkspaceBranch.Lease lease, string root,
        NamedPipeServerStream pipe, int count, Func<int, CancellationToken, Task> checkpoint,
        CancellationTokenSource stop, CancellationToken finished)
    {
        internal PureToolCall Call { get; } = call;
        internal string ExecutionRoot => root;
        internal Task? Monitor { get; private set; }
        internal int Completed { get; private set; }

        internal void Attach(ICommandProcess process, string cwd, CancellationToken token)
        {
            if (Monitor != null || process is not IJobProcess || !WorkspaceFiles.Comparer.Equals(root, cwd))
                throw new InvalidOperationException("批次要求在原租约目录内启动一个受控 Windows Job。");
            Monitor = DriveAsync(process.Id, token);
        }

        private async Task DriveAsync(int pid, CancellationToken command)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(command, finished);
            var ct = lifetime.Token;
            try
            {
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var client) || client != pid)
                    throw new IOException("批次控制管道的客户端与启动进程不一致。");
                var signal = new byte[1];
                for (int step = 0; step <= count; step++)
                {
                    // EOF also follows an ordinary nonzero exit. Preserve the dispatcher receipt.
                    if (await pipe.ReadAsync(signal, ct).ConfigureAwait(false) == 0) return;
                    if (signal[0] != (step == 0 ? ReadyByte : StepDoneByte))
                        throw new InvalidDataException("批次控制信号顺序无效。");
                    if (step != 0)
                    {
                        await CheckLeaseAsync(ct).ConfigureAwait(false);
                        await checkpoint(step, ct).ConfigureAwait(false);
                        Completed = step;
                    }
                    // Recheck after a callback too: releasing a lease must not resume the old writer.
                    await CheckLeaseAsync(ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    signal[0] = AckByte;
                    await pipe.WriteAsync(signal, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch
            {
                // Let run_command kill and reap the Job, then propagate the original callback error.
                stop.Cancel();
                throw;
            }
        }

        private async ValueTask CheckLeaseAsync(CancellationToken ct)
        {
            if (!WorkspaceFiles.Comparer.Equals(root, await lease.GetExecutionRootAsync(ct).ConfigureAwait(false)))
                throw new IOException("批次执行期间工作区租约发生变化。");
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);
}
