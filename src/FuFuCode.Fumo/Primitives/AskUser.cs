using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FuFuCode.Core.Backend;

/// <summary>One selectable choice in an <c>ask_user</c> interactive question.</summary>
public sealed record UserQuestionOption(
    string Label,
    string? Description = null,
    bool Recommended = false);

/// <summary>One structured question presented by the <c>ask_user</c> primitive.</summary>
public sealed record UserQuestionItem(
    string Id,
    string? Header,
    string Question,
    IReadOnlyList<UserQuestionOption> Options,
    bool MultiSelect = false,
    bool AllowCustom = true);

/// <summary>One structured permission elevation request bundled into <c>ask_user</c>.</summary>
public sealed record UserElevationRequest(
    string Id,
    string Key,
    string Action = "grant",
    string? Value = null,
    string? Bound = null,
    string? Reason = null,
    string? Scope = null);

/// <summary>Host-agnostic interactive Q&amp;A request issued by the <c>ask_user</c> primitive.</summary>
public sealed record UserQuestionRequest(
    string? Title,
    IReadOnlyList<UserQuestionItem> Questions)
{
    /// <summary>Optional structured permission elevation requests approved by human UI.</summary>
    public IReadOnlyList<UserElevationRequest>? Elevations { get; init; }

    // The correlation key is supplied by the dispatcher, never parsed from model arguments.
    [System.Text.Json.Serialization.JsonIgnore]
    public string? CallId { get; init; }
}

/// <summary>Structured answer for one <c>ask_user</c> question.</summary>
public sealed record UserQuestionAnswer(
    string QuestionId,
    IReadOnlyList<string> Selected,
    string? CustomText = null);

/// <summary>Structured human response returned from a host TUI/GUI Q&amp;A component.</summary>
public sealed record UserQuestionResponse(
    bool Cancelled,
    IReadOnlyList<UserQuestionAnswer> Answers,
    string? Note = null)
{
    public ToolSuspension? Suspension { get; init; }

    /// <summary>Raw human elevation decisions parsed from UI response payload.</summary>
    public IReadOnlyList<ElevationDecision>? ElevationDecisions { get; init; }

    /// <summary>Host-executed elevation apply results returned to the model.</summary>
    public IReadOnlyList<ElevationApplyResult>? ElevationResults { get; init; }
}

public sealed partial class ProductionToolDispatcher
{
    public const string AskUserToolName = "ask_user";
    private const int MaxAskUserQuestions = 10;
    private const int MaxAskUserElevations = 8;
    private const int MaxAskUserOptions = 20;
    private static readonly JsonSerializerOptions AskUserJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// Host-injected interactive Q&amp;A callback. Wired by <c>NativeCSharpChatSession</c> to the
    /// session UI request channel so TUI/GUI hosts can render native interactive components while
    /// keeping FUMO completely UI-agnostic. A host may return a durable K1 suspension instead.
    /// </summary>
    public Func<UserQuestionRequest, CancellationToken, Task<UserQuestionResponse>>? AskUserHandler { get; set; }

