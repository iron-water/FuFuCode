namespace FuFuCode.Core.Hosting;

// Caller identity and authority are resolved by the daemon, never deserialized from tool arguments.
public sealed record TeamCommand(string Action, string? TeamId = null, string? MemberId = null,
    string? Goal = null, string? Body = null, string? Title = null, string? Id = null,
    string? InReplyTo = null, string? OtherId = null, string[]? Refs = null, string[]? Tags = null,
    string[]? Supersedes = null, TeamTask[]? Tasks = null, string? DoneWhen = null,
    string? Workspace = null, bool Blocking = true, int? TimeoutSeconds = null, TeamPolicy? Policy = null,
    string? VerifiedGeneration = null)
{
    // Host-only; keep the public positional constructor/deconstruction contract intact.
    public string[]? Steps { get; init; }
}
// Null leaves a field unchanged. An empty list means no tools. Only humans may change transferability, replace locks or reset to the prefill.
public sealed record TeamPolicy(Backend.ApprovalLevel? Approval = null, Backend.ToolEffect? Effects = null,
    Backend.AgentGrants? Grants = null, Backend.AgentEdges? Edges = null, Backend.MemberWorkspaceFlags? Workspaces = null,
    bool? Enabled = null, bool? AllowAttach = null, bool? AllowFork = null, bool? RequirePublishCheck = null,
    int? MaxDepth = null, int? MaxConcurrency = null, int? MaxBatchSize = null, IReadOnlyList<string>? Tools = null,
    bool? AllowMcp = null, bool? AllowSkills = null, bool? AllowScripts = null, bool? AllowExtensions = null,
    bool Reset = false, Backend.ModelGrant? ModelGrants = null, bool? AllowModelOverride = null,
    Backend.AgentPolicyLocks? Locks = null, Backend.AgentPolicyField Restore = Backend.AgentPolicyField.None,
    string? DefaultModel = null, string? DefaultEffort = null, IReadOnlyList<string>? AllowedModels = null,
    int? MaxTurnsCeiling = null, Backend.AgentGrants? Transferable = null, Backend.AgentPolicyLocks? NonTransferable = null);
public sealed record TeamTask(string Prompt, string? Name = null, string? Workspace = null, string? Template = null,
    string? OutputSchema = null, Backend.MemberSchemaMode? SchemaMode = null, string? Model = null, string? Effort = null);
