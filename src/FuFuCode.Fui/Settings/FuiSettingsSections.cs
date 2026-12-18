using FuFuCode.Core;

namespace FuFuCode.Fui;

/// <summary>设置分区里一行的来源：决定读写落在哪个存储。</summary>
internal enum FuiSectionItemKind
{
    /// <summary>分组小标题。</summary>
    Group,
    /// <summary>fui/settings.json 的界面偏好（闸门 1 = 关，仅人类）。</summary>
    Ui,
    /// <summary>settings.json → fumo（FumoSettings）。</summary>
    Fumo,
    /// <summary>settings.json → teamReports。</summary>
    Team,
    /// <summary>security.json（安全中心、写入隔离、模型授权、团队派发边界）。</summary>
    Security,
    /// <summary>browser-settings.json 中的 5 项可锁浏览器权限。</summary>
    Browser,
    /// <summary>统一锁存储 locks.json 中的独立权限锁（例如 session.approval）。</summary>
    Lock,
    /// <summary>unified surfaces.json 中的模型界面总控设置（ui.sidebar.* / ui.island.* / ui.surface.*）。</summary>
    SurfaceControl,
    /// <summary>需要专门渲染的动作块（渲染预设、图表扩展、安全动作、配置管理、跳转扩展管理）。</summary>
    Block,
}

internal sealed record FuiSectionItem(FuiSectionItemKind Kind, string Value);

/// <summary>FUI 的一个设置分区：身份来自 <see cref="SettingsSections"/>，与 App 同构。</summary>
internal sealed record FuiSettingsSection(SettingsSectionDefinition Definition, IReadOnlyList<FuiSectionItem> Items)
{
    internal string Id => Definition.Id;
    internal string Title => Definition.Title;
    internal SettingsSectionTier Tier => Definition.Tier;
}

/// <summary>
/// FUI /settings 的分区布局（唯一真源）。分区 id / 标题 / 层级取自 Core 的 <see cref="SettingsSections"/>，
/// 与桌面端设置页同构；本表只决定每个分区放哪些行。每个可改项必须且只能出现在一个分区里（测试守护）。
/// </summary>
internal static class FuiSettingsSections
{
    internal const string BlockRenderPresets = "render-presets";
    internal const string BlockRenderExtensions = "render-extensions";
    internal const string BlockSecurityActions = "security-actions";
    internal const string BlockConfigMeta = "config-meta";
    internal const string BlockExtensionsLink = "extensions-link";

    internal static readonly IReadOnlyList<FuiSettingsSection> All = Build();

    private static IReadOnlyList<FuiSettingsSection> Build()
    {
        var sections = new List<FuiSettingsSection>
        {
            Section(SettingsSections.Appearance,
                G("主题与外观"), U("theme", "border-color", "composer-shape", "show-welcome"),
                G("前端功能排布"), U("side-panel-tabs", "left-panel-open", "left-panel-tab", "left-panel-ratio",
                    "left-panel-timeline", "right-panel-open", "right-panel-tab", "right-panel-ratio",
                    "right-panel-timeline", "plan-dock"),
                G("渲染能力一键预设"), B(BlockRenderPresets),
                G("本机引擎与图表扩展"), B(BlockRenderExtensions),
                G("渲染与公式"), U("graphics-mode", "tikz-renderer", "inline-math-mode", "math-color-mode",
                    "math-syntax", "math-scale", "math-brightness", "markdown-typographer",
                    "markdown-numbered-headings", "hyperlinks")),
            Section(SettingsSections.Shortcuts,
                G("快捷键"), U(FuiKeyBindingCatalog.All.Select(a => "key." + a.Id).ToArray())),
            Section(SettingsSections.Security,
                Securities(FuiSecuritySettingsCatalog.SecurityDefinitions)
                    .Append(G("规则与放行")).Append(B(BlockSecurityActions)).ToArray()),
            Section(SettingsSections.Advanced,
                new[] { G("运行与检查点") }
                    .Concat(FuiFumoSettingsCatalog.Definitions.Select(d => new FuiSectionItem(FuiSectionItemKind.Fumo, d.Key)))
                    .Concat(Securities(FuiSecuritySettingsCatalog.KernelDefinitions))
                    .Append(G(FuiTeamSettingsCatalog.SectionTitle))
                    .Concat(FuiTeamSettingsCatalog.Definitions.Select(d => new FuiSectionItem(FuiSectionItemKind.Team, d.Key)))
                    .Concat(Securities(FuiSecuritySettingsCatalog.DispatchDefinitions))
                    .Append(G("元侧边栏与灵动岛权限"))
                    .Concat(FuFuCode.Core.Backend.CapabilityRegistry.StaticEntries
                        .Where(e => e.Kind == FuFuCode.Core.Backend.EntryKind.SurfaceControl)
                        .OrderBy(e => e.Ui?.Order ?? int.MaxValue)
                        .Select(e => new FuiSectionItem(FuiSectionItemKind.SurfaceControl, e.Key)))
                    .Append(G("会话权限锁"))
                    .Append(new FuiSectionItem(FuiSectionItemKind.Lock, FuFuCode.Core.Backend.PermissionKeyRegistry.SessionApproval))
                    .ToArray()),
            Section(SettingsSections.Extensions,
                G("扩展"), B(BlockExtensionsLink)),
            Section(SettingsSections.Browser,
                BrowserItems().ToArray()),
            Section(SettingsSections.Terminal,
                G("终端交互"), U("mouse-wheel", "wheel-lines", "keyboard-protocol", "terminal-progress"),
                G("状态栏"), U("status-segments", "status-tools")),
            Section(SettingsSections.Notifications,
                G("通知与提示音"), U("desktop-notifications", "notification-sound", "sound-complete",
                    "sound-attention", "sound-error", "sound-background")),
            Section(SettingsSections.Background,
                G("退出与后台"), U("exit-while-running")),
            Section(SettingsSections.Config,
                G("配置管理"), B(BlockConfigMeta)),
            Section(SettingsSections.Functions,
                G("消息显示"), U("show-thinking", "expand-tools", "compact-cards", "timeline-page-size"),
                G("输入区"), U("enter-scheme", "vim-mode", "copy-on-select", "emoji-autocomplete",
                    "large-paste-lines", "max-draft-rows"),
                G("会话命名"), U("auto-title", "auto-title-interval", "title-model")),
        };
        // 按 Core 目录顺序排列，保证与 App 侧栏先后一致。
        return sections.OrderBy(s => IndexOf(s.Id)).ToArray();
    }

