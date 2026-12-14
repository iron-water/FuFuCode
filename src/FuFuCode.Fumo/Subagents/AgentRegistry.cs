using System.Text;

namespace FuFuCode.Core.Backend;

/// <summary>子代理预设模板（可选；未指定预设时可直接匿名 ad-hoc 派发）。</summary>
public sealed record AgentDefinition(
    string Name,
    string Description,
    IReadOnlyList<string> Tools,
    string SystemPrompt,
    int? MaxTurns = null,
    string? ModelId = null,
    string? Effort = null,
    string? OutputSchema = null,
    bool Fork = false,
    SubagentWorkspace Workspace = SubagentWorkspace.SharedRo,
    int? TimeoutSeconds = null)
{
    public IReadOnlyList<string> ExcludeTools { get; init; } = [];
    /// <summary>模板只能收紧宿主的委派上限。未声明的项继承上游。</summary>
    public AgentPermissions Permissions { get; init; } = AgentPermissions.UnrestrictedTemplate;
    public SubagentSchemaMode SchemaMode { get; init; } = SubagentSchemaMode.Permissive;
    /// <summary>为 true 时不施加工具白名单限制，完整继承父会话在目标工作区下可用的一切能力。</summary>
    public bool UnrestrictedTools { get; init; }
    /// <summary>为 true 时禁止调用参数覆写该预设的 workspace 与 tools。</summary>
    public bool Locked { get; init; }
}

/// <summary>
/// 轻量子代理预设注册表：内置统一 default（shared_rw，全工具，不区分 explore/general），
/// 兼容 explore/general 别名（未放同名 .md 时透明映射到 default），并从项目/用户级 .fumo / .agents / .claude 目录发现 Markdown 预设。
/// </summary>
public sealed class AgentRegistry
{
    private readonly Dictionary<string, AgentDefinition> _agents;

    private AgentRegistry(Dictionary<string, AgentDefinition> agents, string stamp)
    {
        _agents = agents;
        Stamp = stamp;
    }

    public string Stamp { get; }

    public IReadOnlyList<AgentDefinition> All =>
        _agents.Values.OrderBy(agent => agent.Name, StringComparer.OrdinalIgnoreCase).ToArray();

    public bool TryGet(string name, out AgentDefinition agent)
    {
        if (_agents.TryGetValue(name, out agent!))
            return true;
        // 兼容历史调用中沿用的 explore / general 名称，除非已被用户自定义 .md 同名覆盖。
        if (string.Equals(name, "explore", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "general", StringComparison.OrdinalIgnoreCase))
            return _agents.TryGetValue("default", out agent!);
        return false;
    }

    /// <summary>默认统一子代理预设（shared_rw，不限制工具）。</summary>
    public AgentDefinition Default =>
        _agents.TryGetValue("default", out var def) ? def : All[0];

    public static AgentRegistry Discover(string? workspaceRoot, string? userHome = null)
    {
        var roots = GetRoots(workspaceRoot, userHome);
        var agents = new Dictionary<string, AgentDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var builtin in Builtins()) agents[builtin.Name] = builtin;

