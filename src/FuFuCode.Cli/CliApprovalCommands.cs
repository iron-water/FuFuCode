using System.Text;
using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Approvals;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Security;

namespace FuFuCode.Cli;

public static class CliApprovalCommands
{
    public static async Task ExecuteAsync(IExtensionUiSession session, IReadOnlyList<string> args,
        bool json, TextWriter output, CancellationToken cancellationToken = default,
        Action<ExtensionUiRequest, PiExtensionUiResponse>? beforeRespond = null)
    {
        var verb = args.Count > 0 ? args[0].ToLowerInvariant() : "";
        if (args.Count == 1 && verb == "list")
        {
            var requests = session.PendingExtensionUiRequests;
            if (json) await output.WriteLineAsync(JsonSerializer.Serialize(requests.Select(r => new
            { id = r.Id, method = r.Method, payload = r.Payload, receivedAt = r.ReceivedAt, timeoutMs = r.Timeout.TotalMilliseconds })));
            else foreach (var request in requests)
                await output.WriteLineAsync($"{request.Id}  {request.Method}  {request.Payload.GetRawText()}");
            await output.FlushAsync(cancellationToken);
            return;
        }
        if (args.Count < 2 || verb is not ("accept" or "reject") ||
            (verb == "reject" && args.Count != 2) || args.Count > 3)
            throw new ArgumentException("Usage: approve list | accept <id> [value] | reject <id>.");
        // Preserve the exact Core-issued token including generation, method and payload.
        var matches = session.PendingExtensionUiRequests.Where(r =>
            r.Id == args[1] || r.Id == "approval:" + args[1] || r.Id == "dialog:" + args[1] ||
            r.Id.EndsWith(":" + args[1], StringComparison.Ordinal)).ToArray();
        if (matches.Length == 0)
            throw new InvalidOperationException("Approval request is absent or expired.");
        if (matches.Length > 1)
            throw new ArgumentException($"Approval ID '{args[1]}' matches multiple pending requests; pass the full ID.");
        var token = matches[0];
        var accept = verb == "accept";
        var response = !accept ? token.Method == "confirm" ? PiExtensionUiResponse.Confirm(false) : PiExtensionUiResponse.Cancel()
            : Accept(token, args.Count == 3 ? args[2] : null);
        beforeRespond?.Invoke(token, response);
        await session.RespondToExtensionUiAsync(token, response, cancellationToken);
        await output.WriteLineAsync(json ? JsonSerializer.Serialize(new { id = token.Id, accepted = accept })
            : $"{token.Id}: {(accept ? "accepted" : "rejected")}");
        await output.FlushAsync(cancellationToken);
    }

    /// <summary>
    /// 跨进程审批：经 <c>FumoHost</c> 查询并批复任意活动会话（FUI / App / Cron / 其他 CLI）挂起的审批或交互请求。
    /// </summary>
    public static async Task ExecuteRemoteAsync(AppDataLayout layout, string? sessionId, IReadOnlyList<string> args,
        bool json, TextWriter output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);

        var verb = args.Count > 0 ? args[0].ToLowerInvariant() : "";
        var isList = args.Count == 1 && verb == "list";
        var isDecide = !isList && args.Count is 2 or 3 &&
                       (verb == "accept" || (verb == "reject" && args.Count == 2));
        if (!isList && !isDecide)
            throw new ArgumentException("Usage: approve [--session <id>] list | accept <id> [value] | reject <id>.");

        var client = new RemoteHostClient(new RemoteSessionOptions(layout, "cli-approve") { StartHost = false });
        HostPendingApprovalsSnapshot pending;
        try
        {
            pending = await client.ListApprovalsAsync(sessionId, cancellationToken).ConfigureAwait(false);
        }
        catch (HostUnavailableException)
        {
            if (isList)
            {
                await output.WriteLineAsync(json ? "[]" : "No active FumoHost (no pending approvals).");
                await output.FlushAsync(cancellationToken);
                return;
            }
            throw new InvalidOperationException("FumoHost is not running; no pending approval found.");
        }

