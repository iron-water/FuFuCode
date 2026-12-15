using FuFuCode.Core.Backend;

namespace FuFuCode.Fumo.Tests;

/// <summary>Case 10: each member owns a complete session. Revocation, admission and draining use the normal session lifetime.</summary>
internal static class Case10ShutdownTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = TestTemp.Create("10");
        try
        {
            var member = new AgentIdentity("root").Delegate("member", "t", "default");
            var enabled = true;
            var recording = new RecordingDispatcher();
            var team = new Capability(CapabilityDescriptor.Meta(new("team", "team", "{}"), ToolEffect.Session),
                recording.DispatchAsync);
            var host = new KernelHost("member", root)
            {
                Agent = member,
                LabmenCapabilities = () => enabled ? [team] : [],
            };
            var bus = new CapabilityBus(host.GetLabmenCapabilities, host);
            var model = new DrainingModel();
            var engine = new PureCSharpAgentEngine(bus, model) { Host = host, Bus = bus };
            var session = new NativeCSharpChatSession(engine, "member", "offline", ownedResource: model);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                var list = new PureToolCall("list", "team", """{"action":"list"}""");
                checks.Check(session.DeclaredTools.Any(d => d.Name == "team") && (await bus.DispatchAsync(list)).Success,
                    "host-signed team schema and route are both live before revocation");
                enabled = false;
                checks.Check(!session.DeclaredTools.Any(d => d.Name == "team") && !(await bus.DispatchAsync(list)).Success &&
                             recording.Calls.Count == 1,
                    "revoked team capability disappears immediately and cannot execute via an old schema");

                var assignment = new KernelInbound("work", "root", "wait for shutdown", InboundAuthority.Operator, InboundDelivery.Wake);
                checks.Check(session.ReceiveInbound(assignment) && session.TryStartInbound(), "idle member accepts operator assignment");
                await model.Started.Task.WaitAsync(timeout.Token);
                using var wait = new CancellationTokenSource();
                var stop = session.StopAsync(wait.Token);
                await model.Cancelling.Task.WaitAsync(timeout.Token);
                checks.Check(!stop.IsCompleted && model.Disposals == 0,
                    "stop cancels the active turn but does not tear down resources before the model exits");
                wait.Cancel();
                await checks.ThrowsAsync<OperationCanceledException>(() => stop,
                    "caller may cancel its drain wait without releasing resources early");

                var shutdown = session.DisposeAsync().AsTask();
                checks.Check(!session.CanSend && !shutdown.IsCompleted && model.Disposals == 0,
                    "shutdown revokes admission immediately and retries the interrupted drain");
                checks.Throws<ObjectDisposedException>(() => session.ReceiveInbound(assignment with { Id = "late" }),
                    "a late wake cannot enter a revoked member session");
                model.Release.TrySetResult();
                await shutdown.WaitAsync(timeout.Token);
                checks.Check(model.Disposals == 1 && !engine.GetState().IsRunning,
                    "shutdown releases the owned model only after its turn has exited");
            }
            finally
            {
                model.Release.TrySetResult();
                await session.DisposeAsync();
            }
            checks.Equal(1, model.Disposals, "repeated session disposal is idempotent");
        }
        finally { TestTemp.Delete(root); }
    }

    private sealed class DrainingModel : IPureModelClient, IDisposable
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelling { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Disposals { get; private set; }

        public async Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            finally
            {
                Cancelling.TrySetResult();
                await Release.Task;
            }
            throw new InvalidOperationException("unreachable");
        }

        public void Dispose() => Disposals++;
    }
}
