using System.Text.Encodings.Web;
using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fui;

/// <summary>
/// Interactive multi-question TUI component for the FUMO <c>ask_user</c> primitive tool
/// (modeled after Claude Code / OMP / Codex interactive user prompts: question tabs,
/// single-select radio + multi-select checkbox with descriptions and recommended badges,
/// inline free-text "其他（自定义输入）", full keyboard + mouse navigation).
/// </summary>
internal static class FuiAskUserDialog
{
    private const string ChoiceFieldId = "choice";
    private const string CustomFieldId = "custom";
    private const string CustomOptionValue = "__fui_custom__";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private sealed class QuestionState
    {
        public required UserQuestionItem Question { get; init; }
        public int SelectedIndex { get; set; }
        public HashSet<int> CheckedIndices { get; } = [];
        public string CustomText { get; set; } = "";
        public bool Touched { get; set; }
    }

    private sealed class ElevationItem
    {
        public required string Id { get; init; }
        public required string Key { get; init; }
        public required string Title { get; init; }
        public required string Action { get; init; }
        public string? RequestedValue { get; init; }
        public string? RequestedBound { get; init; }
        public string? CurrentValue { get; init; }
        public required string LockState { get; init; }
        public string? CurrentBound { get; init; }
        public string? LockLayer { get; init; }
        public string? LockSetBy { get; init; }
        public required string Advisory { get; init; }
        public string? Reason { get; init; }
        public required string SuggestedScope { get; init; }
        public required IReadOnlyList<string> AllowedScopes { get; init; }
        public bool Supported { get; init; } = true;
        public string? UnsupportedReason { get; init; }
        public string Decision { get; set; } = "deny";
        public bool Touched { get; set; }
    }

