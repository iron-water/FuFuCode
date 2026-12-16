using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

internal static class TeamToolsTests
{
    public static void Run()
    {
        var checks = new Checks();
        // Catalog and parsing must work before a team exists, without executing any command.
        var root = new TeamTools(null!, "root", false).Capabilities.Single();
        checks.Equal("team", root.Descriptor.Name, "ordinary sessions expose team alone");
        var capabilities = new TeamTools(null!, "child", true).Capabilities.ToArray();
        checks.Check(capabilities.Select(c => c.Descriptor.Name).SequenceEqual(["team", "msg", "board"]),
            "member collaboration tools");
        foreach (var capability in capabilities)
        {
            var d = capability.Descriptor;
            using var schema = JsonDocument.Parse(d.Definition.ParametersJsonSchema);
            var properties = schema.RootElement.GetProperty("properties");
            if (d.Name == "team")
                checks.Check(!properties.GetProperty("policy").GetProperty("properties").TryGetProperty("transferable", out _),
                    "model schema does not advertise the human-only transfer mask");
            checks.Check(d.Source == ToolSource.Meta && d.Trust == TrustTier.Kernel &&
                d.Suspendable == (d.Name != "board") && !schema.RootElement.GetProperty("additionalProperties").GetBoolean() &&
                !properties.TryGetProperty("from", out _) && !properties.TryGetProperty("authority", out _),
                $"{d.Name} trusted descriptor and closed schema");
        }

        static TeamCommand Parse(string tool, string args) => TeamTools.Parse(new("call-1", tool, args), tool);
        checks.Throws<ArgumentException>(() => Parse("team", """{"action":"post"}"""), "reject action outside tool");
        checks.Throws<ArgumentException>(() => Parse("team", """{"action":"summon","memberId":"other"}"""), "reject operator override");
        checks.Throws<ArgumentException>(() => Parse("team", """{"action":"policy","memberId":"child","policy":{"transferable":"None"}}"""),
            "even narrowing the transfer mask is human-only");
        checks.Throws<ArgumentException>(() => Parse("team", """{"action":"policy","memberId":"child","policy":{"transferable":null,"allowFork":false}}"""),
            "reject a null transfer mask alongside an otherwise valid patch");
        checks.Throws<ArgumentException>(() => Parse("team", """{"action":"policy","memberId":"child","policy":{"restore":"Tools, Transferable"}}"""),
            "restore cannot bypass the human-only transfer mask");
        checks.Throws<ArgumentException>(() => Parse("msg", """{"action":"ask","id":"spoof"}"""), "reject forged call id");
        checks.Throws<ArgumentException>(() => Parse("board", """{"action":"post","from":"human"}"""), "reject forged sender");
        checks.Throws<JsonException>(() => Parse("team", """{"action":"list","action":"summon"}"""), "reject duplicate action");
        checks.Throws<JsonException>(() => Parse("team", """{"action":"summon","tasks":[{"prompt":"x","authority":"human"}]}"""),
            "reject forged task authority");
        checks.Throws<UnauthorizedAccessException>(() => TeamTools.Parse(new("id", "board", "{}"), "msg"), "reject route mismatch");
        var batch = Parse("team", """{"action":"summon","tasks":[{"prompt":"review","workspace":"shared_ro"}]}""");
        checks.Equal("shared_ro", batch.Tasks!.Single().Workspace, "map team tasks");
        var selected = Parse("team", """{"action":"summon","tasks":[{"prompt":"docs","model":"local","effort":"max"}]}""");
        checks.Check(selected.Tasks is [{ Model: "local", Effort: "max" }], "task selection round trips through the model tool");
        checks.Throws<ArgumentException>(() => Parse("team", """{"action":"policy","memberId":"child","policy":{"nonTransferable":{"fields":"Tools"}}}"""),
            "only a human can edit per-field transfer rules");
        var ask = Parse("msg", """{"action":"ask","memberId":"parent","body":"help","blocking":false}""");
        checks.Equal("call-1", ask.Id, "ask uses kernel call id");
        var pending = new TeamResult([], "suspended");
        checks.Check(TeamTools.Render("call-1", ask, pending).Suspension is { Blocking: false }, "nonblocking ask");
        var wait = Parse("team", """{"action":"wait","memberId":"child"}""");
        checks.Check(TeamTools.Render("call-1", wait, pending).Suspension is { Blocking: true }, "blocking wait");
        checks.Check(TeamTools.Render("call-1", wait, new([])).Suspension is null, "finished member requires no suspension");
        var list = Parse("board", """{"action":"list"}""");
        checks.Equal("board_list", list.Action, "board list distinct from team list");
        var now = DateTimeOffset.UtcNow;
        TeamMember child = new("child", "reviewer", "review", "idle", "parent", "shared_ro", "done", Project: "private-root");
        var result = new TeamResult([new("team", "goal", now, [child], [], [], [new("id", "actor", now, "summary", "secret")],
            new(0, 0, 0, 0, 0, 0, 0, 0, 0))]);
        var report = TeamTools.Render("call-1", wait, result).Content;
        checks.Check(report.Contains("done") && !report.Contains("private-root"), "wait omits internal session metadata");
        var text = TeamTools.Render("call-1", list, result).Content;
        checks.Check(text.Contains("summary") && !text.Contains("secret"), "title list does not include entry bodies");

        var teamDesc = capabilities.Single(c => c.Descriptor.Name == "team").Descriptor;
        var msgDesc = capabilities.Single(c => c.Descriptor.Name == "msg").Descriptor;
        var boardDesc = capabilities.Single(c => c.Descriptor.Name == "board").Descriptor;
        checks.Check(
            teamDesc.PlanSafeFor(new("t1", "team", """{"action":"status"}""")) &&
            teamDesc.PlanSafeFor(new("t2", "team", """{"action":"list"}""")) &&
            teamDesc.PlanSafeFor(new("t3", "team", """{"action":"read_result"}""")) &&
            boardDesc.PlanSafeFor(new("b1", "board", """{"action":"list"}""")) &&
            boardDesc.PlanSafeFor(new("b2", "board", """{"action":"read","id":"1"}""")) &&
            !teamDesc.PlanSafeFor(new("t4", "team", """{"action":"summon","goal":"x"}""")) &&
            !teamDesc.PlanSafeFor(new("t5", "team", """{"action":"publish","memberId":"child"}""")) &&
            !teamDesc.PlanSafeFor(new("t6", "team", """{"action":"reply","inReplyTo":"q1","body":"y"}""")) &&
            !msgDesc.PlanSafeFor(new("m1", "msg", """{"action":"ask","memberId":"root","body":"q"}""")) &&
            !boardDesc.PlanSafeFor(new("b3", "board", """{"action":"post","title":"t","body":"b"}""")),
            "PlanSafeFor distinguishes read-only queries from mutating team/msg/board calls");
        checks.Equal("q1", Parse("team", """{"action":"reply","inReplyTo":"q1","body":"ok"}""").InReplyTo, "team allows root reply");
        checks.Equal("child", Parse("team", """{"action":"publish","memberId":"child"}""").MemberId, "team allows publish");
    }
}
