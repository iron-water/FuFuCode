namespace FuFuCode.Core.Hosting;

/// <summary>Human-facing snapshot labels and notifications, not scheduling or command authority.</summary>
public static class TeamPresentation
{
    public static string State(TeamSnapshot team)
    {
        // One member can need a human while the rest of the team is still running.
        var members = team.Members;
        if (team.Inbox.Any(NeedsAction) || members.Any(m => m.WaitingFor == "human")) return "待人工处理";
        if (members.Any(m => m.State == "running")) return "运行中";
        if (members.Any(m => m.State is "suspended" or "waiting" || m.WaitingFor != null || m.WaitCall != null)) return "已挂起";
        if (members.Any(m => m.State is "failed" or "error")) return "有成员失败";
        return members.Length > 0 && members.All(m => m.State is "ended" or "completed" or "canceled" or "cancelled")
            ? "已结束" : "空闲";
    }

    // Older snapshots have no live activity. Neither a goal nor a previous result is current work.
    public static string Activity(TeamMember member) => member switch
    {
        { WaitingFor: "human" } => "等待人工答复",
        { WaitingFor: not null } => "等待成员",
        { WaitCall: not null } => "等待下属",
        { State: "running" } => string.IsNullOrWhiteSpace(member.Activity) ? "运行中" : member.Activity,
        { State: "waiting" } => "等待中",
        { State: "suspended" } => "已挂起",
        { State: "failed" or "error" } => "失败",
        { State: "canceled" or "cancelled" } => "已取消",
        { State: "ended" or "completed" } => "已结束",
        { State: "idle" } => "空闲",
        _ => "状态未知"
    };

    // Reports go to the operator and deadlock facts to the blocked member, not to "human".
    public static bool InInbox(TeamNotice n) => n.To == "human" || n.Delivery == "result" || n.From == "host";

    // Historical facts stay visible but silent on the first snapshot. Publication commands still
    // require TeamSnapshot.PublicationConfirmation against the current membership and generation.
    public static bool NeedsAction(TeamNotice n) => n.To == "human" &&
        (n.Delivery is "ask" or "approval" || n is { From: "host", Delivery: "publish_check" });

    public static string Lifetime(string keepAlive) => keepAlive switch
    {
        "auto" => "自动",
        "finish" => "后台运行至完成",
        "suspend" => "挂起",
        "cancel" => "取消",
        _ => "未知"
    };
}
