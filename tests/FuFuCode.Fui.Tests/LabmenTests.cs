using FuFuCode.Core.Hosting;
using FuFuCode.Fui;

namespace FuFuCode.Fui.Tests;

internal static class LabmenTests
{
    internal static void Run()
    {
        var now = DateTimeOffset.UnixEpoch;
        var team = new TeamSnapshot("first", "评审", now,
            [new("aa", "operator", "review", "running", null, "shared_rw"),
             new("bb", "parser", "parse", "waiting", "aa", "shared_ro", WaitingFor: "aa")],
            [new("aa", "bb", "summon")], [new("q", "bb", "human", "选择分支？\n\u001b[2J", "ask", now)], [],
            new(5, 7, 1.4, 80, 3, 1, 0, 0, 2));
        var view = new LabmenView([team, team with { Id = "second" }]).Move(1);
        Check(view.Member?.Id == "bb" && view.Move(1, teams: true).Team?.Id == "second", "Navigate by stable IDs");
        var frame = view.Render(110, 22);
        var text = string.Join("\n", frame.Rows.Select(r => r.Text));
        Check(text.Contains("──▶") && text.Contains("parser") && text.Contains("等待 → operator"), "Operator edge and wait");
        Check(text.Contains("收件箱") && !text.Contains('\u001b'), "Sanitize host output");
        var target = frame.Mouse!.LabmenHits!.First(h => h.Action == "notice:q");
        var hit = MouseInput.HitTest(frame.Mouse, new(0, target.Start, target.Row, false, MouseWheel.None, false, true));
        Check(hit.Action == "notice:q", "Mouse selection preserves message id");
        foreach (var width in new[] { 1, 12, 40, 80, 120 })
        {
            var inbox = (view with { Inbox = true }).Render(width, 12);
            Check(inbox.Rows.All(r => TerminalText.Width(r.Text) < width), "Leave the terminal wrap cell unused");
            if (width == 40) Check(inbox.Rows.Any(r => r.Text.Contains("选择分支")), "Narrow inbox");
        }
        var layout = new TerminalLayout();
        var approval = new TuiView("p", "s", "m", "", [], "", 0, 0, "approve?", Labmen: view);
        Check(layout.Arrange(approval, 100, 24).Mouse?.LabmenHits == null, "Approval takes precedence");
        Check(layout.Arrange(approval with { Approval = null }, 100, 24).Mouse?.LabmenHits?.Length > 0, "Topology layout");
        Check(new LabmenView([]).Render(70, 12).Rows.Any(r => r.Text.Contains("暂无团队")), "Empty state");

        var forkTeam = new TeamSnapshot("fk", "发布分叉", now,
            [new("op", "root", "", "idle", null, "shared_rw"), new("fw", "worker", "", "idle", "op", "fork")],
            [], [new("res", "fw", "op", "report-done", "result", now)], [],
            new(1, 1, 1, 10, 1, 0, 0, 0, 0));
        var forkFooter = string.Join("\n", new LabmenView([forkTeam], "fk", "fw").Render(110, 22).Rows.Select(r => r.Text));
        Check(forkFooter.Contains("[P 发布]"), "Fork member exposes publish action in topology footer");
        var resultInboxFooter = string.Join("\n", new LabmenView([forkTeam], "fk", "fw", "res", Inbox: true).Render(110, 22).Rows.Select(r => r.Text));
        Check(!resultInboxFooter.Contains("[Enter 回复提问]"), "Non-ask result notice hides reply prompt in inbox footer");
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }
}
