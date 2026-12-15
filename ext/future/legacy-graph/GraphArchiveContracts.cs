using System;
using System.Text.Json.Serialization;

namespace FuFuCode.App.Abstractions.Graph;

// GraphContracts.cs: repository scanner and independent review records.
public sealed record GraphModule(string Id, string? ParentId, string Name, string Summary,
    string[] SourcePaths, long UpdatedUtc);
public sealed record GraphRelation(string Id, string SourceId, string TargetId, string Kind, string Label);
public sealed record GraphRun(string Id, string TicketId, string Status, string? SessionId,
    string? Detail, long StartedUtc, long? EndedUtc);
public sealed record GraphRunResult(string Status, string Output, string? Error = null,
    string? SessionId = null)
{
    public string? CandidateManifestPath { get; init; }
    public string? DeliveryStatus { get; init; }
    public bool NoSideEffectsDispatched { get; init; }
    public bool CleanRequestCheckpoint { get; init; }
    public GraphModelUsage? ModelUsage { get; init; }
}

public sealed record GraphModelUsage(string? Model, long InputTokens, long OutputTokens);

// GraphGatePolicy.cs: evidence levels and independent review policy only.
[JsonConverter(typeof(JsonStringEnumConverter<GraphVerificationRequirement>))]
public enum GraphVerificationRequirement { Evidence, LocalEvidence, HostVerified }

[Flags]
[JsonConverter(typeof(JsonStringEnumConverter<GraphVerificationRisk>))]
public enum GraphVerificationRisk { None = 0, MultipleModules = 1, PriorFailedRun = 2, PriorUnknownRun = 4 }

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GraphIndependentReviewPolicy
{
    public bool Required { get; init; }
    public GraphVerificationRisk OnRisk { get; init; }
    public string? Model { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Backend { get; init; }
    public bool RequireDifferentModel { get; init; }
    public int PatchCharacters { get; init; } = 30000;
}
