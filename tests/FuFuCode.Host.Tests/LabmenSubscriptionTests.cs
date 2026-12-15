using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

internal static class LabmenSubscriptionTests
{
    public static void Run()
    {
        var checks = new Checks();
        var root = Directory.CreateTempSubdirectory("labmen-subscriptions-");
        try
        {
            var templates = root.CreateSubdirectory(".fumo/agents");
            File.WriteAllText(Path.Combine(templates.FullName, "review.md"), """
                ---
                scope:
                  - src/api/
                  - 'design notes/*.md'
                ---
                Review contracts.
                """);
            File.WriteAllText(Path.Combine(templates.FullName, "triage.md"), """
                ---
                scope: [src/api]
                boardRelations: [Operator, Introduction]
                boardPaths: [handbook/**/*.md, public api.cs]
                boardTags: [abi, blocking]
                ---
                Triage.
                """);
            File.WriteAllText(Path.Combine(templates.FullName, "watch.md"), """
                ---
                scope: src/api
                boardPaths: []
                boardRelations: [future-kind]
                boardTags: hotfix
                tools: [read_file]
                locked: true
                ---
                Only watch hotfixes.
                """);
            var registry = AgentRegistry.Discover(root.FullName, Path.Combine(root.FullName, "empty-home"));
            checks.Check(registry.TryGet("review", out var review) && review.Scope is ["src/api/", "design notes/*.md"] &&
                review.SystemPrompt.Contains("src/api/") && registry.BuildPromptSection().Contains("design notes/*.md"),
                "scope loads from Markdown and describes responsibility to both operator and member");
            checks.Check(registry.TryGet("triage", out var triage) && triage.BoardPaths is ["handbook/**/*.md", "public api.cs"],
                "inline board paths preserve spaces");

            var rootIdentity = new AgentIdentity("root", "t");
            var identity = rootIdentity.Delegate("reader", "t", review.Name);
            var reader = new TeamMember("reader", "reviewer", "review", "idle", "root", "shared_ro",
                Identity: identity, Tools: ["read_file"], Excluded: ["write_file"], BoardCursor: 3);
            var team = new TeamSnapshot("t", "review", DateTimeOffset.UnixEpoch,
                [new("root", "root", "review", "idle", null, "shared_rw", Identity: rootIdentity), reader,
                    new("peer", "peer", "review", "idle", "root", "shared_ro"), new("guest", "guest", "review", "idle", "peer", "none")],
                [new("root", "reader", "operator"), new("reader", "peer", "peer"),
                    new("guest", "reader", "introduction", DateTimeOffset.UnixEpoch)], [], [], new(0, 0, 0, 0, 0, 0, 0, 0, 0));
            bool Matches(TeamMember member, string author = "guest", string[]? refs = null, string[]? tags = null) =>
                TeamRuntime.Subscribed(team, member, new("fact", author, DateTimeOffset.UnixEpoch, "abi", "src/api/foo.cs", refs, tags));

            var all = TeamRuntime.ApplySubscription(reader, registry.Default);
            checks.Check(all.BoardSubscription == null && Matches(all) && Matches(reader, "human"),
                "default and pre-subscription snapshots include untagged posts without a live edge");
            var inherited = TeamRuntime.ApplySubscription(reader with { Identity = identity with { Scope = ["parent/"] } }, registry.Default);
            checks.Check(inherited.Identity?.Scope is ["parent/"] && Matches(inherited),
                "an unconfigured descendant keeps its delegated hint but not an implicit subscription limit");
            var scoped = TeamRuntime.ApplySubscription(reader, review);
            checks.Check(scoped.Identity!.Scope.SequenceEqual(review.Scope) &&
                scoped.Identity with { Scope = identity.Scope } == identity && scoped with { Identity = identity, BoardSubscription = null } == reader,
                "scope changes neither permissions nor tools, workspace, operator chain or cursor");
            checks.Check(Matches(scoped, refs: ["revision", @".\src\api\v1\service.cs:42"]) && Matches(scoped, refs: ["design notes/spec.md#L5"]),
                "scope supplies default path preferences for directories, globs and file citations");
            checks.Check(!Matches(scoped, refs: ["src/api2/x.cs", "design notes/old/file.md"]) && !Matches(scoped),
                "component boundaries, single-level globs and metadata-only matching exclude unrelated posts");

            checks.Check(registry.TryGet("watch", out var watch) && watch.Locked && watch.Tools is ["read_file"],
                "unknown reminder relations do not invalidate restrictive templates");
            var tagged = TeamRuntime.ApplySubscription(reader, watch);
            checks.Check(!Matches(tagged, refs: ["src/api/file.cs"]) && Matches(tagged, tags: ["hotfix"]),
                "empty boardPaths suppress the scope fallback without suppressing tag reminders");
            checks.Check(Matches(TeamRuntime.ApplySubscription(reader, review with { BoardRelations = ["all"] })) &&
                !Matches(TeamRuntime.ApplySubscription(reader, registry.Default with { BoardRelations = ["none"] }), "root"),
                "all and none explicitly opt in or out of reminders independent of edge membership");
            var selected = TeamRuntime.ApplySubscription(reader, triage);
            checks.Check(Matches(selected, "root") && !Matches(selected, "peer") && !Matches(selected, "guest"),
                "relations match only the selected kind on a live edge joining reader and author");
            team = team with { Edges = [.. team.Edges, new("guest", "reader", "introduction")] };
            checks.Check(Matches(selected) && !Matches(selected, "human"), "relation preferences follow current edges in either direction");
            checks.Check(Matches(selected, "peer", ["handbook/review.md"]) && Matches(selected, "peer", ["handbook/a/b/rules.md"]) &&
                Matches(selected, "peer", ["public api.cs:7"]) && !Matches(selected, "peer", ["src/api/x.cs", "handbook/code.cs"]),
                "explicit boardPaths replace scope for reminders only and match zero or more subdirectories");
            checks.Check(Matches(selected, "peer", tags: ["other", "ABI"]) && !Matches(selected, "peer", tags: ["abi-change"]),
                "an exact tag independently selects a post, not a title, body or tag substring");
            var relations = TeamRuntime.ApplySubscription(reader, registry.Default with { BoardRelations = ["linked", "human"] });
            checks.Check(Matches(relations, "peer") && Matches(relations, "human") && !Matches(relations, "unrelated"),
                "linked and human preferences are explicit, not an all-author wildcard");
            var restored = HostProtocol.Read<TeamMember>(HostProtocol.ToElement(
                JsonSerializer.Deserialize<TeamMember>(JsonSerializer.Serialize(selected))!));
            checks.Check(restored.Identity?.Scope is ["src/api"] && Matches(restored, "root") && Matches(restored, "peer", ["handbook/n/a.md"]) &&
                Matches(restored, "peer", tags: ["blocking"]) && !Matches(restored, "peer"),
                "scope and all selectors survive journal and host JSON round trips");
        }
        finally { root.Delete(true); }
    }
}
