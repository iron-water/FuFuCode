using FuFuCode.Core;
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
        var js = await TeamSchedule.PlanAsync(new("js", """
            if (input.includes('private prompt')) throw new Error('prompt exposed');
            return {order: args.tasks.map(t => t.index).reverse(), maxRunning: args.running+2};
            """), tasks, 1, default);
        checks.Check(js.Order is [1, 0] && js.MaxRunning == 3, "JS policy sees the admitted batch metadata and controls order and ceiling");
        var lua = await TeamSchedule.PlanAsync(new("lua", "return '{\"maxRunning\":2}'"), tasks, 0, default);
        checks.Equal(2, lua.MaxRunning, "Lua uses the same admission contract");
        foreach (var source in new[] { "return {order:[0,0]};", "return {order:[0]};", "return {grant:true};", "return {maxRunning:0};", "return {maxRunning:'2'};", "emit('x','{}');" })
            await checks.ThrowsAsync<InvalidOperationException>(() => TeamSchedule.PlanAsync(new("js", source), tasks, 0, default), "invalid policy cannot add grants or modify a batch: " + source);
        await SettlementPoliciesAsync(checks);
    }

    private static async Task SettlementPoliciesAsync(Checks checks)
    {
        var owner = new TeamMember("root", "private name", "private goal", "idle", null, "none");
        var member = new TeamMember("child", "private name", "private task", "idle", owner.Id, "fork",
            Result: "private result", Tokens: 17, Project: "private path", ForkKey: "private key",
            OutputSchema: "private schema", OutputWarning: "private warning", SettledThrough: 9);
        var team = new TeamSnapshot("test", "private team goal", default, [owner, member], [new(owner.Id, member.Id, "operator")],
            [new("report", member.Id, owner.Id, "private report", "result", default)],
            [new("entry", member.Id, default, "private title", "private body")], new(0,0,0,0,0,0,0,0,0), "private criteria");
        var admission = new TeamScheduleSettings("js", "return {};");
        checks.Check(await TeamSchedule.ReviewAsync(admission, team, default) == null &&
            !await TeamSchedule.WakeAsync(admission, team, member, default), "admission-only settings leave review and wake disabled");

        var js = new TeamScheduleSettings("js", CompletionSource: """
            if (input.includes('private') || service('host') != null) throw new Error('private data exposed');
            const m = args.members[1];
            m.state = 'running';
            return {done: !m.hasOutputWarning, reason: args.hasDoneWhen && args.boardCount === 1 ? 'review' : 'missing metadata'};
            """, WakeSource: """
            if (input.includes('private') || service('host') != null) throw new Error('private data exposed');
            return {delivery: args.member.hasResult && args.operator.isRoot ? 'followup' : 'passive'};
            """);
        checks.Equal(new TeamSchedule(), await TeamSchedule.PlanAsync(js, [], 0, default), "review and wake do not require an admission script");
        checks.Check(await TeamSchedule.ReviewAsync(js, team, default) is { Done: false, Reason: "review" } &&
            team.Members[1].State == "idle", "JS reviews metadata only; editing the script copy cannot reopen a settled member");
        checks.Check(await TeamSchedule.WakeAsync(js, team, member, default), "JS can request an upward followup without seeing the report");
        var lua = new TeamScheduleSettings("lua",
            CompletionSource: "return {done = args.members[2].tokens == 17 and args.members[2].hasResult and service('host') == 'null'}",
            WakeSource: "return {delivery = args.operator.isRoot and args.member.hasOutputWarning and 'passive' or 'followup'}");
        checks.Check(await TeamSchedule.ReviewAsync(lua, team, default) is { Done: true, Reason: null }, "Lua accepts a boolean review without a reason");
        checks.Check(!await TeamSchedule.WakeAsync(lua, team, member, default), "Lua can retain passive delivery");
        await checks.ThrowsAsync<OperationCanceledException>(() => TeamSchedule.ReviewAsync(js, team, new(true)), "review preserves cancellation");
        await checks.ThrowsAsync<OperationCanceledException>(() => TeamSchedule.WakeAsync(lua, team, member, new(true)), "wake preserves cancellation");

        foreach (var language in new[] { "js", "lua" })
        {
            foreach (var source in new[]
            {
                "return '{}'", "return '{\"done\":\"true\"}'", "return '{\"done\":true,\"done\":false}'",
                "return '{\"done\":false,\"reason\":42}'", "return '{\"done\":true,\"grant\":true}'",
                "emit('x','{}'); return '{\"done\":true}'"
            })
                await checks.ThrowsAsync<InvalidOperationException>(() => TeamSchedule.ReviewAsync(new(language, CompletionSource: source), team, default),
                    $"{language} rejects malformed or privileged review: {source}");
            foreach (var source in new[]
            {
                "return '{}'", "return '{\"delivery\":\"steer\"}'", "return '{\"delivery\":\"followup\",\"to\":\"peer\"}'",
                "return '{\"delivery\":\"passive\",\"body\":\"replacement\"}'", "emit('x','{}'); return '{\"delivery\":\"followup\"}'"
            })
                await checks.ThrowsAsync<InvalidOperationException>(() => TeamSchedule.WakeAsync(new(language, WakeSource: source), team, member, default),
                    $"{language} rejects forged wake authority or content: {source}");
        }

        var alwaysWake = new TeamScheduleSettings("js", WakeSource: "return {delivery:'followup'};");
        foreach (var child in new[] { member with { IsScribe = true }, member with { State = "canceled" }, member with { State = "running" },
            member with { OperatorId = member.Id }, member with { OperatorId = null }, member with { OperatorId = "absent" } })
            checks.Check(!await TeamSchedule.WakeAsync(alwaysWake, team with { Members = [owner, child] }, child, default),
                "only a settled ordinary child can wake its real operator");
        checks.Check(!await TeamSchedule.WakeAsync(alwaysWake, team, member with { Id = "outsider" }, default),
            "a fabricated caller cannot wake the real operator");
        foreach (var parent in new[] { owner with { State = "canceled" }, owner with { State = "running" }, owner with { State = "suspended" },
            owner with { WaitCall = "wait" }, owner with { WaitingFor = "human" }, owner with { OperatorId = member.Id } })
            checks.Check(!await TeamSchedule.WakeAsync(alwaysWake, team with { Members = [parent, member] }, member, default),
                "a wake policy cannot override stop, suspension, wait or a reverse dependency");
        foreach (var delivery in new[] { "ask", "approval" })
        {
            var blocked = team with { Inbox = [new("call", owner.Id, "human", "private question", delivery, default)] };
            checks.Check(!await TeamSchedule.WakeAsync(alwaysWake, blocked, member, default), "followup cannot bypass pending " + delivery);
        }

        CheckSettings(checks, admission, js, alwaysWake, lua with { WakeSource = null });
    }

    private static void CheckSettings(Checks checks, params TeamScheduleSettings[] policies)
    {
        var root = Fixture.NewRoot("sched");
        try
        {
            var layout = new AppDataLayout(root);
            var store = new AppSettingsStore(layout);
            foreach (var policy in policies)
            {
                store.Update(s => s with { TeamSchedule = policy });
                checks.Equal(policy, new AppSettingsStore(layout).Current.TeamSchedule, "independent scheduling scripts round-trip through settings");
            }
            TeamScheduleSettings[] invalid = [new("js"), new("csharp", WakeSource: "return {};"),
                new("js", "return {};", CompletionSource: " "), new("lua", WakeSource: "")];
            foreach (var policy in invalid)
                checks.Throws<ArgumentException>(() => store.Update(s => s with { TeamSchedule = policy }), "reject empty or unsupported scheduling settings");
        }
        finally { Fixture.TryDelete(root); }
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