    private static List<ElevationItem> ParseElevations(string payloadJson)
    {
        var list = new List<ElevationItem>();
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("elevations", out var arr) ||
                arr.ValueKind != JsonValueKind.Array)
                return list;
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
                list.Add(new ElevationItem
                {
                    Id = id,
                    Key = key,
                    Title = S("title") ?? key,
                    Action = S("action") ?? "grant",
                    RequestedValue = S("requestedValue"),
                    RequestedBound = S("requestedBound"),
                    CurrentValue = S("currentValue"),
                    LockState = S("lockState") ?? "Free",
                    CurrentBound = S("currentBound"),
                    LockLayer = S("lockLayer"),
                    LockSetBy = S("lockSetBy"),
                    Advisory = S("advisory") ?? "AskHuman",
                    Reason = S("reason"),
                    SuggestedScope = S("suggestedScope") ?? "session",
                    AllowedScopes = scopes,
                    Supported = !e.TryGetProperty("supported", out var sup) || sup.ValueKind != JsonValueKind.False,
                    UnsupportedReason = S("unsupportedReason")
                });
            }
        }
        catch (JsonException) { }
        return list;
    }

    internal static FuiDialog? TryCreate(
        TuiEvent.DialogRequest request,
        Action<PiExtensionUiResponse> respond)
    {
        if (string.IsNullOrWhiteSpace(request.PayloadJson)) return null;
        string? parsedTitle = null;
        QuestionState[] states = [];
        if (ProductionToolDispatcher.TryParseAskUserRequest(request.PayloadJson, out var parsed, out _) && parsed is not null)
        {
            parsedTitle = parsed.Title;
            states = parsed.Questions.Select(q =>
            {
                var recIdx = 0;
                for (var i = 0; i < q.Options.Count; i++)
                {
                    if (q.Options[i].Recommended)
                    {
                        recIdx = i;
                        break;
                    }
                }
                var st = new QuestionState { Question = q, SelectedIndex = recIdx };
                if (q.MultiSelect && q.Options.Count > 0 && q.Options[recIdx].Recommended)
                    st.CheckedIndices.Add(recIdx);
                return st;
            }).ToArray();
        }
        var elevations = ParseElevations(request.PayloadJson);
        var totalPages = states.Length + elevations.Count;
        if (totalPages == 0) return null;

        var activeIndex = 0;
        FuiDialog? dialog = null;

        bool IsElevPage(int idx) => idx >= states.Length && idx < totalPages;

        void CaptureCurrentPage()
        {
            if (dialog is null) return;
            if (IsElevPage(activeIndex))
            {
                var elev = elevations[activeIndex - states.Length];
                var cf = dialog.FindField(ChoiceFieldId);
                if (cf is not null && cf.SelectedIndex >= 0 && cf.SelectedIndex < elev.AllowedScopes.Count)
                {
                    elev.Decision = elev.AllowedScopes[cf.SelectedIndex];
                    elev.Touched = true;
                }
                return;
            }
            var st = states[activeIndex];
            var choiceField = dialog.FindField(ChoiceFieldId);
            if (choiceField is not null)
            {
                if (st.Question.MultiSelect)
                {
                    st.CheckedIndices.Clear();
                    foreach (var idx in choiceField.CheckedIndices)
                        st.CheckedIndices.Add(idx);
                    if (st.CheckedIndices.Count > 0) st.Touched = true;
                }
                else
                {
                    st.SelectedIndex = choiceField.SelectedIndex;
                    st.Touched = true;
                }
            }
            var customField = dialog.FindField(CustomFieldId);
            if (customField is not null)
            {
                st.CustomText = customField.TextValue;
                if (!string.IsNullOrWhiteSpace(st.CustomText)) st.Touched = true;
            }
        }

        string BuildTitle(int idx)
        {
            var baseTitle = !string.IsNullOrWhiteSpace(parsedTitle)
                ? parsedTitle!
                : states.Length == 0 ? "权限提权确认" : "模型提问";
            return totalPages > 1
                ? $"{baseTitle} · {idx + 1}/{totalPages}"
                : baseTitle;
        }

        string SubtitleAt(int idx) => IsElevPage(idx)
            ? $"权限提权确认 · {elevations[idx - states.Length].Key}"
            : SubtitleFor(states[idx]);

        FuiDialogTab[]? BuildTabs()
        {
            if (totalPages <= 1) return null;
            var tabs = new List<FuiDialogTab>(totalPages);
            for (var idx = 0; idx < states.Length; idx++)
            {
                var st = states[idx];
                var tabLabel = !string.IsNullOrWhiteSpace(st.Question.Header)
                    ? st.Question.Header!
                    : TerminalText.Clip(TerminalText.SingleLine(st.Question.Question), 12);
                tabs.Add(new FuiDialogTab(st.Question.Id, tabLabel, Completed: IsAnswered(st)));
            }
            for (var ei = 0; ei < elevations.Count; ei++)
            {
                var elev = elevations[ei];
                tabs.Add(new FuiDialogTab(elev.Id, TerminalText.Clip("提权:" + elev.Title, 14), Completed: elev.Touched));
            }
            return tabs.ToArray();
        }

        (List<FuiDialogField> Fields, List<FuiDialogButton> Buttons, string FooterHint) BuildPage(int idx)
        {
            if (IsElevPage(idx))
            {
                var elev = elevations[idx - states.Length];
                var lockDesc = elev.LockState switch
                {
                    "Locked" => $"已锁定（开关锁 · {elev.LockLayer ?? "global"}/{elev.LockSetBy ?? "human"}）",
                    "Bounded" => $"范围受限 [{elev.CurrentBound}]（范围锁 · {elev.LockLayer ?? "global"}/{elev.LockSetBy ?? "human"}）",
                    _ => "未锁定",
                };
                var actionDesc = elev.Action switch
                {
                    "unlock" => "解除开关锁",
                    "widen" => string.IsNullOrWhiteSpace(elev.RequestedBound) ? "解除范围锁" : $"调整范围锁 → {elev.RequestedBound}",
                    _ => string.IsNullOrWhiteSpace(elev.RequestedValue) ? "授予权限" : $"授权/设为 → {elev.RequestedValue}",
                };
                var noteLines = new List<string>
                {
                    $"权限：{elev.Title} ({elev.Key})",
                    $"当前值：{elev.CurrentValue ?? "（无）"} · 锁态：{lockDesc}",
                    $"请求：{actionDesc} · 风险：{elev.Advisory}"
                };
                if (!string.IsNullOrWhiteSpace(elev.Reason)) noteLines.Add($"原因：{elev.Reason}");
                if (!elev.Supported && !string.IsNullOrWhiteSpace(elev.UnsupportedReason)) noteLines.Add($"不可提权：{elev.UnsupportedReason}");

                var opts = elev.AllowedScopes.Select((s, i) => new FuiDialogOption(
                    s,
                    $"{i + 1}. {ElevationScopeLabel(s, elev.Action)}",
                    Recommended: elev.Supported && string.Equals(s, elev.SuggestedScope, StringComparison.OrdinalIgnoreCase))).ToArray();
                var selectedIdx = 0;
                for (var i = 0; i < elev.AllowedScopes.Count; i++)
                    if (string.Equals(elev.AllowedScopes[i], elev.Decision, StringComparison.OrdinalIgnoreCase))
                    { selectedIdx = i; break; }

                var eFields = new List<FuiDialogField>
                {
                    FuiDialogField.Note("elevation", string.Join('\n', noteLines)),
                    FuiDialogField.Radio(ChoiceFieldId, "请选择授权范围（默认为拒绝）：", opts, selectedIdx,
                        onLiveChange: f =>
                        {
                            if (f.SelectedIndex >= 0 && f.SelectedIndex < elev.AllowedScopes.Count)
                            {
                                elev.Decision = elev.AllowedScopes[f.SelectedIndex];
                                elev.Touched = true;
                            }
                        })
                };
                var eButtons = new List<FuiDialogButton>(4);
                if (totalPages == 1)
                {
                    eButtons.Add(new("submit", "确认并应用", Primary: true));
                    eButtons.Add(new("cancel", "取消"));
                }
                else
                {
                    if (idx > 0) eButtons.Add(new("prev", "← 上一项"));
                    if (idx < totalPages - 1)
                    {
                        eButtons.Add(new("next", "下一项 →", Primary: true));
                        eButtons.Add(new("submit", "提交全部"));
                    }
                    else
                    {
                        eButtons.Add(new("submit", "确认并应用", Primary: true));
                    }
                    eButtons.Add(new("cancel", "取消"));
                }
                return (eFields, eButtons, "↑↓ / 数字键选择授权范围（默认拒绝）· Enter 确认 · Esc 取消");
            }

            var st = states[idx];
            var q = st.Question;
            var fields = new List<FuiDialogField>(4)
            {
                FuiDialogField.Note("question", q.Question)
            };

            if (q.Options.Count > 0)
            {
                var opts = new List<FuiDialogOption>(q.Options.Count + (q.AllowCustom ? 1 : 0));
                for (var i = 0; i < q.Options.Count; i++)
                {
                    var o = q.Options[i];
                    opts.Add(new FuiDialogOption(
                        o.Label,
                        $"{i + 1}. {o.Label}",
                        Description: o.Description,
                        Recommended: o.Recommended));
                }
                if (q.AllowCustom)
                {
                    opts.Add(new FuiDialogOption(
                        CustomOptionValue,
                        $"{q.Options.Count + 1}. ✎ 其他（在下方输入自定义回答）",
                        Description: "选中此项并在下方输入框填写你的自定义说明"));
                }

                if (q.MultiSelect)
                {
                    fields.Add(FuiDialogField.Checkbox(
                        ChoiceFieldId,
                        "可多选（Space 勾选 · 数字键快速切换）：",
                        opts,
                        st.CheckedIndices,
                        onLiveChange: f =>
                        {
                            st.CheckedIndices.Clear();
                            foreach (var c in f.CheckedIndices) st.CheckedIndices.Add(c);
                            st.Touched = true;
                        }));
                }
                else
                {
                    fields.Add(FuiDialogField.Radio(
                        ChoiceFieldId,
                        "请选择一项（↑↓ / 数字键 / 双击选项确认）：",
                        opts,
                        Math.Clamp(st.SelectedIndex, 0, opts.Count - 1),
                        onLiveChange: f =>
                        {
                            st.SelectedIndex = f.SelectedIndex;
                            st.Touched = true;
                        }));
                }

                if (q.AllowCustom)
                {
                    fields.Add(FuiDialogField.TextInput(
                        CustomFieldId,
                        "自定义回答 / 补充说明（可选）：",
                        st.CustomText,
                        placeholder: "输入自定义回答或额外约束…",
                        multiline: false,
                        onLiveChange: f =>
                        {
                            st.CustomText = f.TextValue;
                            if (!string.IsNullOrWhiteSpace(f.TextValue))
                            {
                                st.Touched = true;
                                if (!q.MultiSelect && dialog?.FindField(ChoiceFieldId) is { } cf && cf.Options.Count > q.Options.Count)
                                {
                                    cf.SelectedIndex = q.Options.Count;
                                    st.SelectedIndex = q.Options.Count;
                                }
                            }
                        }));
                }
            }
            else
            {
                fields.Add(FuiDialogField.TextInput(
                    CustomFieldId,
                    "请输入你的回答：",
                    st.CustomText,
                    placeholder: "输入回答后按 Enter 提交",
                    multiline: false,
                    onLiveChange: f =>
                    {
                        st.CustomText = f.TextValue;
                        if (!string.IsNullOrWhiteSpace(f.TextValue)) st.Touched = true;
                    }));
            }

            var buttons = new List<FuiDialogButton>(4);
            if (totalPages == 1)
            {
                buttons.Add(new("submit", "提交回答", Primary: true));
                buttons.Add(new("cancel", "取消"));
            }
            else
            {
                var isLast = idx == totalPages - 1;
                if (idx > 0)
                    buttons.Add(new("prev", "← 上一项"));
                if (!isLast)
                {
                    buttons.Add(new("next", "下一项 →", Primary: true));
                    buttons.Add(new("submit", "提交全部"));
                }
                else
                {
                    buttons.Add(new("submit", "提交全部回答", Primary: true));
                }
                buttons.Add(new("cancel", "取消"));
            }

            var footer = totalPages > 1
                ? "↑↓ 选择 · 双击选项确认 · ←→/点击页签 切换 · Space 勾选 · Tab 自定义 · Enter 下一项/提交 · Esc 取消"
                : q.MultiSelect
                    ? "↑↓ 移动 · Space 勾选 · Tab 切自定义输入 · Enter 提交 · Esc 取消"
                    : "↑↓ / 数字键选择 · 双击选项确认 · Tab 切自定义输入 · Enter 提交 · Esc 取消";
            return (fields, buttons, footer);
        }

        void SwitchTo(int targetIdx)
        {
            if (dialog is null || targetIdx < 0 || targetIdx >= totalPages) return;
            CaptureCurrentPage();
            activeIndex = targetIdx;
            var (fields, buttons, footer) = BuildPage(activeIndex);
            dialog.ReplacePage(BuildTitle(activeIndex), SubtitleAt(activeIndex), fields, buttons, BuildTabs(), activeIndex, footer);
        }

        string BuildAnswersJson()
        {
            CaptureCurrentPage();
            var answers = states.Select(st =>
            {
                var q = st.Question;
                var selected = new List<string>();
                string? customText = string.IsNullOrWhiteSpace(st.CustomText) ? null : st.CustomText.Trim();
                if (q.Options.Count > 0)
                {
                    if (q.MultiSelect)
                    {
                        foreach (var i in st.CheckedIndices.OrderBy(x => x))
                        {
                            if (i >= 0 && i < q.Options.Count)
                                selected.Add(q.Options[i].Label);
                        }
                    }
                    else if (st.SelectedIndex >= 0 && st.SelectedIndex < q.Options.Count)
                    {
                        selected.Add(q.Options[st.SelectedIndex].Label);
                    }
                }
                return new
                {
                    questionId = q.Id,
                    selected,
                    customText
                };
            }).ToArray();

            var elevationDecisions = elevations.Select(e => new
            {
                id = e.Id,
                key = e.Key,
                decision = e.Decision
            }).ToArray();

            return JsonSerializer.Serialize(new
            {
                cancelled = false,
                answers,
                elevationDecisions = elevationDecisions.Length > 0 ? elevationDecisions : null
            }, JsonOptions);
        }

        var (initialFields, initialButtons, initialFooter) = BuildPage(0);
        dialog = new FuiDialog(
            id: $"ask_user:{request.Id}",
            title: BuildTitle(0),
            fields: initialFields,
            buttons: initialButtons,
            subtitle: SubtitleAt(0),
            footerHint: initialFooter,
            isExtensionDialog: true,
            tabs: BuildTabs(),
            activeTabIndex: 0,
            onTabSelected: (idx, _) => SwitchTo(idx),
            onBeforeSubmit: (buttonId, dlg) =>
            {
                if (!IsElevPage(activeIndex))
                {
                    var st = states[activeIndex];
                    if (buttonId is "submit" or "next" &&
                        !st.Question.MultiSelect &&
                        st.Question.Options.Count > 0 &&
                        st.Question.AllowCustom &&
                        dlg.FocusedField?.Id == ChoiceFieldId &&
                        dlg.FocusedField.SelectedIndex == st.Question.Options.Count &&
                        string.IsNullOrWhiteSpace(dlg.FindField(CustomFieldId)?.TextValue))
                    {
                        var customIdx = -1;
                        for (var i = 0; i < dlg.Fields.Count; i++)
                            if (dlg.Fields[i].Id == CustomFieldId) { customIdx = i; break; }
                        if (customIdx >= 0)
                        {
                            dlg.FocusField(customIdx);
                            return false;
                        }
                    }
                }

                if (buttonId == "prev")
                {
                    SwitchTo(Math.Max(0, activeIndex - 1));
                    return false;
                }
                if (buttonId == "next")
                {
                    SwitchTo(Math.Min(totalPages - 1, activeIndex + 1));
                    return false;
                }
                return true;
            },
            onSubmit: (buttonId, _) =>
            {
                if (buttonId == "cancel")
                {
                    respond(PiExtensionUiResponse.Cancel());
                    return;
                }
                respond(PiExtensionUiResponse.WithValue(BuildAnswersJson()));
            },
            onCancel: _ => respond(PiExtensionUiResponse.Cancel()));

        return dialog;
    }

    private static string ElevationScopeLabel(string scope, string action) => scope.ToLowerInvariant() switch
    {
        "session" => "仅本会话允许（不改动全局配置）",
        "project" => "本项目授权/调整（写入项目层）",
        "global" => action == "widen" ? "全局永久调整范围锁并生效" : "全局永久解锁并授权",
        _ => "拒绝（保持现状）",
    };

    private static string SubtitleFor(QuestionState st)
    {
        var mode = st.Question.Options.Count == 0
            ? "自由输入"
            : st.Question.MultiSelect ? "多选题" : "单选题";
        return string.IsNullOrWhiteSpace(st.Question.Header)
            ? $"模型交互问答 · {mode}"
            : $"{st.Question.Header} · {mode}";
    }

    private static bool IsAnswered(QuestionState st)
    {
        if (!string.IsNullOrWhiteSpace(st.CustomText)) return true;
        if (st.Question.Options.Count == 0) return false;
        return st.Question.MultiSelect ? st.CheckedIndices.Count > 0 : st.Touched;
    }
}
