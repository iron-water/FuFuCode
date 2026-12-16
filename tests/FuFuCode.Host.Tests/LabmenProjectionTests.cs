using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

internal static class LabmenProjectionTests
{
    internal static void Run()
    {
        var checks = new Checks();
        var now = DateTimeOffset.UnixEpoch;
        var root = new TeamMember("root", "operator", "", "suspended", null, "shared_rw", WaitCall: "all");
        var branch = new TeamMember("a", "branch", "", "running", "root", "shared_rw");
        var other = branch with { Id = "b", State = "idle" };
        var deep = branch with { Id = "deep", OperatorId = "a", State = "failed" };
        var worker = deep with { Id = "worker", State = "running" };
        var team = new TeamSnapshot("team", "goal", now, [worker, root, branch, other, deep],
            [new("root", "a", "operator"), new("a", "worker", "operator"), new("b", "worker", "peer"),
             new("b", "a", "introduction", now)], [], [], new(0,0,0,0,0,0,0,0,0));
        var folded = TeamTopology.Project(team, at: now);
        checks.Check(folded.Nodes.Length == 3 && folded.Nodes.Single(n => n.Member.Id == "a") is
            { Collapsed: true, Descendants: 2, ActiveDescendants: 1, AttentionDescendants: 1 }, "a folded subtree retains its exceptions");
        checks.Check(folded.Edges.Count(e => e.Kind == "operator") == 2 &&
            folded.Edges.Single(e => e.Kind == "wait") is { From: "root", To: "a" } &&
            folded.Edges.Single(e => e.Kind == "peer") is { From: "b", To: "a" } &&
            !folded.Edges.Any(e => e.Kind == "introduction" || e.From == e.To), "wait-all, proxy links and expired edges");
        var alerted = TeamTopology.Project(team with { Inbox = [
            new("fact", "host", "human", "two writers", "conflict_interrupted", now, Refs: ["root", "worker", "b"]),
            new("check", "host", "human", "review", "publish_check", now, Refs: ["branch", "head", "draft", "a"])] });
        checks.Check(alerted.Nodes.Single(n => n.Member.Id == "a") is { NeedsAttention: true, AttentionDescendants: 2 } &&
            alerted.Nodes.Single(n => n.Member.Id == "b").NeedsAttention && !alerted.Nodes.Single(n => n.Member.Id == "root").NeedsAttention,
            "host alerts identify the actual members, not a path, human or branch label");
        var focused = TeamTopology.Project(team, focusId: "deep");
        checks.Check(focused.Nodes.Length == 5 && focused.Nodes.Single(n => n.Member.Id == "deep").Symbol == "✕" &&
            focused.Nodes.DistinctBy(n => (n.Column, n.Row)).Count() == 5, "notification target reveals its ancestors without overlapping nodes");
        var cyclic = team with { Members = [branch with { OperatorId = "deep" }, deep] };
        checks.Equal(2, TeamTopology.Project(cyclic, focusId: "deep").Nodes.Length, "historical cycle does not loop");
        const int depth = 4096;
        var chain = team with { Members = Enumerable.Range(0, depth).Select(i => branch with
            { Id = i.ToString(), OperatorId = i == 0 ? null : (i - 1).ToString() }).ToArray(), Edges = [] };
        checks.Equal(depth - 1, TeamTopology.Project(chain, focusId: (depth - 1).ToString()).Nodes.Last().Column,
            "a deep team can be followed without recursive layout");

        var peer = new TeamNotice("peer", "a", "root", "ask operator", "ask", now);
        TeamNotice[] history = [
            new("report", "a", "root", "done", "result", now),
            new("cycle", "host", "a", "rejected", "deadlock", now),
            new("collision", "host", "human", "same path", "conflict", now),
            new("interrupted", "host", "human", "watch ended", "conflict_interrupted", now),
            new("review", "host", "human", "summary", "review", now),
            new("message", "a", "human", "progress", "send", now)];
        TeamNotice[] requests = [
            new("question", "a", "human", "choose", "ask", now),
            new("approval", "b", "human", "approve", "approval", now),
            new("check", "host", "human", "verify", "publish_check", now, Refs: ["branch", "base", "draft", "a"])];
        checks.Check(!TeamPresentation.InInbox(peer) && history.All(TeamPresentation.InInbox) && requests.All(TeamPresentation.InInbox),
            "include operator reports and host alerts, not member-to-member questions");
        checks.Check(!TeamPresentation.NeedsAction(peer) && !history.Any(TeamPresentation.NeedsAction) && requests.All(TeamPresentation.NeedsAction),
            "only open human requests prompt on the first snapshot");
        checks.Equal("待人工处理", TeamPresentation.State(team with { Inbox = requests }), "human requests remain visible alongside running members");
        checks.Equal("运行中", TeamPresentation.State(team with { Inbox = history }), "historical alerts are not pending questions");
        checks.Equal("已挂起", TeamPresentation.State(team with { Members = [root, other] }), "a wait-all suspends the team");
        checks.Equal("有成员失败", TeamPresentation.State(team with { Members = [deep, other] }), "a failed member is not idle");
        checks.Equal("空闲", TeamPresentation.State(team with { Members = [other] }), "idle members can receive new work");
        checks.Equal("已结束", TeamPresentation.State(team with { Members = [other with { State = "ended" }] }), "all members ended");

        var legacy = branch with { Goal = "original task", Result = "old answer" };
        checks.Equal("运行中", TeamPresentation.Activity(legacy), "do not invent current work from an old goal or result");
        checks.Equal("执行工具", TeamPresentation.Activity(legacy with { Activity = "执行工具" }), "prefer the live display label");
        checks.Equal("等待下属", TeamPresentation.Activity(root), "wait-all without live activity");
        checks.Equal("等待人工答复", TeamPresentation.Activity(root with { WaitingFor = "human" }), "human wait without live activity");
        checks.Equal("等待成员", TeamPresentation.Activity(root with { WaitingFor = "a" }), "a member wait is not a human request");
        checks.Equal("空闲", TeamPresentation.Activity(other with { Result = "old answer" }), "old results are not current activity");
        checks.Check(new[] { "auto", "finish", "suspend", "cancel" }.Select(TeamPresentation.Lifetime)
            .SequenceEqual(["自动", "后台运行至完成", "挂起", "取消"]), "human-readable last-window policies");

        var policy = new AgentPermissions { Dispatch = new() { AllowedModels = ["local-*"], DefaultEffort = "high" } };
        var selection = TeamRuntime.SelectMemberModel(policy, new("review", Model: "local-fast", Effort: "highest"), null, null, "local-default", "low");
        checks.Check(selection is ("local-fast", "max"), "task-specific model and normalized effort");
        checks.Throws<UnauthorizedAccessException>(() => TeamRuntime.SelectMemberModel(policy, new("review", Model: "other"), null, null, "local-default", "low"),
            "an explicit model outside the allowlist cannot silently fall back");
        checks.Throws<UnauthorizedAccessException>(() => TeamRuntime.SelectMemberModel(policy, new("review", Model: "local-b"), "local-a", null, "local-default", "low"),
            "a task cannot change its template's model");
        checks.Throws<UnauthorizedAccessException>(() => TeamRuntime.SelectMemberModel(policy with { Locks = new(AgentPolicyField.DefaultEffort) },
            new("review", Effort: "low"), null, null, "local-default", "low"), "locked effort applies at issuance");

        var log = new KernelEventLog();
        void Assistant(long? total) => log.Append(new("message", Message: new(PureAgentRole.Assistant, "answer", Usage: new(TotalTokens: total))));
        Assistant(800);
        var joined = other with { UsageThrough = log.Count };
        Assistant(12);
        log.Append(new("generation") { View = [new(PureAgentRole.Assistant, "answer", Usage: new(TotalTokens: 12))] });
        Assistant(null);
        var through = log.Count;
        Assistant(17);
        var charged = TeamRuntime.ChargeUsage(joined, log.Read(), through);
        checks.Check(charged is { Tokens: 12, UnknownTokenMessages: 1 } && charged.TokenDisplay.StartsWith('≥'),
            "exclude old history, duplicate views and future turns; report a known subtotal");
        checks.Equal(charged, TeamRuntime.ChargeUsage(charged, log.Read(), through), "duplicate settlement is free");
        checks.Equal(29L, TeamRuntime.ChargeUsage(charged, log.Read(), log.Count).Tokens, "next turn adds only new usage");
        checks.Check((team.Bill with { UnknownTokenMessages = 1, Publications = 1 }).TokensPerPublication == null,
            "partial usage cannot determine unit cost");
        var idle = team with { Members = [other] };
        checks.Check(!TeamRuntime.SameSettlement(idle, idle with { Members = [other with { SettledThrough = 4 }] }),
            "a slow review cannot describe a newer settlement");
        checks.Check(!TeamRuntime.SameSettlement(idle, idle with { Board = [new("a", "human", now, "new input", null)] }) &&
            !TeamRuntime.SameSettlement(idle, idle with { Bill = idle.Bill with { Conflicts = 1 } }),
            "a late review cannot describe stale board or conflict metadata");
    }

