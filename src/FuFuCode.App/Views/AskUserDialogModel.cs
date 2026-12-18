using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using FuFuCode.Core.Backend;

namespace FuFuCode.App;

/// <summary>
/// <c>ask_user</c> 交互问答对话框的纯状态机与应答序列化模型。
/// 与 <see cref="FuFuCode.Core.Backend.NativeCSharpChatSession"/> 的
/// <c>DispatchAskUserAsync</c> 契约严格对齐。
/// </summary>
public sealed class AskUserDialogModel
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly QuestionState[] _states;
    private readonly ElevationState[] _elevations;

    private AskUserDialogModel(string? title, QuestionState[] states, ElevationState[] elevations)
    {
        BaseTitle = string.IsNullOrWhiteSpace(title) ? "模型提问" : title.Trim();
        _states = states;
        _elevations = elevations;
    }

    public string BaseTitle { get; }

    public int QuestionCount => _states.Length;

    public int ElevationCount => _elevations.Length;

    public int TotalCount => _states.Length + _elevations.Length;

    public int ActiveIndex { get; private set; }

    public bool IsElevationPage(int index) => index >= _states.Length && index < TotalCount;

    public UserQuestionItem CurrentQuestion => _states[Math.Clamp(ActiveIndex, 0, Math.Max(0, _states.Length - 1))].Question;

    public PreparedElevation CurrentElevation => _elevations[ActiveIndex - _states.Length].Item;

    public static bool TryCreate(JsonElement payload, out AskUserDialogModel? model)
    {
        model = null;
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        string? title = payload.TryGetProperty("title", out var tProp) && tProp.ValueKind == JsonValueKind.String
            ? tProp.GetString()
            : null;

        var states = Array.Empty<QuestionState>();
        if (payload.TryGetProperty("questions", out var qArr) && qArr.ValueKind == JsonValueKind.Array && qArr.GetArrayLength() > 0)
        {
            if (ProductionToolDispatcher.TryParseAskUserRequest(payload.GetRawText(), out var parsed, out _) &&
                parsed is not null)
            {
                title ??= parsed.Title;
                states = parsed.Questions.Select(question =>
                {
                    var recommendedIndex = 0;
                    var hasRecommended = false;
                    for (var i = 0; i < question.Options.Count; i++)
                    {
                        if (question.Options[i].Recommended)
                        {
                            recommendedIndex = i;
                            hasRecommended = true;
                            break;
                        }
                    }

                    var state = new QuestionState
                    {
                        Question = question,
                        SelectedIndex = question.Options.Count > 0 ? recommendedIndex : -1,
                    };

                    if (question.MultiSelect && hasRecommended)
                    {
                        for (var i = 0; i < question.Options.Count; i++)
                        {
                            if (question.Options[i].Recommended)
                            {
                                state.CheckedIndices.Add(i);
                            }
                        }
                    }

                    return state;
                }).ToArray();
            }
        }

        var elevations = ParsePreparedElevations(payload)
            .Select(item => new ElevationState { Item = item, Decision = "deny" })
            .ToArray();

        if (states.Length == 0 && elevations.Length == 0)
        {
            return false;
        }

        title ??= states.Length == 0 ? "权限提权确认" : null;
        model = new AskUserDialogModel(title, states, elevations);
        return true;
    }

    public static IReadOnlyList<PreparedElevation> ParsePreparedElevations(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("elevations", out var arr) ||
            arr.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<PreparedElevation>(arr.GetArrayLength());
        foreach (var e in arr.EnumerateArray())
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
            var supported = !e.TryGetProperty("supported", out var sup) || sup.ValueKind != JsonValueKind.False;
            list.Add(new PreparedElevation(
                Id: id,
                Key: key,
                Title: S("title") ?? key,
                Action: S("action") ?? "grant",
                RequestedValue: S("requestedValue"),
                RequestedBound: S("requestedBound"),
                CurrentValue: S("currentValue"),
                LockState: S("lockState") ?? "Free",
                CurrentBound: S("currentBound"),
                LockLayer: S("lockLayer"),
                LockSetBy: S("lockSetBy"),
                Advisory: S("advisory") ?? "AskHuman",
                Reason: S("reason"),
                SuggestedScope: S("suggestedScope") ?? "session",
                AllowedScopes: scopes,
                Supported: supported,
                UnsupportedReason: S("unsupportedReason")));
        }
        return list;
    }

    public static string ScopeLabel(string scope, string? action = null) => scope.ToLowerInvariant() switch
    {
        "session" => "仅本会话允许（不改动全局配置）",
        "project" => "本项目授权/调整（写入项目层）",
        "global" => action == "widen" ? "全局永久调整范围锁并生效" : "全局永久解锁并授权",
        _ => "拒绝（保持现状）",
    };

    public static string AdvisoryLabel(string advisory) => advisory switch
    {
        "Safe" => "无风险",
        "Risky" => "有风险（扩大影响面）",
        "ExplicitInstructionOnly" => "高敏感（仅明确指示时改）",
        _ => "建议人类确认",
    };

    public string DialogTitleFor(int index)
    {
        var idx = Math.Clamp(index, 0, Math.Max(0, TotalCount - 1));
        return TotalCount > 1
            ? $"{BaseTitle}（{idx + 1}/{TotalCount}）"
            : BaseTitle;
    }

    public string TabLabel(int index)
    {
        if (IsElevationPage(index))
        {
            var e = _elevations[index - _states.Length].Item;
            return $"提权：{e.Title}";
        }
        var question = _states[index].Question;
        if (!string.IsNullOrWhiteSpace(question.Header))
        {
            return question.Header!.Trim();
        }

        return $"问题 {index + 1}";
    }

    public bool IsAnswered(int index)
    {
        if (IsElevationPage(index))
            return _elevations[index - _states.Length].Touched;
        var state = _states[index];
        if (!string.IsNullOrWhiteSpace(state.CustomText))
        {
            return true;
        }

        if (state.Question.Options.Count == 0)
        {
            return false;
        }

        return state.Question.MultiSelect ? state.CheckedIndices.Count > 0 : state.Touched;
    }

    public bool SelectQuestion(int index)
    {
        if (index < 0 || index >= TotalCount || index == ActiveIndex)
        {
            return false;
        }

        ActiveIndex = index;
        return true;
    }

    public string GetElevationDecision(int pageIndex) => _elevations[pageIndex - _states.Length].Decision;

    public void SetElevationDecision(int pageIndex, string decision)
    {
        var st = _elevations[pageIndex - _states.Length];
        st.Decision = decision;
        st.Touched = true;
    }

    public bool MovePrevious() => SelectQuestion(ActiveIndex - 1);

    public bool MoveNext() => SelectQuestion(ActiveIndex + 1);

    public int GetSelectedIndex(int index) => _states[index].SelectedIndex;

    public bool IsCustomSelected(int index)
    {
        var state = _states[index];
        return !state.Question.MultiSelect &&
               state.Question.Options.Count > 0 &&
               state.Question.AllowCustom &&
               state.SelectedIndex == state.Question.Options.Count;
    }

    public void SelectOption(int questionIndex, int optionIndex)
    {
        var state = _states[questionIndex];
        var max = state.Question.AllowCustom
            ? state.Question.Options.Count
            : state.Question.Options.Count - 1;
        if (optionIndex < 0 || optionIndex > max)
        {
            return;
        }

        state.SelectedIndex = optionIndex;
        state.Touched = true;
    }

    public bool IsChecked(int questionIndex, int optionIndex) =>
        _states[questionIndex].CheckedIndices.Contains(optionIndex);

    public void SetChecked(int questionIndex, int optionIndex, bool isChecked)
    {
        var state = _states[questionIndex];
        if (optionIndex < 0 || optionIndex >= state.Question.Options.Count)
        {
            return;
        }

        if (isChecked)
        {
            state.CheckedIndices.Add(optionIndex);
        }
        else
        {
            state.CheckedIndices.Remove(optionIndex);
        }

        state.Touched = true;
    }

    public string GetCustomText(int questionIndex) => _states[questionIndex].CustomText;

    public bool SetCustomText(int questionIndex, string? text)
    {
        var state = _states[questionIndex];
        state.CustomText = text ?? string.Empty;
        var switchedToCustom = false;
        if (!string.IsNullOrWhiteSpace(state.CustomText))
        {
            state.Touched = true;
            if (!state.Question.MultiSelect &&
                state.Question.Options.Count > 0 &&
                state.Question.AllowCustom &&
                state.SelectedIndex != state.Question.Options.Count)
            {
                state.SelectedIndex = state.Question.Options.Count;
                switchedToCustom = true;
            }
        }

        return switchedToCustom;
    }

    public UserQuestionItem QuestionAt(int index) => _states[index].Question;

    public string BuildResponseJson()
    {
        var answers = _states.Select(state =>
        {
            var question = state.Question;
            var selected = new List<string>();
            var customText = string.IsNullOrWhiteSpace(state.CustomText)
                ? null
                : state.CustomText.Trim();

            if (question.Options.Count > 0)
            {
                if (question.MultiSelect)
                {
                    foreach (var optionIndex in state.CheckedIndices.OrderBy(i => i))
                    {
                        if (optionIndex >= 0 && optionIndex < question.Options.Count)
                        {
                            selected.Add(question.Options[optionIndex].Label);
                        }
                    }
                }
                else if (state.SelectedIndex >= 0 && state.SelectedIndex < question.Options.Count)
                {
                    selected.Add(question.Options[state.SelectedIndex].Label);
                }
            }

            return new
            {
                questionId = question.Id,
                selected,
                customText,
            };
        }).ToArray();

        var elevationDecisions = _elevations.Select(e => new
        {
            id = e.Item.Id,
            key = e.Item.Key,
            decision = e.Decision,
        }).ToArray();

        return JsonSerializer.Serialize(new
        {
            cancelled = false,
            answers,
            elevationDecisions = elevationDecisions.Length > 0 ? elevationDecisions : null,
        }, JsonOptions);
    }

    private sealed class QuestionState
    {
        public required UserQuestionItem Question { get; init; }
        public int SelectedIndex { get; set; }
        public HashSet<int> CheckedIndices { get; } = [];
        public string CustomText { get; set; } = string.Empty;
        public bool Touched { get; set; }
    }

    private sealed class ElevationState
    {
        public required PreparedElevation Item { get; init; }
        public string Decision { get; set; } = "deny";
        public bool Touched { get; set; }
    }
}