        var stamp = new StringBuilder();
        // 倒序加载：用户先写、项目最后写，保证项目定义覆盖用户与内置。
        foreach (var root in roots.AsEnumerable().Reverse())
        {
            if (!Directory.Exists(root)) continue;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(root, "*.md").OrderBy(path => path, StringComparer.Ordinal); }
            catch { continue; }
            foreach (var file in files)
            {
                AppendFileStamp(stamp, file);
                var agent = TryLoad(file);
                if (agent is not null) agents[agent.Name] = agent;
            }
        }

        return new AgentRegistry(agents, stamp.ToString());
    }

    /// <summary>低开销扫描目录内 *.md 的路径、大小与 mtime，用于每轮热重载判重。</summary>
    public static string ComputeStamp(string? workspaceRoot, string? userHome = null)
    {
        var stamp = new StringBuilder();
        foreach (var root in GetRoots(workspaceRoot, userHome).AsEnumerable().Reverse())
        {
            if (!Directory.Exists(root)) continue;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(root, "*.md").OrderBy(path => path, StringComparer.Ordinal); }
            catch { continue; }
            foreach (var file in files) AppendFileStamp(stamp, file);
        }
        return stamp.ToString();
    }

    private static List<string> GetRoots(string? workspaceRoot, string? userHome)
    {
        var roots = new List<string>(6);
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            roots.Add(Path.Combine(workspaceRoot, ".fumo", "agents"));
            roots.Add(Path.Combine(workspaceRoot, ".agents", "agents"));
            roots.Add(Path.Combine(workspaceRoot, ".claude", "agents"));
        }
        userHome ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userHome))
        {
            roots.Add(Path.Combine(userHome, ".fumo", "agents"));
            roots.Add(Path.Combine(userHome, ".agents", "agents"));
            roots.Add(Path.Combine(userHome, ".claude", "agents"));
        }
        return roots;
    }

    private static void AppendFileStamp(StringBuilder stamp, string file)
    {
        try
        {
            var info = new FileInfo(file);
            stamp.Append(file).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('\n');
        }
        catch
        {
            stamp.Append(file).Append("|err\n");
        }
    }

    private static IEnumerable<AgentDefinition> Builtins()
    {
        yield return new AgentDefinition(
            "default",
            "默认全工具子代理（shared_rw）：继承主会话全部文件、检索、run_command、recall、MCP、技能与扩展能力。",
            Array.Empty<string>(),
            "你是独立上下文的全工具子代理，完整继承主会话可用工具（文件读写与检索、run_command、recall、MCP、技能与扩展等）。" +
            "先用最直接的工具核对一手代码与文件:行号证据，再执行目标工作或只读排查；严格控制在交办范围内，仅做针对本任务文件的秒级定向校验（全仓构建与全量测试交回主代理汇合后统一执行），" +
            "完成后简洁汇报已确认结论、改动文件、校验结果与未验证项。",
            Workspace: SubagentWorkspace.SharedRw)
        {
            UnrestrictedTools = true,
        };
    }

    private static AgentDefinition? TryLoad(string file)
    {
        try
        {
            var raw = File.ReadAllText(file);
            var (frontmatter, lists, body) = SplitFrontmatter(raw);
            var name = Read(frontmatter, "name") ?? Path.GetFileNameWithoutExtension(file);
            if (string.IsNullOrWhiteSpace(name)) return null;

            var description = Read(frontmatter, "description")
                              ?? body.Split('\n').FirstOrDefault(line => !string.IsNullOrWhiteSpace(line))?.Trim()
                              ?? string.Empty;
            var workspace = SubagentWorkspaceExtensions.TryParse(Read(frontmatter, "workspace"), acceptModeAliases: true)
                            ?? SubagentWorkspaceExtensions.TryParse(Read(frontmatter, "mode"), acceptModeAliases: true)
                            ?? SubagentWorkspace.SharedRo;

            var declaredTools = ReadList(frontmatter, lists, "tools");
            var unrestrictedTools = declaredTools is null;
            var tools = declaredTools ?? Array.Empty<string>();
            var excludeTools = ReadList(frontmatter, lists, "excludeTools") ?? Array.Empty<string>();

            var maxTurns = int.TryParse(Read(frontmatter, "maxTurns"), out var turns) && turns > 0
                ? turns
                : (int?)null;
            var timeout = int.TryParse(Read(frontmatter, "timeoutSeconds"), out var seconds)
                ? Math.Clamp(seconds, 1, 3600)
                : (int?)null;
            var schemaMode = string.Equals(Read(frontmatter, "schemaMode"), "strict", StringComparison.OrdinalIgnoreCase)
                ? SubagentSchemaMode.Strict
                : SubagentSchemaMode.Permissive;

            return new AgentDefinition(
                name.Trim(),
                description,
                tools,
                string.IsNullOrWhiteSpace(body) ? description : body.Trim(),
                maxTurns,
                Read(frontmatter, "model"),
                Read(frontmatter, "effort"),
                Read(frontmatter, "outputSchema"),
                bool.TryParse(Read(frontmatter, "fork"), out var fork) && fork,
                workspace,
                timeout)
            {
                ExcludeTools = excludeTools,
                Permissions = ReadPermissions(frontmatter, lists),
                SchemaMode = schemaMode,
                UnrestrictedTools = unrestrictedTools,
                Locked = bool.TryParse(Read(frontmatter, "locked"), out var locked) && locked,
            };
        }
        catch
        {
            return null;
        }
    }

    private static AgentPermissions ReadPermissions(Dictionary<string, string> map, Dictionary<string, List<string>> lists)
    {
        T Flags<T>(string key, T all) where T : struct, Enum
        {
            if (!map.ContainsKey(key) && !lists.ContainsKey(key)) return all;
            var flags = 0;
            foreach (var name in ReadList(map, lists, key) ?? [])
            {
                if (!Enum.TryParse<T>(name, true, out var flag) || !Enum.IsDefined(flag))
                    throw new FormatException($"无效的模板权限 {key}: {name}");
                flags |= Convert.ToInt32(flag);
            }
            return (T)Enum.ToObject(typeof(T), flags);
        }
        var approval = Read(map, "approvalLevel") is { } level ? Enum.Parse<ApprovalLevel>(level, true) : ApprovalLevel.Full;
        if (!Enum.IsDefined(approval)) throw new FormatException("无效的模板审批等级。");
        return new()
        {
            Approval = approval,
            Grants = Flags("grants", AgentGrants.All),
            Edges = Flags("edges", AgentEdges.All),
            Dispatch = new SubagentPolicy
            {
                AllowedEffects = Flags("effects", ToolEffect.All),
                AllowAttach = Read(map, "allowAttach") is not { } attach || bool.Parse(attach),
                AllowModelOverride = Read(map, "allowModelOverride") is not { } change || bool.Parse(change),
                MaxDepth = Read(map, "maxDepth") is { } depth ? int.Parse(depth) : null,
                MaxConcurrency = Read(map, "maxConcurrency") is { } count ? int.Parse(count) : null,
            }.Validate(),
        };
    }

    private static (Dictionary<string, string> Scalars, Dictionary<string, List<string>> Lists, string Body) SplitFrontmatter(string text)
    {
        var scalars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lists = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (!text.StartsWith("---", StringComparison.Ordinal)) return (scalars, lists, text);
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var end = -1;
        for (var i = 1; i < lines.Length; i++)
        {
            if (!string.Equals(lines[i].Trim(), "---", StringComparison.Ordinal)) continue;
            end = i;
            break;
        }
        if (end < 0) return (scalars, lists, text);

        for (var i = 1; i < end; i++)
        {
            var rawLine = lines[i];
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            var colon = trimmed.IndexOf(':');
            if (colon <= 0) continue;
            var key = trimmed[..colon].Trim();
            var rest = trimmed[(colon + 1)..].Trim();

            if (rest is "|" or ">" or "|-" or ">-")
            {
                var folded = rest.StartsWith('>');
                var block = new List<string>();
                while (i + 1 < end && (lines[i + 1].StartsWith(' ') || lines[i + 1].StartsWith('\t') || lines[i + 1].Trim().Length == 0))
                {
                    i++;
                    block.Add(lines[i].Trim());
                }
                scalars[key] = string.Join(folded ? " " : "\n", block).Trim();
                continue;
            }

            if (rest.Length == 0)
            {
                var items = new List<string>();
                while (i + 1 < end)
                {
                    var next = lines[i + 1].Trim();
                    if (next.Length == 0 || next.StartsWith('#')) { i++; continue; }
                    if (!next.StartsWith("- ", StringComparison.Ordinal)) break;
                    i++;
                    var item = next[2..].Trim().Trim('"', '\'');
                    if (item.Length > 0) items.Add(item);
                }
                if (items.Count > 0) lists[key] = items;
                continue;
            }

            scalars[key] = rest.Trim('"', '\'');
        }
        return (scalars, lists, string.Join("\n", lines.Skip(end + 1)));
    }

    private static IReadOnlyList<string>? ReadList(
        IReadOnlyDictionary<string, string> scalars,
        IReadOnlyDictionary<string, List<string>> lists,
        string key)
    {
        if (lists.TryGetValue(key, out var yamlList) && yamlList.Count > 0)
            return yamlList.Distinct(StringComparer.Ordinal).ToArray();
        return ParseList(Read(scalars, key));
    }

    private static IReadOnlyList<string>? ParseList(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var cleaned = value.Trim().TrimStart('[').TrimEnd(']');
        var items = cleaned.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(item => item.Trim().Trim('"', '\''))
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return items.Length == 0 ? null : items;
    }

    private static string? Read(IReadOnlyDictionary<string, string> map, string key) =>
        map.TryGetValue(key, out var value) && value.Length > 0 ? value : null;

    /// <summary>系统提示词中的紧凑子代理目录与委派准则（单一事实源，热重载后尾部差量追加）。</summary>
    public string BuildPromptSection(SubagentPolicy? policy = null)
    {
        policy ??= SubagentPolicy.Default;
        if (!policy.Enabled) return string.Empty;

        var builder = new StringBuilder();
        builder.AppendLine("# 可用子代理（subagent）");
        builder.AppendLine("适用于互不阻塞的多路调研、不重叠文件分片修改或后台长任务：多任务用 `tasks[]` 搭配顶层共享 `context` 一次派发；紧耦合的单文件小操作直接由当前会话处理即可，无需委派。");
        builder.AppendLine("默认即用 `default` 预设（`shared_rw` 共享工作区 + 全工具含 `run_command`）；并行写入时须分配互不重叠的文件；仅需只读或零文件隔离时显式传 `workspace: \"shared_ro\"` 或 `\"none\"`。");
        builder.AppendLine("高级参数（`maxTurns`、`timeoutSeconds`、`maxDepth`、`systemPrompt`、`tools`、`model`、`effort` 等）优先使用预设默认值：尤其是 `maxTurns`/`timeoutSeconds`/`maxDepth` 极难准确估算，非任务必要请直接省略，避免过早截断或中止；子任务只做秒级定向校验，全仓构建/测试由主代理汇合后统一执行。");
        if (policy.AllowModelOverride && (!string.IsNullOrWhiteSpace(policy.DefaultModel) || !string.IsNullOrWhiteSpace(policy.DefaultEffort) || policy.AllowedModels.Count > 0))
        {
            var parts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(policy.DefaultModel))
                parts.Add($"默认模型 `{policy.DefaultModel}`");
            if (!string.IsNullOrWhiteSpace(policy.DefaultEffort))
                parts.Add($"默认推理强度 `{policy.DefaultEffort}`");
            if (policy.AllowedModels.Count > 0)
                parts.Add("允许 " + string.Join(", ", policy.AllowedModels.Select(m => $"`{m}`")));
            builder.Append("模型策略：").Append(string.Join("；", parts))
                .AppendLine("（`fork: true` 恒继承父模型与推理档以命中前缀缓存）。");
        }
        builder.AppendLine("可用预设（一般直接传 `prompt` 即可，如需切换角色再指定 `agent`）：");
        foreach (var agent in All)
        {
            builder.Append("- `").Append(agent.Name).Append("` [").Append(agent.Workspace.ToWireName()).Append(']');
            if (!string.IsNullOrWhiteSpace(agent.ModelId))
                builder.Append(" (model: ").Append(agent.ModelId).Append(')');
            if (agent.Locked)
                builder.Append(" (locked)");
            builder.Append("：").AppendLine(agent.Description);
        }
        return builder.ToString().TrimEnd();
    }
}