    internal static async Task MemberEffortAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Model.ModelsJsonOverride = """
            {"data":[{"id":"main-chat-model","reasoning_levels":["low","max"]},
                     {"id":"plain-chat-model","reasoning_levels":["low","high"]}]}
            """;
        var checks = new Checks();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        await using var client = await fixture.ConnectAsync("labmen-explicit-effort");
        var root = await fixture.CreateSessionAsync(client);
        var hub = fixture.Runtime.Hub;
        var metadata = hub.Manager.Metadata;
        var project = metadata.GetSession(root.Id).ProjectId;
        var valid = new TeamTask("review", "reviewer", "none", Model: "main-chat-model", Effort: "highest");
        await checks.ThrowsAsync<HostRequestException>(() => client.TeamAsync(new("summon", MemberId: root.Id,
            Tasks: [valid, valid with { Model = "plain-chat-model" }]), token),
            "the second model does not support max; do not silently use its default");
        checks.Check(hub.Teams.List().Length == 0 && fixture.Model.StreamingRequests == 0 &&
            metadata.ListSessions(project).Single().Id == root.Id, "no rejected batch member runs or remains in history");
        var team = (await client.TeamAsync(new("summon", MemberId: root.Id, Tasks: [valid]), token)).Teams.Single();
        var worker = team.Members.Single(m => m.OperatorId == root.Id);
        await client.TeamAsync(new("wait", team.Id, worker.Id), token);
        var (session, pin) = await hub.AcquireAsync(worker.Id, token);
        using (pin) checks.Check(session.State is { Model: "main-chat-model", ThinkingLevel: "max" },
            "the selected member uses its explicitly requested normalized level");
    }

    internal static async Task SettlementAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        var checks = new Checks();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        string id;
        TeamBill before;
        await using (var client = await fixture.ConnectAsync("labmen-result-policy"))
        {
            var root = await fixture.CreateSessionAsync(client);
            fixture.Runtime.Hub.Manager.Settings.Update(s => s with { TeamSchedule = new("js",
                CompletionSource: "return {done:false,reason:'inspect outputs'};",
                WakeSource: "return {delivery:args.member.hasResult ? 'followup' : 'passive'};") });
            var team = (await client.TeamAsync(new("summon", MemberId: root.Id, Goal: "review", DoneWhen: "human checks outputs",
                Tasks: [new("summarize", "worker", "none")]), token)).Teams.Single();
            id = team.Id;
            do
            {
                await Task.Delay(15, token);
                team = fixture.Runtime.Hub.Teams.List().Single();
            } while (team.Bill.CompletionMet == null);
            checks.Check(team.Bill.CompletionMet == false && team.Members.All(m => m.State == "idle") &&
                team.Inbox.Single(n => n.Delivery == "review").Body.Contains("inspect outputs"), "negative review is advisory only");
            checks.Check(team.Members.Single(m => m.Id == root.Id).SettledThrough > 0 && fixture.Model.StreamingRequests == 2,
                "one upward report wakes the direct operator once");
            before = team.Bill;
        }
        await fixture.RestartAsync();
        await using var reopened = await fixture.ConnectAsync("labmen-review-replay");
        var after = (await reopened.TeamAsync(new("bill", id), token)).Teams.Single();
        checks.Check(after.Bill.CompletionMet == false && before.Tokens == after.Bill.Tokens &&
            after.Inbox.Count(n => n.Delivery == "review") == 1, "review and bill replay without another model turn");
    }
}
