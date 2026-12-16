using System;
using System.Threading.Tasks;
using FuFuCode.App.Abstractions;
using FuFuCode.App.ViewModels;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App;

/// <summary>无头预览入口（ext/headless-ui）：只在演示会话里填充代表性内容，不触碰真实数据。</summary>
public partial class MainWindow
{
    /// <summary>打开协作拓扑并注入固定的演示团队快照。</summary>
    public async Task PreviewTopologyAsync()
    {
        if (_options.Mode == Integration.AppSessionMode.Real) throw new InvalidOperationException("Preview needs a mock session.");
        await NavigateWorkspaceAsync(AppPage.Topology);
        var now = DateTimeOffset.Now;
        TeamMember root = new("root", "operator", "重构渲染管线", "running", null, "shared_rw", Tokens: 48_210);
        TeamMember parser = new("parser", "parser", "解析增量 Markdown", "running", root.Id, "shared_ro", Tokens: 12_904);
        TeamMember review = new("review", "reviewer", "审查 diff", "suspended", root.Id, "shared_ro", WaitingFor: "human");
        TeamMember tests = new("tests", "tester", "补回归测试", "done", parser.Id, "isolated", Result: "12 passed", Tokens: 6_330);
        TeamSnapshot snapshot = new("demo", "渲染管线重构", now, [root, parser, review, tests],
            [new(root.Id, parser.Id, "summon"), new(root.Id, review.Id, "summon"), new(parser.Id, tests.Id, "summon")],
            [new("q1", review.Id, "human", "是否允许修改公共 API？", "ask", now)], [],
            new(612, 980, 1.6, 67_444, 18, 1, 0, 0, 42));
        AcceptTeams([snapshot]);
        LabmenPage.ReceiveSnapshot([snapshot]);
    }

    /// <summary>在演示会话里跑完一个完整回合（思考、正文、代码、工具卡片）。</summary>
    public async Task PreviewChatTurnAsync(TimeSpan timeout)
    {
        if (_vm is not { } vm || _options.Mode == Integration.AppSessionMode.Real)
            throw new InvalidOperationException("Preview needs a mock session.");
        await vm.Session.SendAsync("把渲染管线拆成增量 Markdown 和代码块两条路径");
        var until = DateTime.UtcNow + timeout;
        await Task.Delay(300);
        while (DateTime.UtcNow < until && vm.Session.Activity != SessionActivity.Idle) await Task.Delay(100);
    }
}
