using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App.Tests;

internal static class LabmenTests
{
    internal static void Run(Checks checks)
    {
        var now = DateTimeOffset.UtcNow;
        TeamMember root = new("root", "operator", "build", "running", null, "shared_rw");
        TeamMember child = new("child", "parser", "parse", "suspended", root.Id, "shared_ro");
        TeamSnapshot snapshot = new("one", "test", now, [root, child], [new(root.Id, child.Id, "summon")],
            [new("question", child.Id, "human", "Proceed?", "ask", now)], [], new(2, 3, 1.5, 123, 1, 1, 0, 0, 1));
        var commands = new List<TeamCommand>();
        string? opened = null;
        var view = new LabmenView((command, _) =>
        {
            commands.Add(command);
            return Task.FromResult(new TeamResult([snapshot]));
        }, () => root.Id, id => { opened = id; return Task.CompletedTask; }, () => Task.CompletedTask);
        view.RefreshAsync().GetAwaiter().GetResult();
        IEnumerable<T> Find<T>() => view.GetLogicalDescendants().OfType<T>();
        void Click(string text) => Find<Button>().Single(b => (b.Content as TextBlock)?.Text == text || Equals(b.Content, text))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        checks.Equal(1, Find<Line>().Count(), "Labmen displays connection");
        Click("◌ parser");
        Click("跟随");
        checks.Equal(child.Id, opened, "Labmen follows member session");
        Find<TextBox>().Single(t => t.PlaceholderText == "给选中的成员发消息").Text = "check";
        Click("插话");
        checks.Check(commands[^2] is { Action: "steer", TeamId: "one", MemberId: "child", Body: "check" }, "Labmen steers selected member");
        Find<TextBox>().Single(t => t.PlaceholderText == "在此答复").Text = "yes";
        Click("回复");
        checks.Check(commands[^2] is { Action: "reply", InReplyTo: "question", Body: "yes" }, "Labmen correlates reply");
        Find<TextBox>().Single(t => t.PlaceholderText?.Contains("调集") == true).Text = "verify";
        Click("调集");
        checks.Check(commands[^2] is { Action: "summon", MemberId: "root", Goal: "verify" }, "Labmen summons from current session");
        var points = LabmenView.Positions([child, root, child with { Id = "peer" }]);
        checks.Check(points["root"].X < points["child"].X && points["peer"].Y != points["child"].Y, "Labmen topology respects depth and sibling rows");
    }
}
