using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

internal static class TeamRoutingTests
{
    public static async Task SchedulingAsync()
    {
        var checks = new Checks();
        TeamTask[] tasks = [new("data", "a"), new("private prompt", "b")];
        var js = await TeamSchedule.PlanAsync(new("js", "return {order: args.tasks.map(t => t.index).reverse(), maxRunning: args.running+2};"), tasks, 1, default);
        checks.Check(js.Order is [1, 0] && js.MaxRunning == 3, "JS policy sees the admitted batch metadata and controls order and ceiling");
        var lua = await TeamSchedule.PlanAsync(new("lua", "return '{\"maxRunning\":2}'"), tasks, 0, default);
        checks.Equal(2, lua.MaxRunning, "Lua uses the same admission contract");
        foreach (var source in new[] { "return {order:[0,0]};", "return {order:[0]};", "return {grant:true};", "return {maxRunning:0};", "emit('x','{}');" })
            await checks.ThrowsAsync<InvalidOperationException>(() => TeamSchedule.PlanAsync(new("js", source), tasks, 0, default), "invalid policy cannot add grants or modify a batch: " + source);
    }

    public static void Run()
    {
        var checks = new Checks();
        TeamMember Make(string id, string? parent, string? waitsFor = null, bool waitAll = false, bool peer = false) =>
            new(id, id, "goal", waitsFor != null || waitAll ? "suspended" : "running", parent, "none",
                WaitingFor: waitsFor, WaitCall: waitsFor != null || waitAll ? "call" : null,
                Identity: new(id, "routing") { Permissions = new() { Edges = peer ? AgentEdges.All : AgentEdges.Operator } });
        var root = Make("root", null, waitAll: true);
        var a = Make("a", "root", "b");
        var b = Make("b", "root", "human");
        var c = Make("c", "root", "b");
        var team = new TeamSnapshot("routing", "goal", default, [root, a, b, c], [new("a", "b", "introduction")], [], [], new(0,0,0,0,0,0,0,0,0));
        checks.Check(TeamRuntime.WouldDeadlock(team, "b", ["root"]), "ask back to an operator waiting for every child creates a cycle");
        checks.Check(TeamRuntime.WouldDeadlock(team, "b", ["a"]), "wait detects an explicit reverse dependency");
        checks.Check(!TeamRuntime.WouldDeadlock(team, "outside", ["a", "c"]), "two paths to a common prerequisite are not a cycle");
        checks.Check(!TeamRuntime.WouldDeadlock(team, "a", ["human"]), "human wait is a leaf");
        checks.Check(TeamRuntime.WithPeerEdges(team).Edges.Length == 1, "peer edges default off");
        var both = TeamRuntime.WithPeerEdges(team with { Members = [root, Make("a", "root", peer: true), Make("b", "root", peer: true), c] });
        checks.Check(both.Edges.Count(e => e.Kind == "peer") == 1, "only opted-in siblings can communicate as peers");
        var revoked = TeamRuntime.WithPeerEdges(both with { Members = [root, both.Members[1], b, c] });
        checks.Check(revoked.Edges is [{ Kind: "introduction" }], "revocation removes peer authority but retains an independent introduction");
    }
}
