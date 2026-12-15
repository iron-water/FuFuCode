namespace FuFuCode.Fui;

internal static class FuiJobsWorkbench
{
    internal const string Title = "后台命令 · 只读";
    internal const string Footer = "只读 · ↑↓ 选择 · Enter 查看 · Esc 关闭";
    private const string GroupId = "job-group:bg";
    internal const string BackgroundPrefix = "job-bg:";

    internal static bool IsGroupChoice(FuiChoice choice) => choice.Value == GroupId;

    internal static IReadOnlyList<FuiChoice> Choices(IReadOnlyList<FuiBackgroundCommand> commands)
    {
        if (commands.Count == 0) return [];
        var choices = new List<FuiChoice> { new(GroupId, $"后台 Shell · {commands.Count}") };
        foreach (var command in commands)
        {
            choices.Add(new(BackgroundPrefix + command.Id,
                $"▸ 运行中 · $ {TerminalText.SingleLine(command.Command)}",
                $"运行中 {Elapsed(command):0.0}s · ID {command.Id}",
                SearchText: $"{command.Id}\n{command.Command}"));
        }
        return choices;
    }

    internal static string? Detail(string choiceValue, IReadOnlyList<FuiBackgroundCommand> commands)
    {
        if (!choiceValue.StartsWith(BackgroundPrefix, StringComparison.Ordinal)) return null;
        var id = choiceValue[BackgroundPrefix.Length..];
        var command = commands.FirstOrDefault(item => item.Id == id);
        return command is null ? null :
            $"后台 Shell 命令\nID · {command.Id}\n命令 · $ {command.Command}\n已运行 · {Elapsed(command):0.0}s";
    }

    private static double Elapsed(FuiBackgroundCommand command) =>
        Math.Max(0, (DateTimeOffset.UtcNow - command.StartedAt).TotalSeconds);
}
