using System.Text.Json;
using System.Text.Json.Serialization;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

/// <summary>Optional local policy. It may order an already proposed batch or impose a lower
/// admission limit; it cannot supply tasks, identities, authorities, prompts or delivery bodies.</summary>
internal sealed record TeamSchedule(int[]? Order = null, int? MaxRunning = null)
{
    private sealed class NoServices : IScriptServices
    {
        public string? Read(string name) => null;
        public void Emit(string topic, string json) => throw new UnauthorizedAccessException("调度策略不能发送事件。");
    }

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false, PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public static async Task<TeamSchedule> PlanAsync(TeamScheduleSettings? policy, TeamTask[] tasks, int running, CancellationToken token)
    {
        if (policy == null) return new();
        if (policy.Language is not ("js" or "lua") || string.IsNullOrWhiteSpace(policy.Source))
            throw new ArgumentException("调度策略须指定 js 或 lua 与脚本正文。");
        var runtime = new ScriptRuntime();
        var input = JsonSerializer.Serialize(new
        {
            running,
            tasks = tasks.Select((t, index) => new { index, t.Name, t.Workspace, t.Template })
        }, Options);
        try
        {
            var result = await runtime.RunAsync(new("labmen_schedule", "batch admission", default, policy.Language, policy.Source),
                input, new NoServices(), token).ConfigureAwait(false);
            var plan = JsonSerializer.Deserialize<TeamSchedule>(result, Options) ?? throw new InvalidDataException("调度结果为空。");
            if (plan.Order != null && (plan.Order.Length != tasks.Length || !plan.Order.Order().SequenceEqual(Enumerable.Range(0, tasks.Length))))
                throw new InvalidDataException("order 必须是原任务序号的全排列。");
            if (plan.MaxRunning is <= 0) throw new InvalidDataException("maxRunning 必须为正数。");
            return plan;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException("调度策略无效，未创建成员。" + ex.Message, ex);
        }
    }
}
