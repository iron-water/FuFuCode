using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Cli;

internal static partial class CliTeamCommands
{
    private static int PositiveSeconds(string value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds > 0
            ? seconds : throw new ArgumentException("--timeout requires a positive whole number of seconds.");

    private static IReadOnlyList<string> ExtractWaitOptions(IReadOnlyList<string> args, out bool wait, out int? timeout)
    {
        wait = false;
        timeout = null;
        var remaining = new List<string> { args[0] };
        for (var i = 1; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg == "--wait")
            {
                if (wait) throw new ArgumentException("Duplicate --wait.");
                wait = true;
            }
            else if (arg == "--timeout")
            {
                if (timeout != null || ++i >= args.Count) throw new ArgumentException("Expected one --timeout SECONDS.");
                timeout = PositiveSeconds(args[i]);
            }
            else if (arg.StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"Unknown team {args[0]} option '{arg}'.");
            else remaining.Add(arg);
        }
        if (!wait && timeout != null) throw new ArgumentException("--timeout requires --wait for summon.");
        return remaining;
    }

    internal static async Task<int> WriteSummonResultsAsync(TeamCommand summon, TeamResult receipt,
        Func<TeamCommand, CancellationToken, Task<TeamResult>> execute, bool json, TextWriter output, CancellationToken ct)
    {
        // Another summon can commit between this batch and the snapshot. Never infer membership
        // from a list diff, the last N children, names, or prompts (which need not be unique).
        if (receipt.Teams is not [var team] || string.IsNullOrWhiteSpace(team.Id) ||
            summon.TeamId != null && team.Id != summon.TeamId || string.IsNullOrWhiteSpace(summon.MemberId) ||
            receipt.CreatedMemberIds is not { Length: > 0 } ids || ids.Length != (summon.Tasks?.Length ?? 1) ||
            ids.Any(string.IsNullOrWhiteSpace) || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
            throw new InvalidDataException("FumoHost did not identify this summon batch. Cannot wait safely; check team status.");

        var teamId = team.Id;
        var start = Stopwatch.GetTimestamp();
        var settled = new Dictionary<string, TeamMember>(StringComparer.Ordinal);
        string? waitingFor = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            // wait returns the same full projection as read_result. Keep the first settled result per
            // target and reuse this snapshot instead of opening one outstanding RPC per team member.
            var members = team.Members.ToDictionary(m => m.Id, StringComparer.Ordinal);
            if (!members.ContainsKey(summon.MemberId))
                throw new InvalidDataException($"Missing summon origin {summon.MemberId} in team {teamId}.");
            foreach (var id in ids)
            {
                if (!members.TryGetValue(id, out var member) || member.OperatorId != summon.MemberId)
                    throw new InvalidDataException($"Unexpected member {id} in summon receipt for team {teamId}.");
                if (member.State is not ("running" or "suspended" or "waiting")) settled.TryAdd(id, member);
            }
            if (settled.Count == ids.Length) break;
            if (waitingFor != null && !settled.ContainsKey(waitingFor))
                throw new InvalidDataException($"FumoHost returned before {waitingFor} settled in team {teamId}.");

            waitingFor = ids.First(id => !settled.ContainsKey(id));
            int? timeout = null;
            if (summon.TimeoutSeconds is { } seconds)
            {
                var remaining = TimeSpan.FromSeconds(seconds) - Stopwatch.GetElapsedTime(start);
                if (remaining <= TimeSpan.Zero) throw new TimeoutException($"Timed out waiting for team {teamId}.");
                timeout = (int)Math.Ceiling(remaining.TotalSeconds);
            }
            TeamResult response;
            try { response = await execute(new TeamCommand("wait", teamId, waitingFor, TimeoutSeconds: timeout), ct); }
            catch (HostRequestException e)
            {
                // A headless caller has not seen the team ID yet and may need to resume observation.
                throw new HostRequestException(e.Op, $"Team {teamId}, member {waitingFor}: {e.Error}");
            }
            if (response.Teams is not [var next] || next.Id != teamId)
                throw new InvalidDataException($"Expected a wait response for team {teamId}.");
            team = next;
        }

        var results = ids.Select(id => settled[id]).ToArray();
        if (json)
        {
            var members = results.Select(m => new { m.Id, m.Name, m.State, m.Result, m.OutputWarning });
            await output.WriteLineAsync(JsonSerializer.Serialize(new { teamId, members }, Wire));
        }
        else
        {
            foreach (var member in results)
            {
                if (results.Length > 1 || member.State != "idle")
                    await output.WriteLineAsync($"{member.Name} ({member.Id}) · {member.State}");
                if (member.OutputWarning != null) await output.WriteLineAsync(member.OutputWarning);
                if (member.Result != null) await output.WriteLineAsync(member.Result);
            }
        }
        return results.All(m => m.State == "idle") ? 0 : 3;
    }
}