    private static readonly Primitive AskUser = new(new(new(AskUserToolName,
            "发起结构化交互提问（单选/多选/自由输入，1–10 题）与/或权限提权确认（elevations，1–8 项；人类批准后宿主直接提权/解锁/放宽并立即生效，未获批绝不变更）。",
            """
            {
                "type": "object",
                "properties": {
                    "title": { "type": "string", "description": "简短标题" },
                    "questions": {
                        "type": "array",
                        "minItems": 0,
                        "maxItems": 10,
                        "description": "问题列表（0–10 题；未传 elevations 时至少 1 题）",
                        "items": {
                            "type": "object",
                            "properties": {
                                "id": { "type": "string", "description": "问题 ID（默认 q1..qN）" },
                                "header": { "type": "string", "description": "短页签标签" },
                                "question": { "type": "string", "description": "问题正文（支持 prompt/text）" },
                                "options": {
                                    "type": "array",
                                    "maxItems": 20,
                                    "description": "候选项（对象或字符串，空则为自由输入）",
                                    "items": {
                                        "type": "object",
                                        "properties": {
                                            "label": { "type": "string", "description": "选项名（支持 title/name）" },
                                            "description": { "type": "string", "description": "补充说明" },
                                            "recommended": { "type": "boolean", "description": "是否推荐" }
                                        },
                                        "required": ["label"]
                                    }
                                },
                                "multi_select": { "type": "boolean", "description": "true 允许多选，默认 false" },
                                "allow_custom": { "type": "boolean", "description": "true 允许自定义输入，默认 true" }
                            },
                            "required": ["question"]
                        }
                    },
                    "elevations": {
                        "type": "array",
                        "minItems": 1,
                        "maxItems": 8,
                        "description": "可选：结构化提权请求列表（人类批准后由宿主直接生效：拒绝/仅本会话/本项目/全局永久）",
                        "items": {
                            "type": "object",
                            "properties": {
                                "id": { "type": "string", "description": "请求 ID（默认 e1..eN）" },
                                "key": { "type": "string", "description": "CapabilityRegistry 权限键（如 fumo.model-grant.saveproject / session.approval / fumo.command-timeout / ui.sidebar.scripts / ext.<id>）" },
                                "action": { "type": "string", "enum": ["grant", "unlock", "widen"], "description": "grant=授权/改值并必要时解锁（默认）；unlock=解除开关锁；widen=调整/解除范围锁" },
                                "value": { "description": "目标新值（grant 时可选；支持布尔/数字/字符串/数组）" },
                                "bound": { "description": "目标范围锁边界（widen 时可选；JSON 对象或 min..max / enum:a,b）" },
                                "scope": { "type": "string", "enum": ["session", "project", "global"], "description": "建议生效范围（默认 session，人类可在界面自行调整或拒绝）" },
                                "reason": { "type": "string", "description": "申请提权的原因说明" }
                            },
                            "required": ["key"]
                        }
                    }
                }
            }
            """), ToolEffect.Session)
        {
            MaxResultChars = 16 * 1024,
            Suspendable = true,
            CustomClaim = static (_, _) => new("ui", ResourceAccess.Exclusive),
        },
        static (d, c, t) => d.ExecuteAskUserAsync(c, t));

    private async Task<PureToolResult> ExecuteAskUserAsync(PureToolCall call, CancellationToken cancellationToken)
    {
        if (!TryParseAskUserRequest(call.ArgumentsJson, out var request, out var parseError))
            return new PureToolResult(call.Id, false, parseError);

        var handler = AskUserHandler;
        if (handler is null)
        {
            return new PureToolResult(call.Id, false,
                "当前运行环境没有问答入口。请改用文字提问；不能把未答复视为同意。");
        }

        UserQuestionResponse response;
        try
        {
            using var pause = InvocationDeadline.Active?.Suspend();
            response = await handler(request! with { CallId = call.Id }, cancellationToken)
                .WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new PureToolResult(call.Id, false, $"交互式问答调用失败：{ex.Message}");
        }

        if (response.Suspension is { } wait)
            return new PureToolResult(call.Id, true, "等待答复。") { Suspension = wait };

        if (response.Cancelled)
        {
            var cancelJson = JsonSerializer.Serialize(new
            {
                status = "cancelled",
                message = string.IsNullOrWhiteSpace(response.Note)
                    ? "用户取消了交互式问答。请不要立即重复弹出相同问题，可直接向用户说明或按安全默认继续。"
                    : response.Note
            }, AskUserJsonOptions);
            return new PureToolResult(call.Id, true, cancelJson);
        }

        var answerById = response.Answers.ToDictionary(a => a.QuestionId, StringComparer.OrdinalIgnoreCase);
        var formattedAnswers = request!.Questions.Select(q =>
        {
            answerById.TryGetValue(q.Id, out var ans);
            var selected = ans?.Selected?.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray() ?? [];
            var custom = string.IsNullOrWhiteSpace(ans?.CustomText) ? null : ans!.CustomText!.Trim();
            return new
            {
                id = q.Id,
                header = q.Header,
                question = q.Question,
                selected,
                customText = custom
            };
        }).ToArray();

        var elevationResults = response.ElevationResults?.Select(r => new
        {
            id = r.Id,
            key = r.Key,
            decision = r.Decision.ToString().ToLowerInvariant(),
            applied = r.Applied,
            message = r.Message
        }).ToArray();

        var resultJson = JsonSerializer.Serialize(new
        {
            status = "answered",
            title = request.Title,
            answers = formattedAnswers,
            elevationResults,
            note = string.IsNullOrWhiteSpace(response.Note) ? null : response.Note
        }, AskUserJsonOptions);
        return new PureToolResult(call.Id, true, resultJson);
    }

