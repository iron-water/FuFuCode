using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using AgentPreset = FuFuCode.Core.Backend.AgentDefinition;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    // Snapshot the template at summon time. Scope is a responsibility hint, never a grant or path ACL.
    internal static TeamMember ApplySubscription(TeamMember member, AgentPreset role)
    {
        var identity = MemberIdentity(member);
        if (role.Scope.Count != 0) identity = identity with { Scope = Array.AsReadOnly(role.Scope.ToArray()) };
        // Delegate also carries the parent's responsibility hint. Do not implicitly subscribe a
        // new, unconfigured role to its parent's paths instead of the team-wide default.
        var paths = role.BoardPaths ?? role.Scope;
        var all = role.BoardRelations.Contains("all") ||
            (role.BoardRelations.Count == 0 && paths.Count == 0 && role.BoardTags.Count == 0);
        return member with
        {
            Identity = identity,
            BoardSubscription = all ? null : new BoardSubscription
            {
                Relations = [.. role.BoardRelations], Paths = [.. paths], Tags = [.. role.BoardTags],
            },
        };
    }

    // Only the passive count on the next natural turn is filtered. Board list/read stay team-wide.
    internal static bool Subscribed(TeamSnapshot team, TeamMember member, BoardEntry entry)
    {
        if (member.BoardSubscription is not { } filter) return true;
        if (entry.Tags?.Any(tag => filter.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) == true ||
            entry.Refs?.Any(filter.MatchesPath) == true) return true;
        if (filter.Relations.IsEmpty) return false;
        if (entry.Author == "human") return filter.Relations.Contains("human");
        var linked = filter.Relations.Contains("linked");
        var now = DateTimeOffset.UtcNow;
        return team.Edges.Any(edge => Joins(edge, member.Id, entry.Author, now) &&
            (linked || filter.Relations.Contains(edge.Kind)));
    }
}
