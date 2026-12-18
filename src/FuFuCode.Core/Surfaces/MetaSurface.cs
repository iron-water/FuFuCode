using System.Text.Json;
using System.Text.Json.Serialization;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Core.Surfaces;

/// <summary>元表面渲染目标位。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SurfaceTarget
{
    SidebarLeft = 0,
    SidebarRight = 1,
    SidebarBottom = 2,
    IslandCard = 3,
    IslandChip = 4,
    IslandAction = 5,
}

/// <summary>元表面生命周期作用域：默认仅限当前会话（决策 #2）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SurfaceScope
{
    Session = 0,
    Project = 1,
    Global = 2,
}

/// <summary>可组合的元表面 AST 节点（供 App Fluent 与 FUI TUI 同构渲染，无视端技术栈差异）。</summary>
public sealed record MetaSurfaceNode
{
    public string Kind { get; init; } = "text";
    public string? Id { get; init; }
    public string? Title { get; init; }
    public string? Label { get; init; }
    public string? Text { get; init; }
    public SidebarPanelTone Tone { get; init; } = SidebarPanelTone.Plain;
    public string? ActionId { get; init; }
    public string? Language { get; init; }
    public string? Placeholder { get; init; }
    public string? SubmitLabel { get; init; }
    public string? Value { get; init; }
    public string? Unit { get; init; }
    public bool? Checked { get; init; }
    public bool Multiple { get; init; }
    public bool Disabled { get; init; }
    public double? NumberValue { get; init; }
    public double? Min { get; init; }
    public double? Max { get; init; }
    public double? Step { get; init; }
    public double[]? Values { get; init; }
    public string[]? Selected { get; init; }
    public string[]? Columns { get; init; }
    public string[][]? Rows { get; init; }
    public MetaSurfaceMetric[]? Items { get; init; }
    public MetaSurfaceOption[]? Options { get; init; }
    public MetaSurfaceActionDef[]? Actions { get; init; }
    public MetaSurfaceNode[]? Children { get; init; }

    public static MetaSurfaceNode Section(string title, params MetaSurfaceNode[] children) =>
        new() { Kind = "section", Title = title, Children = children };

    public static MetaSurfaceNode TextLine(string text, SidebarPanelTone tone = SidebarPanelTone.Plain, string? actionId = null) =>
        new() { Kind = "text", Text = text, Tone = tone, ActionId = actionId };

    public static MetaSurfaceNode MetricsGrid(params MetaSurfaceMetric[] items) =>
        new() { Kind = "metrics", Items = items };

    public static MetaSurfaceNode BadgeNode(string text, SidebarPanelTone tone = SidebarPanelTone.Accent) =>
        new() { Kind = "badge", Text = text, Tone = tone };

    public static MetaSurfaceNode ProgressBar(string label, double value, double max = 100, string? text = null, SidebarPanelTone tone = SidebarPanelTone.Accent) =>
        new() { Kind = "progress", Label = label, NumberValue = value, Max = max, Text = text, Tone = tone };

    public static MetaSurfaceNode SparklineNode(string label, double[] values, string? unit = null, SidebarPanelTone tone = SidebarPanelTone.Accent) =>
        new() { Kind = "sparkline", Label = label, Values = values, Unit = unit, Tone = tone };
}

public sealed record MetaSurfaceMetric(
    string Label,
    string Value,
    SidebarPanelTone Tone = SidebarPanelTone.Plain);

public sealed record MetaSurfaceOption(
    string Value,
    string Label);

public sealed record MetaSurfaceActionDef(
    string Id,
    string Label,
    SidebarPanelTone Tone = SidebarPanelTone.Plain,
    bool Disabled = false);

