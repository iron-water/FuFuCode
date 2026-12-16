using System.Text.Json;
using FuFuCode.Cli;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Shell;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

/// <summary>
/// Human-only foreground PowerShell batch on a fork member's workspace lease: one explicit step
/// list, the member's own guarded dispatcher, one checkpoint per finished step, no publication.
/// </summary>
internal static class LabmenWorkspaceBatchTests
{
    public static async Task RunAsync()
    {
        var checks = new Checks();

        // The model-visible team surface has neither the action nor the host-only steps field.
        checks.Throws<ArgumentException>(() => TeamTools.Parse(new("forged", CapabilityNames.Team,
            """{"action":"batch","teamId":"t","memberId":"m","steps":["Write-Output hi"]}"""), CapabilityNames.Team),
            "a model cannot invoke the host-only batch action");
        checks.Throws<ArgumentException>(() => TeamTools.Parse(new("forged", CapabilityNames.Team,
            """{"action":"status","teamId":"t","steps":["Write-Output hi"]}"""), CapabilityNames.Team),
            "a model cannot smuggle host-only steps into an allowed action");

        // The human CLI entry carries exactly the steps the human typed; nothing is split or merged.
        var parsed = CliTeamCommands.Parse(["batch", "t", "m"], """["Write-Output one","Write-Output two"]""");
        checks.Check(parsed is { Action: "batch", TeamId: "t", MemberId: "m" } &&
            parsed.Steps is ["Write-Output one", "Write-Output two"],
            "the CLI batch command carries the explicit human steps");
        checks.Throws<ArgumentException>(() => CliTeamCommands.Parse(["batch", "t", "m"], "[]"),
            "a batch without steps is refused before any host call");
        checks.Throws<ArgumentException>(() => CliTeamCommands.Parse(["batch", "t", "m"], """["ok"," "]"""),
            "a blank batch step is refused");

        if (!OperatingSystem.IsWindows() || CommandShells.FindExecutable(CommandShells.Pwsh) is null)
        {
            Console.WriteLine("SKIP labmen workspace batch requires Windows and PowerShell 7");
            return;
        }

        await using var fixture = await Fixture.CreateAsync();
        await using var client = await fixture.ConnectAsync("labmen-workspace-batch");
        var root = await client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
            new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"));
        var team = (await client.TeamAsync(new("summon", MemberId: root.Id, Goal: "foreground batch",
            Tasks: [new("prepare workspace", "writer", "fork")]))).Teams.Single();
        var writer = team.Members.Single(m => m.OperatorId == root.Id).Id;
        await client.TeamAsync(new("wait", team.Id, writer));

        var workspace = LabmenWorkspace.Open(fixture.Layout.Root, fixture.ProjectDirectory, team.Id, initialize: false);
        var head = workspace.Head;
        var journal = Directory.EnumerateFiles(Path.Combine(fixture.Layout.Root, "teams"), "team.jsonl",
            SearchOption.AllDirectories).Single();
        TeamEvent[] Events() => File.ReadLines(journal).Select(line => JsonSerializer.Deserialize<TeamEvent>(line)!).ToArray();
        string[] Generations() => Events().Where(e => e.Kind == "checkpoint" && e.Notice?.To == writer)
            .Select(e => e.Notice!.Refs![1]).ToArray();

        // Only a human may start a batch; a member cannot use it for itself and a non-fork target is refused.
        await checks.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Runtime.Hub.Teams.ExecuteAsync(
            new TeamCommand("batch", team.Id, writer) { Steps = ["Set-Content leaked.txt 1"] }, writer, default),
            "a member cannot start a foreground batch");
        await checks.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Runtime.Hub.Teams.ExecuteAsync(
            new TeamCommand("batch", team.Id, root.Id) { Steps = ["Set-Content leaked.txt 1"] }, null, default),
            "a batch requires a host-issued fork member");

        var before = Generations().Length;
        // Hold the first step at a deterministic point while a second caller tries to add a writer.
        var signal = "FuFuCodeBatch" + Guid.NewGuid().ToString("N");
        using var started = new EventWaitHandle(false, EventResetMode.ManualReset, signal);
        using var resume = new EventWaitHandle(false, EventResetMode.ManualReset, signal + "Continue");
        var pending = client.TeamAsync(new TeamCommand("batch", team.Id, writer) { Steps =
        [
            $"[Threading.EventWaitHandle]::OpenExisting('{signal}').Set() | Out-Null\n" +
            $"if (![Threading.EventWaitHandle]::OpenExisting('{signal}Continue').WaitOne(20000)) {{ throw 'test timeout' }}\n" +
            "Set-Content -Path step-one.txt -Value 'one'",
            "if ((Get-Content step-one.txt) -ne 'one') { throw 'missing first step' }\nSet-Content -Path step-two.txt -Value 'two'"
        ] });
        try
        {
            checks.Check(await Task.Run(() => started.WaitOne(TimeSpan.FromSeconds(20))), "batch entered the first step");
            var denial = await checks.CapturesAsync<InvalidOperationException>(() => fixture.Runtime.Hub.Teams.ExecuteAsync(
                new TeamCommand("summon", team.Id, writer, Tasks: [new("competing writer", "peer", "shared_rw")]),
                null, default).WaitAsync(TimeSpan.FromSeconds(5)));
            checks.Check(denial?.Message.Contains("前台批次") == true, "no new shared writer while this fork is reserved");
        }
        finally { resume.Set(); }
        var result = await pending;
        var sealedGenerations = Generations();
        checks.Check(result.Message is { } sealedText && sealedText.Contains("完成 2/2 步") && sealedText.Contains("未发布") &&
            sealedGenerations.Length == before + 2 && sealedGenerations[^2] != sealedGenerations[^1],
            "two steps seal two ordered checkpoints and nothing is published");
        checks.Check(!Events().Any(e => e.Kind is "publish" or "publish_intent" or "publish_check_requested") &&
            workspace.Head == head,
            "a foreground batch never advances the team branch");
        using (var fork = workspace.Resume(fixture.Runtime.Hub.Teams.Binding(writer)!.ForkKey!))
            checks.Check(File.ReadAllText(Path.Combine(fork.Root, "step-two.txt")).Trim() == "two" &&
                !File.Exists(Path.Combine(fixture.ProjectDirectory, "step-two.txt")),
                "steps run inside the member fork view, never in the user checkout");

        var failure = await checks.CapturesAsync<HostRequestException>(() => client.TeamAsync(new TeamCommand("batch",
            team.Id, writer) { Steps =
            [
                "Set-Content -Path step-fail.txt -Value 'x'",
                "cmd.exe /d /c exit 7",
                "Set-Content -Path never.txt -Value 'no'"
            ] }));
        checks.Check(failure != null && failure.Message.Contains("未完成") &&
            Events().Last(e => e.Kind is "batch" or "batch_failed").Kind == "batch_failed",
            "a nonzero step stops the batch and records the failure without publishing");
        using (var fork = workspace.Resume(fixture.Runtime.Hub.Teams.Binding(writer)!.ForkKey!))
            checks.Check(File.Exists(Path.Combine(fork.Root, "step-fail.txt")) && !File.Exists(Path.Combine(fork.Root, "never.txt")),
                "the failed batch keeps the earlier sealed step and never runs the remaining one");

        var sealedLast = Generations()[^1];
        var published = await client.TeamAsync(new("publish", team.Id, writer));
        checks.Check(published.Message is { } publishText && publishText.Contains("已发布") && publishText.Contains(sealedLast) &&
            workspace.Head != head,
            "a human publishes the sealed batch generations afterwards");
    }
}
