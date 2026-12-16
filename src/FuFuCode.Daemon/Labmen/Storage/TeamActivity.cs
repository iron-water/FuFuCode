using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

/// <summary>Fold the causal path in journal order. A branch inherits the preceding operator work;
/// a join takes the longest prerequisite rather than adding overlapping sibling intervals.</summary>
internal sealed class TeamActivity
{
    private readonly Dictionary<string, double> _paths = new(StringComparer.Ordinal);
    private double _critical;
    private int _humanWaiters;

    internal TeamBill Advance(TeamBill previous, TeamBill totals, TeamSnapshot? old, TeamMember[] members, TeamNotice[] inbox,
        TeamEvent change, double interval, bool firstReceipt)
    {
        var prior = old?.Members ?? [];
        if (interval > 0)
            foreach (var member in prior)
                if (member.State == "running")
                {
                    var length = _paths.GetValueOrDefault(member.Id) + interval;
                    _paths[member.Id] = length;
                    _critical = Math.Max(_critical, length);
                }

        if (change.Members != null)
        {
            var byId = prior.ToDictionary(m => m.Id, StringComparer.Ordinal);
            foreach (var index in change.Members.Items.Keys)
            {
                var member = members[index];
                if (!byId.TryGetValue(member.Id, out var before))
                {
                    _paths[member.Id] = member.OperatorId is { } issuer ? _paths.GetValueOrDefault(issuer) : 0;
                    continue;
                }
                // Reusing an idle member starts another branch of work. Its previous history and
                // the delegating member's path are prerequisites, not two additive intervals.
                // Never infer causality from an operator ID alone (e.g. human input or passive reports).
                if (before.State == "idle" && member.State == "running")
                {
                    var dispatch = change.Kind == "intent" ? change.Notice :
                        change.Intents?.FirstOrDefault(n => n.To == member.Id);
                    if (dispatch is { Delivery: not "passive" } && dispatch.To == member.Id &&
                        _paths.TryGetValue(dispatch.From, out var senderPath))
                        _paths[member.Id] = Math.Max(senderPath, _paths.GetValueOrDefault(member.Id));
                }
                if (before.WaitCall == null || member.WaitCall != null || member.State != "running") continue;
                var dependency = before.WaitingFor is { } target
                    ? _paths.GetValueOrDefault(target)
                    : prior.Where(m => m.OperatorId == member.Id).Select(m => _paths.GetValueOrDefault(m.Id)).DefaultIfEmpty().Max();
                _paths[member.Id] = Math.Max(dependency, _paths.GetValueOrDefault(member.Id));
            }
        }

        var attention = _humanWaiters;
        var added = 0;
        if (change.Inbox != null)
        {
            var priorIds = (old?.Inbox ?? []).Select(n => n.DeliveryId).ToHashSet(StringComparer.Ordinal);
            added = change.Inbox.Items.Values.Count(n => !priorIds.Contains(n.DeliveryId));
            _humanWaiters = inbox.Where(n => n.To == "human" && n.Delivery is "ask" or "approval")
                .Select(n => n.From).Distinct().Count();
        }
        var human = firstReceipt && change.Notice?.From == "human";
        return totals with
        {
            CriticalSeconds = _critical,
            HumanWaitSeconds = previous.HumanWaitSeconds + attention * interval,
            HumanMessages = previous.HumanMessages + (human || change.Kind == "human-input" ? 1 : 0),
            InboxItems = previous.InboxItems + added,
            CompletionMet = change.Kind switch
            {
                "review_done" => true,
                "review_pending" => false,
                "summon" or "attach" or "settled" or "publish" or "human-input" or "workspace_conflict" or "publish_conflict" or "root-stopped" or "root-restored" => null,
                _ when change.Board != null || change.DoneWhenChanged || totals.Failures != previous.Failures ||
                    totals.Cancellations != previous.Cancellations => null,
                _ when members.Any(m => m.State is "running" or "waiting" or "suspended") => null,
                _ => previous.CompletionMet,
            },
            UnknownTokenMessages = members.Sum(m => m.UnknownTokenMessages),
            PublishChecks = previous.PublishChecks + (change.Kind == "publish_check_requested" ? 1 : 0),
            VerifiedPublications = previous.VerifiedPublications + (change.Kind == "publish" && change.Notice?.Delivery == "verified" ? 1 : 0),
            Publications = previous.Publications + (change.Kind == "publish" ? 1 : 0),
            Exports = previous.Exports + (change.Kind == "export" ? 1 : 0),
            Conflicts = previous.Conflicts + (change.Kind is "publish_conflict" or "workspace_conflict" ? 1 : 0),
            Deadlocks = previous.Deadlocks + (change.Kind == "deadlock" ? 1 : 0),
            PublicationFailures = previous.PublicationFailures + (change.Kind is "publish_error" or "export_error" ? 1 : 0),
        };
    }
}