    private static int IndexOf(string id)
    {
        for (var i = 0; i < SettingsSections.All.Count; i++)
            if (SettingsSections.All[i].Id == id) return i;
        throw new InvalidOperationException($"FUI 设置分区 {id} 不在 Core SettingsSections 目录中。");
    }

    private static FuiSettingsSection Section(string id, params object[] parts)
    {
        var definition = SettingsSections.Find(id) ?? throw new InvalidOperationException($"未知设置分区：{id}");
        var items = new List<FuiSectionItem>();
        foreach (var part in parts)
        {
            switch (part)
            {
                case FuiSectionItem item: items.Add(item); break;
                case IEnumerable<FuiSectionItem> many: items.AddRange(many); break;
            }
        }
        return new(definition, items);
    }

    private static FuiSectionItem G(string title) => new(FuiSectionItemKind.Group, title);
    private static FuiSectionItem B(string block) => new(FuiSectionItemKind.Block, block);
    private static FuiSectionItem[] U(params string[] keys) =>
        keys.Select(k => new FuiSectionItem(FuiSectionItemKind.Ui, k)).ToArray();

    // 安全目录自带分节（Section 字段），这里把分节转成分组标题。
    private static IEnumerable<FuiSectionItem> Securities(IEnumerable<FuiSecuritySettingDefinition> definitions)
    {
        string? last = null;
        foreach (var def in definitions)
        {
            if (!string.Equals(last, def.Section, StringComparison.Ordinal))
            {
                yield return G(def.Section);
                last = def.Section;
            }
            yield return new(FuiSectionItemKind.Security, def.Key);
        }
    }

    private static IEnumerable<FuiSectionItem> BrowserItems()
    {
        string? last = null;
        foreach (var def in FuiBrowserSettingsCatalog.Definitions)
        {
            if (!string.Equals(last, def.Section, StringComparison.Ordinal))
            {
                yield return G(def.Section);
                last = def.Section;
            }
            yield return new(FuiSectionItemKind.Browser, def.Key);
        }
    }

    internal static FuiSettingsSection? Find(string? idOrAlias)
    {
        if (string.IsNullOrWhiteSpace(idOrAlias)) return null;
        var raw = idOrAlias.Trim();
        var norm = raw.ToLowerInvariant();
        var id = norm switch
        {
            "appearance" or "外观" or "外观与主题" or "theme" or "rendering" or "render" or "渲染" or "渲染与能力"
                or "排版" or "排版与公式" or "侧栏" or "panel" or "sidebar" or "layout" or "排布" => SettingsSections.Appearance,
            "shortcuts" or "keys" or "key" or "keymap" or "快捷键" or "按键" or "键盘快捷键" => SettingsSections.Shortcuts,
            "security" or "safety" or "安全" or "安全中心" or "安全策略" => SettingsSections.Security,
            "advanced" or "高级" or "fumo" or "kernel" or "fumo 内核" or "内核" or "checkpoints" or "shadow-git"
                or "检查点" or "影子" or "team" or "团队" or "dispatch" or "派发" => SettingsSections.Advanced,
            "marketplace" or "extensions" or "extension" or "扩展" or "插件" => SettingsSections.Extensions,
            "browser" or "浏览器" or "cdp" or "browser-use" => SettingsSections.Browser,
            "terminal" or "终端" or "终端与状态栏" or "状态栏" or "status" => SettingsSections.Terminal,
            "notifications" or "notify" or "sound" or "audio" or "通知" or "提示音" or "通知与提示音" or "声音" => SettingsSections.Notifications,
            "background" or "后台" or "退出" or "后台与托盘" => SettingsSections.Background,
            "config" or "配置" or "配置文件" or "配置管理" => SettingsSections.Config,
            "functions" or "会话与消息" or "消息" or "reading" or "阅读" or "阅读与侧栏" or "editing" or "edit"
                or "编辑" or "编辑与输入" or "输入" or "命名" => SettingsSections.Functions,
            _ => norm
        };
        return All.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal) ||
                                       string.Equals(s.Title, raw, StringComparison.Ordinal));
    }

    /// <summary>某个设置键所在的分区（用于从别处跳回设置时定位）。</summary>
    internal static FuiSettingsSection? SectionOf(string key) =>
        All.FirstOrDefault(s => s.Items.Any(i => i.Kind is not (FuiSectionItemKind.Group or FuiSectionItemKind.Block) &&
                                                 string.Equals(i.Value, key, StringComparison.OrdinalIgnoreCase)));
}