        if (isList)
        {
            if (json)
            {
                var items = pending.Approvals.Select(a => (object)new
                {
                    sessionId = a.SessionId,
                    project = a.ProjectPath,
                    sessionName = a.SessionName,
                    id = a.Approval.ApprovalId,
                    kind = "approval",
                    method = "confirm",
                    toolName = a.Approval.ToolName,
                    summary = a.Approval.Summary,
                    argsJson = a.Approval.ArgsJson,
                    allowSession = a.Approval.AllowSession,
                    target = a.Approval.Target,
                }).Concat(pending.Dialogs.Select(d => (object)new
                {
                    sessionId = d.SessionId,
                    project = d.ProjectPath,
                    sessionName = d.SessionName,
                    id = d.Dialog.DialogId,
                    kind = "dialog",
                    method = d.Dialog.Method,
                    payload = d.Dialog.Payload,
                    receivedAt = d.Dialog.ReceivedAt,
                    target = d.Dialog.Target,
                })).ToArray();
                await output.WriteLineAsync(JsonSerializer.Serialize(items));
            }
            else if (pending.Approvals.Count == 0 && pending.Dialogs.Count == 0)
            {
                await output.WriteLineAsync("No pending approvals.");
            }
            else
            {
                foreach (var a in pending.Approvals)
                    await output.WriteLineAsync($"{a.SessionId}  {a.Approval.ApprovalId}  confirm  {a.Approval.ToolName}  {a.Approval.Summary ?? a.Approval.ArgsJson}");
                foreach (var d in pending.Dialogs)
                    await output.WriteLineAsync($"{d.SessionId}  {d.Dialog.DialogId}  {d.Dialog.Method}  {d.Dialog.Payload.GetRawText()}");
            }
            await output.FlushAsync(cancellationToken);
            return;
        }

        var accept = verb == "accept";
        var targetId = args[1];
        var value = args.Count == 3 ? args[2] : null;

        var matchedApprovals = pending.Approvals.Where(a =>
            string.Equals(a.Approval.ApprovalId, targetId, StringComparison.Ordinal) ||
            string.Equals("approval:" + a.Approval.ApprovalId, targetId, StringComparison.Ordinal)).ToArray();
        var matchedDialogs = pending.Dialogs.Where(d =>
            string.Equals(d.Dialog.DialogId, targetId, StringComparison.Ordinal) ||
            string.Equals("dialog:" + d.Dialog.DialogId, targetId, StringComparison.Ordinal) ||
            d.Dialog.DialogId.EndsWith(":" + targetId, StringComparison.Ordinal)).ToArray();

        if (matchedApprovals.Length + matchedDialogs.Length == 0)
            throw new InvalidOperationException("Approval request is absent or expired.");
        if (matchedApprovals.Length + matchedDialogs.Length > 1)
            throw new ArgumentException($"Approval ID '{targetId}' matches multiple live sessions; pass --session <id> to disambiguate.");

        if (matchedApprovals.Length == 1)
        {
            var entry = matchedApprovals[0];
            string decision;
            if (!accept)
            {
                decision = "deny";
            }
            else if (value is null)
            {
                decision = "approve";
            }
            else if (!entry.Approval.AllowSession)
            {
                throw new ArgumentException("confirm does not take a value.");
            }
            else if (string.Equals(value, CommandDirectoryApproval.SessionResponse, StringComparison.Ordinal))
            {
                decision = "approve-session";
            }
            else
            {
                throw new ArgumentException($"confirm only takes the value \"{CommandDirectoryApproval.SessionResponse}\".");
            }

            var closed = await client.ApproveAsync(entry.SessionId, entry.Approval.ApprovalId, decision, cancellationToken)
                .ConfigureAwait(false);
            await output.WriteLineAsync(json
                ? JsonSerializer.Serialize(new { sessionId = entry.SessionId, id = entry.Approval.ApprovalId, accepted = closed.Approved, decision })
                : $"{entry.SessionId}  {entry.Approval.ApprovalId}: {(accept ? "accepted" : "rejected")}");
            await output.FlushAsync(cancellationToken);
            return;
        }

