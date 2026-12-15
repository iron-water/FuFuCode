using System.Security.Cryptography;
using System.Text;

namespace FuFuCode.Core.Backend;

public sealed partial class ScriptCatalog
{
    /// <summary>宿主按当前会话实时确认的团队。未签发、失去成员身份或未显式授予 ShareTools 均不共享。</summary>
    public Func<string?>? TeamIdProvider { get; set; }

    private const string TeamDenied = "团队脚本需要宿主签发的团队身份及 ShareTools、DynamicTools、AllowScripts 和 SessionScripts 授权。";
    private SourceScope? CurrentTeam()
    {
        const AgentGrants required = AgentGrants.DynamicTools | AgentGrants.ShareTools;
        if (TeamIdProvider is null || AgentGrantsProvider is null || (AgentGrantsProvider() & required) != required ||
            !authority.Effective.HasFlag(ModelGrant.SessionScripts)) return null;
        var id = TeamIdProvider();
        return string.IsNullOrWhiteSpace(id) ? null : new SourceScope("team", id);
    }

    private SourceScope ResolveScope(string name) => name switch
    {
        "team" => CurrentTeam() ?? throw new UnauthorizedAccessException(TeamDenied),
        "session" or "global" or "project" => new(name),
        _ => throw new ArgumentException("作用域无效。", nameof(name))
    };

    private void DemandTeam(SourceScope scope)
    {
        if (scope.Name == "team" && scope != CurrentTeam()) throw new UnauthorizedAccessException(TeamDenied);
    }

    // 共享脚本仅做纯计算；不将使用方的内核状态、事件通道或自动订阅交给发布方。
    private static void ValidateTeamTool(SourceScope scope, ScriptTool tool)
    {
        if (scope.Name != "team") return;
        if (tool.Language is not ("json" or "js" or "lua") || tool.Requires is { Length: > 0 } ||
            tool.Optional is { Length: > 0 } || !string.IsNullOrEmpty(tool.Topic))
            throw new ArgumentException("团队脚本只允许不依赖宿主服务、不订阅事件的 JSON、JS 或 Lua。");
    }

    private string Folder(SourceScope scope)
    {
        DemandTeam(scope);
        return scope.Name switch
        {
            "project" => Path.Combine(project, ".fumo", "tools"),
            "global" => Path.Combine(data, "tools"),
            // 与宿主 TeamStore 的团队根目录一致；绝不把原始团队 ID 用作路径段。
            "team" => Path.Combine(data, "teams", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scope.TeamId!))), "tools"),
            _ => throw new ArgumentException("作用域没有持久化目录。", nameof(scope))
        };
    }

    private async Task RetireOtherTeamsAsync(SourceScope? team)
    {
        foreach (var key in _sources.Keys.Where(k => k.Scope.Name == "team" && k.Scope != team).ToArray())
            await Remove(key.Scope, key.Name).ConfigureAwait(false);
        foreach (var key in _manifestIssues.Keys.Where(k => k.Scope.Name == "team" && k.Scope != team).ToArray())
            _manifestIssues.Remove(key);
    }

    // 其他成员可以在本会话的两次目录刷新之间撤回或替换脚本。已分发的 route 不能执行旧内容。
    private async Task VerifyTeamManifestAsync(SourceScope scope, string name, string hash, CancellationToken ct)
    {
        var file = Path.Combine(Folder(scope), name + ".json");
        try
        {
            EnsureLocal(file);
            if (new FileInfo(file).Length <= MaxManifestBytes &&
                Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false))) == hash)
            {
                DemandTeam(scope);
                return;
            }
        }
        catch (IOException) { }
        throw new UnauthorizedAccessException("团队脚本已变更、撤回或不可用，请刷新目录。");
    }
}
