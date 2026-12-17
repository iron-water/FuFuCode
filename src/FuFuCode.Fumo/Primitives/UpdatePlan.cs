using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using FuFuCode.Core.Diagnostics;
using FuFuCode.Core.Shell;
namespace FuFuCode.Core.Backend;

public sealed partial class ProductionToolDispatcher
{
    private static readonly Primitive UpdatePlan = new(new(new("update_plan",
            "维护多步任务计划，每调用一次整体覆盖。推进或完成步骤时同步更新。",
            """
            {
                "type": "object",
                "properties": {
                    "steps": {
                        "type": "array",
                        "description": "有序步骤列表（支持 plan/todos 别名）；每项含 title 与 status",
                        "items": {
                            "type": "object",
                            "properties": {
                                "title": { "type": "string", "description": "步骤描述（支持 step/content/task/description）" },
                                "status": { "type": "string", "enum": ["pending", "in_progress", "completed"], "description": "pending 待办 | in_progress 进行中 | completed 已完成" }
                            },
                            "required": ["title", "status"]
                        }
                    },
                    "notes": { "type": "string", "description": "可选补充备注或风险说明" }
                },
                "required": ["steps"]
            }
            """), ToolEffect.Session)
        {
            MaxResultChars = 8 * 1024,
            CustomClaim = static (_, _) => new("plan", ResourceAccess.Exclusive),
        },
        static (d, c, t) => Task.FromResult(d.ExecuteUpdatePlan(c)));

    private const int MaxPlanSteps = 200;
    private const int MaxPlanStepTitleChars = 1000;
    private const int MaxPlanNotesChars = 16_000;

    private PureToolResult ExecuteUpdatePlan(PureToolCall call)
    {
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");
            JsonElement stepsElem = default;
            var hasSteps = false;
            foreach (var stepsKey in new[] { "steps", "plan", "todos" })
            {
                if (root.TryGetProperty(stepsKey, out var candidate) && candidate.ValueKind != JsonValueKind.Null)
                {
                    stepsElem = candidate;
                    hasSteps = true;
                    break;
                }
            }
            if (!hasSteps || stepsElem.ValueKind != JsonValueKind.Array)
                return new PureToolResult(call.Id, false, "缺少必需参数 'steps' 数组。");

            if (stepsElem.GetArrayLength() > MaxPlanSteps)
                return new PureToolResult(call.Id, false, $"计划步骤过多，最多允许 {MaxPlanSteps} 个。");

            var steps = new List<PlanStep>();
            var stepIndex = 0;
            foreach (var step in stepsElem.EnumerateArray())
            {
                if (step.ValueKind != JsonValueKind.Object)
                    return new PureToolResult(call.Id, false, $"steps[{stepIndex}] 必须是对象。");
                if (!ToolJsonArgs.TryGetOptionalString(step, out var title, out var titleErr, trim: true,
                        "title", "step", "content", "task", "description"))
                    return new PureToolResult(call.Id, false, $"steps[{stepIndex}] {titleErr}");
                if (string.IsNullOrEmpty(title))
                    return new PureToolResult(call.Id, false, "每个步骤必须包含非空 'title'。");
                if (title.Length > MaxPlanStepTitleChars)
                    return new PureToolResult(call.Id, false, $"步骤标题过长，最多 {MaxPlanStepTitleChars} 字符。");

                if (!step.TryGetProperty("status", out var statusElem) ||
                    statusElem.ValueKind != JsonValueKind.String ||
                    statusElem.GetString() is not { } rawStatus)
                    return new PureToolResult(call.Id, false, "每个步骤必须包含 'status'。");
                var status = rawStatus.Trim().ToLowerInvariant() switch
                {
                    "done" or "finished" or "complete" or "completed" => "completed",
                    "doing" or "active" or "wip" or "running" or "started" or "in-progress" or "inprogress" or "in_progress" => "in_progress",
                    "todo" or "not_started" or "not-started" or "open" or "pending" => "pending",
                    var s => s,
                };

                if (status is not ("pending" or "in_progress" or "completed"))
                    return new PureToolResult(call.Id, false, $"无效的状态 '{status}'，支持 pending / in_progress / completed。");

                steps.Add(new PlanStep(title, status));
                stepIndex++;
            }

            string? notes = null;
            if (root.TryGetProperty("notes", out var notesElem) && notesElem.ValueKind != JsonValueKind.Null)
            {
                if (notesElem.ValueKind != JsonValueKind.String)
                    return new PureToolResult(call.Id, false, "参数 'notes' 必须是字符串。");
                var trimmed = notesElem.GetString()?.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    if (trimmed.Length > MaxPlanNotesChars)
                        return new PureToolResult(call.Id, false, $"计划备注过长，最多 {MaxPlanNotesChars} 字符。");
                    notes = trimmed;
                }
            }

            CurrentPlan = new AgentPlan(steps, notes);

            var sb = new StringBuilder();
            sb.AppendLine("[计划已更新]");
            for (var i = 0; i < steps.Count; i++)
            {
                var icon = steps[i].Status switch
                {
                    "completed" => "[x]",
                    "in_progress" => "[>]",
                    _ => "[ ]"
                };
                sb.AppendLine($"{icon} {i + 1}. {steps[i].Title} ({steps[i].Status})");
            }
            if (!string.IsNullOrEmpty(notes))
                sb.AppendLine($"备注: {notes}");

            return new PureToolResult(call.Id, true, sb.ToString().TrimEnd());
        }
        catch (Exception ex)
        {
            return new PureToolResult(call.Id, false, $"更新计划失败：{ex.Message}");
        }
    }
}
