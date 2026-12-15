using System.Text.Json;

namespace FuFuCode.Core;

public enum ConnectionState { Stopped, Starting, Connected, Faulted, Stopping }
public enum ActivityState { Idle, Running, Compacting, Retrying, Cancelling }
public enum TaskResult { Unknown, Completed, Failed, Interrupted }
public enum SessionFaultKind { None = 0, ProtocolError = 2, StartupError = 3 }
public enum PromptDelivery { Immediate, Steer, FollowUp }

public sealed record PiToolCard(string ToolCallId, string ToolName, JsonElement? Args,
    JsonElement? DisplayResult, bool IsFinal, bool? IsError);

public sealed record SessionSnapshot(Guid? Generation, ConnectionState Connection, ActivityState Activity,
    TaskResult LastResult, IReadOnlyList<PiMessage> Messages, IReadOnlyList<PiToolCard> Tools,
    PiUsage? CurrentResponseUsage, IReadOnlyList<string> QueuedTexts, IReadOnlyList<string> RecoverableQueue,
    IReadOnlyList<ExtensionUiRequest> PendingUiRequests, string? LastError, SessionFaultKind FaultKind,
    ApprovalAvailability ApprovalAvailability, string? ApprovalDiagnostic);
