using System.Text.Json;
using System.Text.Json.Serialization;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

/// <summary>Advisory only. A negative review never reopens a turn or changes authority.</summary>
internal sealed record TeamReview([property: JsonRequired] bool Done, string? Reason = null);

/// <summary>Local policies can restrict admission, flag a settled team for review, or upgrade
/// an ordinary result report to a followup. Only the host owns settlement and delivery.</summary>
internal sealed record TeamSchedule(int[]? Order = null, int? MaxRunning = null)
{
    private sealed record WakeDecision([property: JsonRequired] string Delivery);

    private sealed class NoServices : IScriptServices
    {
        public string? Read(string name) => null;
        public void Emit(string topic, string json) => throw new UnauthorizedAccessException("调度策略不能发送事件。");
    }

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private static async Task<T> EvaluateAsync<T>(TeamScheduleSettings policy, string source, string stage,
        object metadata, CancellationToken token) where T : class
    {
        if (policy.Language is not ("js" or "lua") || string.IsNullOrWhiteSpace(source))
            throw new ArgumentException($"{stage}须指定 js 或 lua 与脚本正文。");
        token.ThrowIfCancellationRequested();
        try
        {
            // Only a serialized copy is visible to the interpreter. No host state or service handles.
            var result = await new ScriptRuntime().RunAsync(new("labmen_schedule", stage, default, policy.Language, source),
                JsonSerializer.Serialize(metadata, Options), new NoServices(), token).ConfigureAwait(false);
            return JsonSerializer.Deserialize<T>(result, Options) ?? throw new InvalidDataException("脚本须返回对象。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException($"{stage}无效：{ex.Message}", ex);
        }
    }

    public static async Task<TeamSchedule> PlanAsync(TeamScheduleSettings? policy, TeamTask[] tasks, int running, CancellationToken token)
    {
        if (policy?.Source is not { } source) return new();
        var plan = await EvaluateAsync<TeamSchedule>(policy, source, "批次调度策略", new
        {
            running,
            tasks = tasks.Select((t, index) => new { index, t.Name, t.Workspace, t.Template })
        }, token).ConfigureAwait(false);
        if (plan.Order != null && (plan.Order.Length != tasks.Length || !plan.Order.Order().SequenceEqual(Enumerable.Range(0, tasks.Length))))
            throw new InvalidOperationException("批次调度策略无效：order 必须是原任务序号的全排列。");
        if (plan.MaxRunning is <= 0) throw new InvalidOperationException("批次调度策略无效：maxRunning 必须为正数。");
        return plan;
    }

    // Do not serialize a member, even a redacted view: names, warnings, schemas and goals can
    // contain arbitrary user text. Only expose the presence of output and validation findings.
    private static object Metadata(TeamMember member) => new
    {
        member.State, member.Tokens, member.IsScribe, isRoot = member.OperatorId == null,
        hasResult = !string.IsNullOrWhiteSpace(member.Result), hasOutputWarning = member.OutputWarning != null
    };

    public static async Task<TeamReview?> ReviewAsync(TeamScheduleSettings? policy, TeamSnapshot team, CancellationToken token)
    {
        if (policy?.CompletionSource is not { } source) return null;
        return await EvaluateAsync<TeamReview>(policy, source, "完成复查策略", new
        {
            members = team.Members.Select(Metadata), running = team.ActiveSlots, boardCount = team.Board.Length,
            hasDoneWhen = !string.IsNullOrWhiteSpace(team.DoneWhen),
            team.Bill.Failures, team.Bill.Cancellations, team.Bill.Publications, team.Bill.Conflicts
        }, token).ConfigureAwait(false);
    }

    // Recheck against the latest snapshot before committing a followup. This only narrows the
    // ordinary upward result path; it cannot replace the host's route and lifetime checks.
    internal static bool CanWake(TeamSnapshot team, TeamMember member, TeamMember owner) =>
        member is { State: "idle", IsScribe: false, WaitCall: null, WaitingFor: null } &&
        owner is { State: "idle", IsScribe: false, WaitCall: null, WaitingFor: null } &&
        member.OperatorId == owner.Id && member.Id != owner.Id && owner.OperatorId != member.Id &&
        team.Members.Contains(member) && team.Members.Contains(owner) &&
        !team.Inbox.Any(n => (n.From == owner.Id || n.From == member.Id) && n.Delivery is "ask" or "approval");

    public static async Task<bool> WakeAsync(TeamScheduleSettings? policy, TeamSnapshot team, TeamMember member, CancellationToken token)
    {
        if (policy?.WakeSource is not { } source || member.OperatorId is not { } parent) return false;
        var owner = team.Members.FirstOrDefault(m => m.Id == parent);
        if (owner == null || !CanWake(team, member, owner)) return false;
        var decision = await EvaluateAsync<WakeDecision>(policy, source, "结果唤醒策略", new
        {
            member = Metadata(member), @operator = Metadata(owner), running = team.ActiveSlots
        }, token).ConfigureAwait(false);
        return decision.Delivery switch
        {
            "followup" => true,
            "passive" => false,
            _ => throw new InvalidOperationException("结果唤醒策略无效：delivery 必须是 passive 或 followup。")
        };
    }
}