        var dialogEntry = matchedDialogs[0];
        var synthetic = new ExtensionUiRequest(Guid.Empty, dialogEntry.Dialog.DialogId, dialogEntry.Dialog.Method,
            dialogEntry.Dialog.Payload, dialogEntry.Dialog.ReceivedAt, dialogEntry.Dialog.Timeout);
        var response = !accept ? PiExtensionUiResponse.Cancel() : Accept(synthetic, value);
        var dialogArgs = new HostDialogArgs(dialogEntry.SessionId, dialogEntry.Dialog.DialogId, response.Kind,
            response.Value, response.Confirmed);
        await client.RespondDialogAsync(dialogArgs, cancellationToken).ConfigureAwait(false);
        await output.WriteLineAsync(json
            ? JsonSerializer.Serialize(new { sessionId = dialogEntry.SessionId, id = dialogEntry.Dialog.DialogId, accepted = accept })
            : $"{dialogEntry.SessionId}  {dialogEntry.Dialog.DialogId}: {(accept ? "accepted" : "rejected")}");
        await output.FlushAsync(cancellationToken);
    }

    internal static PiExtensionUiResponse Accept(ExtensionUiRequest token, string? value)
    {
        switch (token.Method)
        {
            case "confirm":
                if (value is null) return PiExtensionUiResponse.Confirm(true);
                // FUMO start directory outside the workspace: "session" also allows later commands under it.
                if (!SharedApprovalGate.AllowsSession(token)) throw new ArgumentException("confirm does not take a value.");
                if (value != CommandDirectoryApproval.SessionResponse)
                    throw new ArgumentException($"confirm only takes the value \"{CommandDirectoryApproval.SessionResponse}\".");
                return PiExtensionUiResponse.WithValue(value);
            case "select":
                if (value is null || !Options(token).Contains(value, StringComparer.Ordinal))
                    throw new ArgumentException("select requires an exact option value.");
                return PiExtensionUiResponse.WithValue(value);
            case "input" or "editor":
                if (value is null) throw new ArgumentException("input/editor requires a value (use \"\" for empty).");
                return PiExtensionUiResponse.WithValue(value);
            case "ask_user":
                if (value is null) throw new ArgumentException("ask_user requires JSON answers or option value(s).");
                return BuildAskUserResponse(token, value);
            default: throw new ArgumentException($"Unsupported approval method '{token.Method}'.");
        }
    }

    internal sealed record AskUserOptionSpec(string Label, string? Description, bool Recommended);
    internal sealed record AskUserQuestionSpec(string Id, string? Header, string Question, bool MultiSelect, bool AllowCustom,
        IReadOnlyList<AskUserOptionSpec> Options);
    internal sealed record AskUserElevationSpec(string Id, string Key, string Title, string Action, string? RequestedValue,
        string? RequestedBound, string? CurrentValue, string LockState, string? CurrentBound, string Advisory,
        string? Reason, string SuggestedScope, IReadOnlyList<string> AllowedScopes, bool Supported, string? UnsupportedReason);

    internal static IReadOnlyList<AskUserElevationSpec> ParseAskUserElevations(ExtensionUiRequest token)
    {
        if (token.Payload.ValueKind != JsonValueKind.Object ||
            !token.Payload.TryGetProperty("elevations", out var elevProp) ||
            elevProp.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<AskUserElevationSpec>();
        foreach (var e in elevProp.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            string? S(string name) => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            var id = S("id");
            var key = S("key");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(key)) continue;
            var scopes = new List<string>();
            if (e.TryGetProperty("allowedScopes", out var sa) && sa.ValueKind == JsonValueKind.Array)
            {
                foreach (var sc in sa.EnumerateArray())
                    if (sc.ValueKind == JsonValueKind.String && sc.GetString() is { Length: > 0 } st)
                        scopes.Add(st);
            }
            if (scopes.Count == 0) scopes.Add("deny");
            list.Add(new AskUserElevationSpec(
                id, key, S("title") ?? key, S("action") ?? "grant", S("requestedValue"), S("requestedBound"),
                S("currentValue"), S("lockState") ?? "Free", S("currentBound"), S("advisory") ?? "AskHuman",
                S("reason"), S("suggestedScope") ?? "session", scopes,
                !e.TryGetProperty("supported", out var sup) || sup.ValueKind != JsonValueKind.False,
                S("unsupportedReason")));
        }
        return list;
    }

    internal static IReadOnlyList<AskUserQuestionSpec> ParseAskUserQuestions(ExtensionUiRequest token)
    {
        if (token.Payload.ValueKind != JsonValueKind.Object ||
            !token.Payload.TryGetProperty("questions", out var questionsProp) ||
            questionsProp.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<AskUserQuestionSpec>();
        var idx = 1;
        foreach (var q in questionsProp.EnumerateArray())
        {
            if (q.ValueKind != JsonValueKind.Object) continue;
            var id = q.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String
                ? idProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(id)) id = $"q{idx}";
            var header = q.TryGetProperty("header", out var hProp) && hProp.ValueKind == JsonValueKind.String ? hProp.GetString() : null;
            var question = q.TryGetProperty("question", out var qProp) && qProp.ValueKind == JsonValueKind.String ? qProp.GetString() ?? "" : "";
            var multi = q.TryGetProperty("multiSelect", out var mProp) && mProp.ValueKind == JsonValueKind.True;
            var allowCustom = !q.TryGetProperty("allowCustom", out var aProp) || aProp.ValueKind != JsonValueKind.False;
            var options = new List<AskUserOptionSpec>();
            if (q.TryGetProperty("options", out var oProp) && oProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var opt in oProp.EnumerateArray())
                {
                    if (opt.ValueKind != JsonValueKind.Object) continue;
                    var label = opt.TryGetProperty("label", out var lProp) && lProp.ValueKind == JsonValueKind.String ? lProp.GetString() : null;
                    if (string.IsNullOrWhiteSpace(label)) continue;
                    var desc = opt.TryGetProperty("description", out var dProp) && dProp.ValueKind == JsonValueKind.String ? dProp.GetString() : null;
                    var rec = opt.TryGetProperty("recommended", out var rProp) && rProp.ValueKind == JsonValueKind.True;
                    options.Add(new AskUserOptionSpec(label, desc, rec));
                }
            }
            list.Add(new AskUserQuestionSpec(id, header, question, multi, allowCustom, options));
            idx++;
        }
        return list;
    }

    internal static string FormatAskUserPrompt(ExtensionUiRequest token)
    {
        var questions = ParseAskUserQuestions(token);
        var elevations = ParseAskUserElevations(token);
        if (questions.Count == 0 && elevations.Count == 0)
            return "ask_user: enter response JSON or text (empty/cancel to cancel).";
        var sb = new StringBuilder();
        var title = token.Payload.ValueKind == JsonValueKind.Object &&
            token.Payload.TryGetProperty("title", out var tProp) && tProp.ValueKind == JsonValueKind.String
            ? tProp.GetString() : null;
        if (!string.IsNullOrWhiteSpace(title)) sb.AppendLine(title);
        for (var qIndex = 0; qIndex < questions.Count; qIndex++)
        {
            var q = questions[qIndex];
            var prefix = string.IsNullOrWhiteSpace(q.Header) ? $"Q{qIndex + 1}" : $"Q{qIndex + 1} [{q.Header}]";
            sb.AppendLine($"{prefix}: {q.Question}");
            for (var oIndex = 0; oIndex < q.Options.Count; oIndex++)
            {
                var opt = q.Options[oIndex];
                var rec = opt.Recommended ? " (recommended)" : "";
                var desc = string.IsNullOrWhiteSpace(opt.Description) ? "" : $" - {opt.Description}";
                sb.AppendLine($"  {oIndex + 1}) {opt.Label}{rec}{desc}");
            }
            if (q.AllowCustom) sb.AppendLine("  (or enter custom text)");
        }
        for (var eIndex = 0; eIndex < elevations.Count; eIndex++)
        {
            var e = elevations[eIndex];
            var boundInfo = string.IsNullOrWhiteSpace(e.CurrentBound) ? "" : $" [{e.CurrentBound}]";
            sb.AppendLine($"E{eIndex + 1} [Elevation] {e.Title} ({e.Key}) | current={e.CurrentValue ?? "null"} lock={e.LockState}{boundInfo} | action={e.Action} value={e.RequestedValue ?? "-"} bound={e.RequestedBound ?? "-"} | risk={e.Advisory}");
            if (!string.IsNullOrWhiteSpace(e.Reason)) sb.AppendLine($"   reason: {e.Reason}");
            if (!e.Supported && !string.IsNullOrWhiteSpace(e.UnsupportedReason)) sb.AppendLine($"   unsupported: {e.UnsupportedReason}");
            sb.AppendLine($"   allowed decisions: {string.Join(" / ", e.AllowedScopes)} (default: deny)");
        }
        if (elevations.Count > 0 && questions.Count == 0)
        {
            sb.Append(elevations.Count == 1
                ? "Reply with decision (deny / session / project / global), JSON object, or 'cancel':"
                : "Reply with decisions separated by ';' (e.g. session;deny), JSON object, or 'cancel':");
            return sb.ToString();
        }
        sb.Append(questions.Count == 1 && elevations.Count == 0
            ? "Reply with option number/label, custom text, or 'cancel':"
            : "Reply with JSON object (answers + elevationDecisions), answers separated by ';', or 'cancel':");
        return sb.ToString();
    }

    internal static object ResolveAskUserSingleAnswer(AskUserQuestionSpec question, string raw)
    {
        var trimmed = raw.Trim();
        var selected = new List<string>();
        string? custom = null;
        if (question.Options.Count > 0)
        {
            var parts = question.MultiSelect
                ? trimmed.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                : [trimmed];
            var allMatched = parts.Length > 0;
            foreach (var part in parts)
            {
                if (int.TryParse(part, out var num) && num >= 1 && num <= question.Options.Count)
                {
                    var label = question.Options[num - 1].Label;
                    if (!selected.Contains(label, StringComparer.Ordinal)) selected.Add(label);
                }
                else
                {
                    var exact = question.Options.FirstOrDefault(o => string.Equals(o.Label, part, StringComparison.OrdinalIgnoreCase));
                    if (exact is not null)
                    {
                        if (!selected.Contains(exact.Label, StringComparer.Ordinal)) selected.Add(exact.Label);
                    }
                    else
                    {
                        allMatched = false;
                        break;
                    }
                }
            }
            if (!allMatched)
            {
                selected.Clear();
                if (!question.AllowCustom)
                    throw new ArgumentException($"Question '{question.Id}' requires one of its listed options ({string.Join(", ", question.Options.Select(o => o.Label))}).");
                custom = raw;
            }
        }
        else
        {
            custom = raw;
        }
        return new { questionId = question.Id, selected = selected.ToArray(), customText = custom };
    }

    internal static PiExtensionUiResponse BuildAskUserResponse(ExtensionUiRequest token, string rawValue)
    {
        var trimmed = rawValue.Trim();
        if (trimmed.Equals("cancel", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("/cancel", StringComparison.OrdinalIgnoreCase))
            return PiExtensionUiResponse.Cancel();
        if (trimmed.StartsWith('{'))
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("ask_user JSON response must be an object.");
            if (root.TryGetProperty("cancelled", out var c) && c.ValueKind == JsonValueKind.True)
                return PiExtensionUiResponse.Cancel();
            var hasAnswers = root.TryGetProperty("answers", out var answers) && answers.ValueKind == JsonValueKind.Array;
            var hasElevations = root.TryGetProperty("elevationDecisions", out var elevDecs) && elevDecs.ValueKind == JsonValueKind.Array;
            if (!hasAnswers && !hasElevations)
                throw new ArgumentException("ask_user JSON response requires 'answers', 'elevationDecisions', or 'cancelled: true'.");
            return PiExtensionUiResponse.WithValue(trimmed);
        }
        var questions = ParseAskUserQuestions(token);
        var elevations = ParseAskUserElevations(token);
        if (questions.Count == 0 && elevations.Count > 0)
        {
            var segments = rawValue.Split(';', StringSplitOptions.TrimEntries);
            if (segments.Length != elevations.Count)
                throw new ArgumentException($"ask_user has {elevations.Count} elevation(s); pass deny/session/project/global separated by ';' or JSON.");
            var decisions = elevations.Select((e, i) =>
            {
                var norm = NormalizeElevationDecision(segments[i]);
                if (!e.AllowedScopes.Contains(norm, StringComparer.OrdinalIgnoreCase))
                    throw new ArgumentException($"Decision '{norm}' is not allowed for '{e.Key}' (allowed: {string.Join(", ", e.AllowedScopes)}).");
                return new { id = e.Id, key = e.Key, decision = norm };
            }).ToArray();
            return PiExtensionUiResponse.WithValue(JsonSerializer.Serialize(new { cancelled = false, answers = Array.Empty<object>(), elevationDecisions = decisions }));
        }
        if (questions.Count == 0)
            return string.IsNullOrWhiteSpace(rawValue) ? PiExtensionUiResponse.Cancel() : PiExtensionUiResponse.WithValue(rawValue);
        if (questions.Count == 1 && elevations.Count == 0)
        {
            var ans = ResolveAskUserSingleAnswer(questions[0], rawValue);
            return PiExtensionUiResponse.WithValue(JsonSerializer.Serialize(new { cancelled = false, answers = new[] { ans } }));
        }
        var qSegments = rawValue.Split(';', StringSplitOptions.TrimEntries);
        if (qSegments.Length != questions.Count + elevations.Count)
            throw new ArgumentException($"ask_user has {questions.Count} question(s) and {elevations.Count} elevation(s); pass JSON or values separated by ';'.");
        var resolved = questions.Select((q, i) => ResolveAskUserSingleAnswer(q, qSegments[i])).ToArray();
        var elevDecisions = elevations.Select((e, i) =>
        {
            var norm = NormalizeElevationDecision(qSegments[questions.Count + i]);
            if (!e.AllowedScopes.Contains(norm, StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException($"Decision '{norm}' is not allowed for '{e.Key}' (allowed: {string.Join(", ", e.AllowedScopes)}).");
            return new { id = e.Id, key = e.Key, decision = norm };
        }).ToArray();
        return PiExtensionUiResponse.WithValue(JsonSerializer.Serialize(new
        {
            cancelled = false,
            answers = resolved,
            elevationDecisions = elevDecisions.Length > 0 ? elevDecisions : null
        }));
    }

    private static string NormalizeElevationDecision(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "d" or "n" or "no" or "0" or "deny" or "拒绝" => "deny",
        "s" or "1" or "session" or "会话" => "session",
        "p" or "2" or "project" or "项目" => "project",
        "g" or "y" or "yes" or "3" or "global" or "全局" => "global",
        var other => throw new ArgumentException($"Invalid elevation decision '{other}'. Use deny, session, project, or global.")
    };

    internal static string[] Options(ExtensionUiRequest token) => token.Payload.ValueKind == JsonValueKind.Object &&
        token.Payload.TryGetProperty("options", out var values) && values.ValueKind == JsonValueKind.Array
            ? values.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToArray() : [];
}

/// <summary>REPL tokenization: quotes group values; backslashes remain literal for Windows paths.</summary>
public static class CliCommandLine
{
    public static string[] Split(string line)
    {
        var result = new List<string>();
        var word = new StringBuilder();
        char quote = '\0'; var started = false;
        foreach (var c in line)
        {
            if (quote != '\0')
            {
                if (c == quote) quote = '\0'; else word.Append(c);
            }
            else if (c is '\'' or '"') { quote = c; started = true; }
            else if (char.IsWhiteSpace(c))
            {
                if (started) { result.Add(word.ToString()); word.Clear(); started = false; }
            }
            else { word.Append(c); started = true; }
        }
        if (quote != '\0') throw new ArgumentException("Unclosed quote.");
        if (started) result.Add(word.ToString());
        return result.ToArray();
    }
}