public sealed record TeamMember(string Id, string Name, string Goal, string State, string? OperatorId,
    string Workspace, string? Result = null, long Tokens = 0, string? WaitingFor = null,
    Backend.AgentIdentity? Identity = null, string? ForkKey = null, string? Project = null,
    string[]? Tools = null, string[]? Excluded = null, string? WaitCall = null, TeamPolicy? PolicyCeiling = null,
    string? ForkBranch = null, TeamPolicy? PolicyPrefill = null, TeamPolicy? Policy = null,
    int BoardCursor = 0, bool IsScribe = false, string? OutputSchema = null,
    Backend.MemberSchemaMode SchemaMode = Backend.MemberSchemaMode.Permissive, string? OutputWarning = null,
    Backend.BoardSubscription? BoardSubscription = null, long SettledThrough = 0, DateTimeOffset? WaitDeadline = null)
{
    // Volatile, human-client projection only. Never persisted as a turn fact or used for scheduling.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Activity { get; init; }
    // Usage is scoped to the membership, not to the (possibly much older) conversation.
    public long UsageThrough { get; init; }
    // Later and nested summons may add criteria, but never replace the team's original condition.
    public string? BatchDoneWhen { get; init; }
    public int UnknownTokenMessages { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long ResultRevision { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long ResultSeenRevision { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string TokenDisplay => TeamBill.FormatTokens(Tokens, UnknownTokenMessages);
}
public sealed record TeamEdge(string From, string To, string Kind, DateTimeOffset? Expires = null);
public sealed record TeamNotice(string Id, string From, string To, string Body, string Delivery,
    DateTimeOffset Time, string? InReplyTo = null, string[]? Refs = null, string? ReceiptId = null)
{
    // A provider tool-call ID is scoped to a model batch. Never reuse it as a journal delivery key.
    [System.Text.Json.Serialization.JsonIgnore]
    public string DeliveryId => ReceiptId ?? Id;
    // A host-checked external command names the root it acts through, never a human identity.
    // Absent in legacy events; a sender label alone is not evidence of operator authority.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ExternalOperatorRoot { get; init; }
}
public sealed record BoardEntry(string Id, string Author, DateTimeOffset Time, string Title, string? Body,
    string[]? Refs = null, string[]? Tags = null, string[]? Supersedes = null);
public sealed record TeamBill(double WallSeconds, double ActiveSeconds, double EffectiveParallelism,
    long Tokens, int Messages, int Questions, int Failures, int Cancellations, double WaitSeconds,
    double CriticalSeconds = 0, double HumanWaitSeconds = 0, int HumanMessages = 0, int InboxItems = 0,
    int Publications = 0, int Exports = 0, int Conflicts = 0, int Deadlocks = 0, int PublicationFailures = 0)
{
    public double LossSeconds => Math.Max(0, WallSeconds - CriticalSeconds);
    // Advisory only: a script cannot settle a member, approve a publication or modify the workspace.
    public bool? CompletionMet { get; init; }
    public int PublishChecks { get; init; }
    public int VerifiedPublications { get; init; }
    public int UnknownTokenMessages { get; init; }
    public double? TokensPerPublication => Publications == 0 || UnknownTokenMessages != 0 ? null : (double)Tokens / Publications;
    [System.Text.Json.Serialization.JsonIgnore]
    public string TokenDisplay => FormatTokens(Tokens, UnknownTokenMessages);
    internal static string FormatTokens(long known, int missing) =>
        missing == 0 ? $"{known:N0}" : known == 0 ? "?" : $"≥{known:N0}";
}
public sealed record TeamSnapshot(string Id, string Goal, DateTimeOffset Updated, TeamMember[] Members,
    TeamEdge[] Edges, TeamNotice[] Inbox, BoardEntry[] Board, TeamBill Bill, string? DoneWhen = null,
    bool Headless = false, string KeepAlive = "auto")
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool RunsWithoutWindow => KeepAlive == "finish" || KeepAlive == "auto" && Headless;
    public int ActiveSlots => Members.Count(m => m.State == "running");

    // Acknowledge the host's observation, not a path supplied by a member. This never edits files.
    public TeamCommand? ConflictResolution(TeamNotice? notice) => notice is
        { From: "host", To: "human", Delivery: "conflict" or "conflict_interrupted" } &&
        !string.IsNullOrWhiteSpace(notice.Id) && Inbox.Contains(notice)
            ? new("resolve_conflict", Id, Id: notice.Id) : null;

    // A UI confirmation must address the exact host request shown to the human. Display text,
    // list positions, and the currently selected member are never used to construct authority.
    public TeamCommand? PublicationConfirmation(TeamNotice? notice)
    {
        if (notice is not { From: "host", To: "human", Delivery: "publish_check", Refs: [_, _, var generation, var target] } ||
            string.IsNullOrWhiteSpace(notice.Id) || string.IsNullOrWhiteSpace(generation) ||
            !Members.Any(m => m.Id == target && m.Workspace == "fork") || !Inbox.Contains(notice)) return null;
        return new("publish", Id, target, Id: notice.Id, VerifiedGeneration: generation);
    }
}
// A command receipt, not a property of the team: concurrent batches may have identical task names.
public sealed record TeamResult(TeamSnapshot[] Teams, string? Message = null, BoardEntry? Entry = null, TeamPolicy? Policy = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string[]? CreatedMemberIds = null);
