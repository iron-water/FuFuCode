using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Cli;

internal static class CliTrustCommands
{
    internal const string Usage = """
        fufucode trust <trusted|untrusted> [--project PATH] [--app-data PATH] [--json]
        Record an explicit project trust decision before opening a session.
        """;

    internal const string RequiredMessage =
        "项目尚未确认信任：请在 FUI/App 中打开确认，或在该项目目录运行 fufucode trust trusted 或 fufucode trust untrusted。";

    internal static async Task<int> RunAsync(CliOptions options, TextWriter output, CancellationToken ct)
    {
        if (options.Arguments is ["help"])
        {
            await output.WriteLineAsync(Usage);
            return 0;
        }
        if (options.Arguments is not [var value]) throw new ArgumentException(Usage);
        var decision = value.ToLowerInvariant() switch
        {
            "trusted" => ProjectTrustDecision.Trust,
            "untrusted" => ProjectTrustDecision.DoNotTrust,
            _ => throw new ArgumentException(Usage)
        };
        ct.ThrowIfCancellationRequested();
        var layout = new AppDataLayout(options.AppDataRoot);
        var path = AppDataLayout.NormalizeProjectPath(options.ProjectPath);
        // 项目信任先于会话创建：只按项目路径请求宿主裁决，不打开会话，也不在断线时自行写库。
        var remote = new RemoteSessionOptions(layout, "cli-trust") { StartHost = Program.StartHostForTesting };
        var status = await RemoteSession.QueryAsync<ProjectTrustStatus>(remote, HostProtocol.Ops.ProjectTrust,
            new HostProjectTrustArgs(path, decision), ct);
        await output.WriteLineAsync(JsonSerializer.Serialize(status, options.Json
            ? JsonSerializerOptions.Web : new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        return 0;
    }
}