    public static bool TryParseAskUserRequest(string argumentsJson, out UserQuestionRequest? request, out string error)
    {
        request = null;
        error = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "工具参数必须是 JSON 对象。";
                return false;
            }

            string? title = null;
            if (root.TryGetProperty("title", out var titleElem) && titleElem.ValueKind != JsonValueKind.Null)
            {
                if (titleElem.ValueKind != JsonValueKind.String)
                {
                    error = "参数 'title' 必须是字符串。";
                    return false;
                }
                var trimmed = titleElem.GetString()?.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    if (trimmed.Length > 200)
                    {
                        error = "参数 'title' 过长，最多 200 字符。";
                        return false;
                    }
                    title = trimmed;
                }
            }

            var hasQuestions = root.TryGetProperty("questions", out var questionsElem) && questionsElem.ValueKind != JsonValueKind.Null;
            if (hasQuestions && questionsElem.ValueKind != JsonValueKind.Array)
            {
                error = "参数 'questions' 必须是数组。";
                return false;
            }

            var qCount = hasQuestions ? questionsElem.GetArrayLength() : 0;
            if (qCount > MaxAskUserQuestions)
            {
                error = $"参数 'questions' 最多允许 {MaxAskUserQuestions} 个问题（当前：{qCount}）。";
                return false;
            }

            var elevations = new List<UserElevationRequest>();
            if (root.TryGetProperty("elevations", out var elevElem) && elevElem.ValueKind != JsonValueKind.Null)
            {
                if (elevElem.ValueKind != JsonValueKind.Array)
                {
                    error = "参数 'elevations' 必须是数组。";
                    return false;
                }
                if (elevElem.GetArrayLength() > MaxAskUserElevations)
                {
                    error = $"参数 'elevations' 最多允许 {MaxAskUserElevations} 项提权请求（当前：{elevElem.GetArrayLength()}）。";
                    return false;
                }
                var seenElevIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var elevIndex = 0;
                foreach (var item in elevElem.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        error = $"elevations[{elevIndex}] 必须是 JSON 对象。";
                        return false;
                    }
                    if (!ToolJsonArgs.TryGetOptionalString(item, out var keyText, out var keyErr, trim: true, "key") ||
                        string.IsNullOrEmpty(keyText))
                    {
                        error = string.IsNullOrEmpty(keyErr)
                            ? $"elevations[{elevIndex}] 缺少非空 'key' 字符串。"
                            : $"elevations[{elevIndex}] {keyErr}";
                        return false;
                    }
                    var rawId = ReadOptionalString(item, "id");
                    var eId = string.IsNullOrWhiteSpace(rawId) ? $"e{elevIndex + 1}" : rawId.Trim();
                    if (!seenElevIds.Add(eId)) eId = $"{eId}_{elevIndex + 1}";

                    var actionText = (ReadOptionalString(item, "action") ?? "grant").Trim().ToLowerInvariant();
                    if (actionText is not ("grant" or "unlock" or "widen"))
                    {
                        error = $"elevations[{elevIndex}].action 必须为 grant、unlock 或 widen。";
                        return false;
                    }

                    string? valText = null;
                    if (item.TryGetProperty("value", out var vElem) && vElem.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                    {
                        valText = vElem.ValueKind == JsonValueKind.String ? vElem.GetString() : vElem.GetRawText();
                    }

                    string? boundText = null;
                    if (item.TryGetProperty("bound", out var bElem) && bElem.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                    {
                        boundText = bElem.ValueKind == JsonValueKind.String ? bElem.GetString() : bElem.GetRawText();
                    }

                    var reason = ReadOptionalString(item, "reason")?.Trim();
                    if (!string.IsNullOrEmpty(reason) && reason.Length > 600)
                        reason = reason[..600];

                    var scope = ReadOptionalString(item, "scope")?.Trim().ToLowerInvariant();
                    if (scope is not (null or "" or "session" or "project" or "global"))
                    {
                        error = $"elevations[{elevIndex}].scope 必须为 session、project 或 global。";
                        return false;
                    }

                    elevations.Add(new UserElevationRequest(
                        eId, keyText, actionText, valText, boundText,
                        string.IsNullOrEmpty(reason) ? null : reason,
                        string.IsNullOrEmpty(scope) ? null : scope));
                    elevIndex++;
                }
            }

            if (qCount == 0 && elevations.Count == 0)
            {
                error = "缺少必需参数 'questions' 或 'elevations'（至少提供其一）。";
                return false;
            }

            var questions = new List<UserQuestionItem>(qCount);
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var index = 0;
            if (hasQuestions) foreach (var item in questionsElem.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    error = $"questions[{index}] 必须是 JSON 对象。";
                    return false;
                }

                if (!ToolJsonArgs.TryGetOptionalString(item, out var questionText, out var qErr, trim: true, "question", "prompt", "text"))
                {
                    error = $"questions[{index}] {qErr}";
                    return false;
                }
                if (string.IsNullOrEmpty(questionText))
                {
                    error = $"questions[{index}] 缺少非空 'question' 字符串。";
                    return false;
                }
                if (questionText.Length > 2000)
                {
                    error = $"questions[{index}].question 过长，最多 2000 字符。";
                    return false;
                }

                var rawId = ReadOptionalString(item, "id");
                var id = string.IsNullOrWhiteSpace(rawId) ? $"q{index + 1}" : rawId.Trim();
                if (!seenIds.Add(id))
                    id = $"{id}_{index + 1}";

                var header = ReadOptionalString(item, "header")?.Trim();
                if (!string.IsNullOrEmpty(header) && header.Length > 40)
                    header = header[..40];

                var multiSelect = ReadOptionalBool(item, "multi_select")
                    ?? ReadOptionalBool(item, "multiSelect")
                    ?? ReadOptionalBool(item, "is_multi_select")
                    ?? false;

                var allowCustom = ReadOptionalBool(item, "allow_custom")
                    ?? ReadOptionalBool(item, "allowCustom")
                    ?? true;

                var options = new List<UserQuestionOption>();
                if (item.TryGetProperty("options", out var optsElem) && optsElem.ValueKind != JsonValueKind.Null)
                {
                    if (optsElem.ValueKind != JsonValueKind.Array)
                    {
                        error = $"questions[{index}].options 必须是数组。";
                        return false;
                    }
                    if (optsElem.GetArrayLength() > MaxAskUserOptions)
                    {
                        error = $"questions[{index}].options 最多允许 {MaxAskUserOptions} 个选项。";
                        return false;
                    }
                    var optIndex = 0;
                    foreach (var opt in optsElem.EnumerateArray())
                    {
                        if (opt.ValueKind == JsonValueKind.String)
                        {
                            var strLabel = opt.GetString()?.Trim();
                            if (!string.IsNullOrEmpty(strLabel))
                                options.Add(new UserQuestionOption(strLabel));
                        }
                        else if (opt.ValueKind == JsonValueKind.Object)
                        {
                            if (!ToolJsonArgs.TryGetOptionalString(opt, out var label, out var labelErr, trim: true, "label", "title", "name"))
                            {
                                error = $"questions[{index}].options[{optIndex}] {labelErr}";
                                return false;
                            }
                            if (string.IsNullOrEmpty(label))
                            {
                                error = $"questions[{index}].options[{optIndex}] 缺少非空 'label'。";
                                return false;
                            }
                            if (label.Length > 300)
                            {
                                error = $"questions[{index}].options[{optIndex}].label 过长，最多 300 字符。";
                                return false;
                            }
                            var desc = ReadOptionalString(opt, "description")?.Trim();
                            if (!string.IsNullOrEmpty(desc) && desc.Length > 600)
                                desc = desc[..600];
                            var recommended = ReadOptionalBool(opt, "recommended") ?? false;
                            options.Add(new UserQuestionOption(label, string.IsNullOrEmpty(desc) ? null : desc, recommended));
                        }
                        else
                        {
                            error = $"questions[{index}].options[{optIndex}] 必须是对象或字符串。";
                            return false;
                        }
                        optIndex++;
                    }
                }

                questions.Add(new UserQuestionItem(id, string.IsNullOrEmpty(header) ? null : header, questionText, options, multiSelect, allowCustom));
                index++;
            }

            request = new UserQuestionRequest(title, questions)
            {
                Elevations = elevations.Count > 0 ? elevations : null
            };
            return true;
        }
        catch (JsonException ex)
        {
            error = $"参数 JSON 解析失败：{ex.Message}";
            return false;
        }
    }

    private static string? ReadOptionalString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static bool? ReadOptionalBool(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop)
            ? prop.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            }
            : null;
}
