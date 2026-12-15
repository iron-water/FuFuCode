namespace FuFuCode.Core.Hosting;

// Caller identity and authority are resolved by the daemon, never deserialized from tool arguments.
public sealed record TeamCommand(string Action, string? TeamId = null, string? MemberId = null,
    string? Goal = null, string? Body = null, string? Title = null, string? Id = null,
    string? InReplyTo = null, string? OtherId = null, string[]? Refs = null, string[]? Tags = null,
    string[]? Supersedes = null, TeamTask[]? Tasks = null, string? DoneWhen = null,
    string? Workspace = null, bool Blocking = true, int? TimeoutSeconds = null, TeamPolicy? Policy = null);
// Null leaves a field unchanged; an empty tool list means no tools. Only the human may reset to the issued ceiling.
public sealed record TeamPolicy(Backend.ApprovalLevel? Approval = null, Backend.ToolEffect? Effects = null,
    Backend.AgentGrants? Grants = null, Backend.AgentEdges? Edges = null, Backend.SubagentWorkspaceFlags? Workspaces = null,
    bool? Enabled = null, bool? AllowAttach = null, bool? AllowFork = null, bool? RequirePublishCheck = null,
    int? MaxDepth = null, int? MaxConcurrency = null, int? MaxBatchSize = null, IReadOnlyList<string>? Tools = null,
    bool? AllowMcp = null, bool? AllowSkills = null, bool? AllowScripts = null, bool? AllowExtensions = null,
    bool Reset = false);
public sealed record TeamTask(string Prompt, string? Name = null, string? Workspace = null, string? Template = null);
public sealed record TeamMember(string Id, string Name, string Goal, string State, string? OperatorId,
    string Workspace, string? Result = null, long Tokens = 0, string? WaitingFor = null,
    Backend.AgentIdentity? Identity = null, string? ForkKey = null, string? Project = null,
    string[]? Tools = null, string[]? Excluded = null, string? WaitCall = null, TeamPolicy? PolicyCeiling = null,
    string? ForkBranch = null);
public sealed record TeamEdge(string From, string To, string Kind, DateTimeOffset? Expires = null);
public sealed record TeamNotice(string Id, string From, string To, string Body, string Delivery,
    DateTimeOffset Time, string? InReplyTo = null, string[]? Refs = null);
public sealed record BoardEntry(string Id, string Author, DateTimeOffset Time, string Title, string? Body,
    string[]? Refs = null, string[]? Tags = null, string[]? Supersedes = null);
public sealed record TeamBill(double WallSeconds, double ActiveSeconds, double EffectiveParallelism,
    long Tokens, int Messages, int Questions, int Failures, int Cancellations, double WaitSeconds);
public sealed record TeamSnapshot(string Id, string Goal, DateTimeOffset Updated, TeamMember[] Members,
    TeamEdge[] Edges, TeamNotice[] Inbox, BoardEntry[] Board, TeamBill Bill, string? DoneWhen = null,
    bool Headless = false);
public sealed record TeamResult(TeamSnapshot[] Teams, string? Message = null, BoardEntry? Entry = null, TeamPolicy? Policy = null);