/// <summary>动态挂接表面定义（支持 json / js / lua / csharp；默认 scope=session）。</summary>
public sealed record MetaSurfaceSpec
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public string ShortTitle { get; init; } = "";
    public string Icon { get; init; } = "◈";
    public string AppIconKey { get; init; } = "Sparkle";
    public SurfaceTarget Target { get; init; } = SurfaceTarget.SidebarRight;
    public int Order { get; init; } = 200;
    public SurfaceScope Scope { get; init; } = SurfaceScope.Session;
    public string? SessionId { get; init; }
    public string Language { get; init; } = "js";
    public string Source { get; init; } = "";
    public string[] Triggers { get; init; } = ["manual"];
    public JsonElement? State { get; init; }
    public string CreatedBy { get; init; } = "model";
    public DateTimeOffset UpdatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public int FaultCount { get; init; }
    public string? LastError { get; init; }
    public bool Disabled { get; init; }

    public SidebarZone Zone => Target switch
    {
        SurfaceTarget.SidebarLeft => SidebarZone.Left,
        SurfaceTarget.SidebarBottom => SidebarZone.Bottom,
        _ => SidebarZone.Right,
    };

    public bool IsSidebarSurface =>
        Target is SurfaceTarget.SidebarLeft or SurfaceTarget.SidebarRight or SurfaceTarget.SidebarBottom;

    public bool IsIslandSurface =>
        Target is SurfaceTarget.IslandCard or SurfaceTarget.IslandChip or SurfaceTarget.IslandAction;

    public SidebarPanelDescriptor ToPanelDescriptor() => new(
        Id: Id,
        Title: Title,
        ShortTitle: string.IsNullOrWhiteSpace(ShortTitle) ? (Title.Length > 0 ? Title[..1] : "◈") : ShortTitle,
        Icon: string.IsNullOrWhiteSpace(Icon) ? "◈" : Icon,
        AppIconKey: string.IsNullOrWhiteSpace(AppIconKey) ? "Sparkle" : AppIconKey,
        DefaultZone: Zone,
        Order: Order,
        Source: SidebarPanelSource.HostExtension,
        ExtensionId: "surface:" + Id);

    public static string NormalizeId(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException("表面 id 不能为空。");
        var id = raw.Trim().ToLowerInvariant();
        if (id.Length is < 2 or > 64 ||
            !(char.IsAsciiLetterOrDigit(id[0])) ||
            id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
        {
            throw new ArgumentException($"表面 id '{raw}' 格式无效（需 2-64 位字母/数字/.-_，且首字符为字母或数字）。");
        }
        return id;
    }

    public static SurfaceTarget ParseTarget(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return SurfaceTarget.SidebarRight;
        return raw.Trim().ToLowerInvariant() switch
        {
            "sidebar.left" or "sidebar_left" or "left" or "sidebarleft" => SurfaceTarget.SidebarLeft,
            "sidebar.right" or "sidebar_right" or "right" or "sidebarright" or "sidebar" => SurfaceTarget.SidebarRight,
            "sidebar.bottom" or "sidebar_bottom" or "bottom" or "sidebarbottom" => SurfaceTarget.SidebarBottom,
            "island.card" or "island_card" or "card" or "islandcard" => SurfaceTarget.IslandCard,
            "island.chip" or "island_chip" or "chip" or "islandchip" => SurfaceTarget.IslandChip,
            "island.action" or "island_action" or "action" or "islandaction" => SurfaceTarget.IslandAction,
            _ => throw new ArgumentException($"未知目标位 '{raw}'（可选：sidebar.left / sidebar.right / sidebar.bottom / island.card / island.chip / island.action）。")
        };
    }

    public static SurfaceScope ParseScope(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return SurfaceScope.Session;
        return raw.Trim().ToLowerInvariant() switch
        {
            "session" => SurfaceScope.Session,
            "project" => SurfaceScope.Project,
            "global" => SurfaceScope.Global,
            _ => throw new ArgumentException($"未知作用域 '{raw}'（可选：session / project / global）。")
        };
    }
}

/// <summary>元表面单次求值输出的可渲染快照。</summary>
public sealed record MetaSurfaceSnapshot
{
    public required string SurfaceId { get; init; }
    public required string Title { get; init; }
    public SurfaceTarget Target { get; init; } = SurfaceTarget.SidebarRight;
    public SurfaceScope Scope { get; init; } = SurfaceScope.Session;
    public string? Badge { get; init; }
    public string? ChipText { get; init; }
    public SidebarPanelTone Tone { get; init; } = SidebarPanelTone.Plain;
    public long Revision { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public int FaultCount { get; init; }
    public string? LastError { get; init; }
    public bool Disabled { get; init; }
    public MetaSurfaceNode[] Nodes { get; init; } = [];
    public MetaSurfaceActionDef[] Actions { get; init; } = [];
    public MetaSurfaceMetric[] Metrics { get; init; } = [];
    public SidebarPanelLine[] Lines { get; init; } = [];
    public string? Feedback { get; init; }
}

/// <summary>
/// 语义级侧栏布局意图（决策 #1 = A）：App 与 FUI 同步页签分区、显隐与激活引导，
/// 但各自保留独立的展开/折叠开关与像素/比例宽度习惯。
/// </summary>
public sealed record SurfaceLayoutState
{
    public Dictionary<string, SidebarZone> Zones { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> HiddenTabs { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<SidebarZone, string> ActiveTabs { get; init; } = [];
    public List<string> PinnedOrder { get; init; } = [];

    public SurfaceLayoutState Copy() => new()
    {
        Zones = new Dictionary<string, SidebarZone>(Zones, StringComparer.OrdinalIgnoreCase),
        HiddenTabs = new HashSet<string>(HiddenTabs, StringComparer.OrdinalIgnoreCase),
        ActiveTabs = new Dictionary<SidebarZone, string>(ActiveTabs),
        PinnedOrder = [.. PinnedOrder],
    };

    public SidebarZone ResolveZone(SidebarPanelDescriptor descriptor) =>
        Zones.TryGetValue(descriptor.Id, out var z) ? z : descriptor.DefaultZone;

    public bool IsHidden(string id) => HiddenTabs.Contains(id);
}

public sealed record SurfaceActionRequest(
    string SurfaceId,
    string ActionId,
    string? Value = null,
    string[]? Values = null,
    JsonElement? Payload = null);

public sealed record SurfaceLayoutCommand
{
    public string? TabId { get; init; }
    public SidebarZone? Zone { get; init; }
    public bool? Visible { get; init; }
    public bool? Activate { get; init; }
    public string[]? Order { get; init; }
}

/// <summary>App 与 FUI 通过 HostProtocol 订阅并接收实时推送的跨端表面总状态。</summary>
public sealed record HostSurfaceStateSnapshot(
    string Epoch,
    long Revision,
    string? SessionId,
    string? ProjectRoot,
    SurfaceControlConfig Controls,
    IReadOnlyList<MetaSurfaceSpec> Surfaces,
    IReadOnlyDictionary<string, MetaSurfaceSnapshot> Snapshots,
    IReadOnlyList<SidebarPanelDescriptor> Panels,
    SurfaceLayoutState Layout);
