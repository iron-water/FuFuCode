using System.Text.Json;

namespace FuFuCode.Core.Backend;

public static partial class CapabilityRegistry
{
    /// <summary>
    /// 注册剩余纯人类设置项（App 通知偏好 + FUI 界面/快捷键设置），
    /// 全部保持 <c>ModelExposed: false, PromptVisible: false, Lockable: false</c>，
    /// 仅作为全量台账与设置元数据登记，不影响 <c>kernel(permissions)</c> 模型投影。
    /// FUI 专有项将 <c>Ui.Page</c> 置为 <c>null</c>（<c>UiOwner: "fui"</c>），避免混入 App <see cref="EntriesForPage"/>。
    /// </summary>
    private static void AppendExtraHumanSettings(List<RegistryEntry> list)
    {
        static JsonElement J(object? v) => JsonSerializer.SerializeToElement(v);
        static ChoiceItemSpec C(string v, string l, string? d = null) => new(v, l, d);

        void AddAppHuman(string key, string category, string title, string desc, JsonElement schema, object? defVal,
            string store, ApplyMode apply, string page, string group, int order, string editor, string? icon = null,
            ChoiceItemSpec[]? choices = null)
        {
            list.Add(new(
                Key: key, Aliases: [], Kind: EntryKind.Setting, Category: category,
                Title: title, Description: desc, Owner: "app", Schema: schema, Default: J(defVal),
                Store: store, Apply: apply, ModelExposed: false, PromptVisible: false, Lockable: false,
                Advisory: PolicyAdvisory.Safe,
                Ui: new EntryUiBinding(page, group, Order: order, Editor: editor, Icon: icon, UiOwner: page, ChoiceItems: choices)));
        }

        // App 通知偏好（notifications.json）
        AddAppHuman("notifications.completion-policy", "notifications", "完成与失败提醒",
            "回合完成或失败时何时触发应用/系统提醒",
            EntrySchema.Enum("never", "unfocused", "always"), "unfocused",
            StoreNotifications, ApplyMode.Live, SettingsSections.Notifications, "提醒方式", 1, "choice", "Info",
            [C("never", "不提醒"), C("unfocused", "失焦时"), C("always", "总是")]);
        AddAppHuman("notifications.notify-approvals", "notifications", "权限与问题提醒",
            "模型请求审批或 ask_user 时触发提醒",
            EntrySchema.Bool(), true,
            StoreNotifications, ApplyMode.Live, SettingsSections.Notifications, "提醒方式", 2, "toggle", "ShieldCheckmark");

        // FUI 终端前端设置（fui/settings.json，50 项）
        var fuiOrder = 1;
        void AddFui(string fuiKey, string group, string title, string desc, JsonElement schema, object? defVal,
            string editor, ChoiceItemSpec[]? choices = null, ApplyMode apply = ApplyMode.Live)
        {
            list.Add(new(
                Key: "fui." + fuiKey, Aliases: [], Kind: EntryKind.Setting, Category: "fui",
                Title: title, Description: desc, Owner: "fui", Schema: schema, Default: J(defVal),
                Store: StoreFuiSettings, Apply: apply, ModelExposed: false, PromptVisible: false, Lockable: false,
                Advisory: PolicyAdvisory.Safe,
                Ui: new EntryUiBinding(Page: null, Group: group, Order: fuiOrder++, Editor: editor, UiOwner: "fui", ChoiceItems: choices)));
        }

        // 外观与主题
        AddFui("theme", "外观", "主题", "跟随终端、深色、浅色或单色",
            EntrySchema.Enum("auto", "dark", "light", "mono"), "auto", "choice",
            [C("auto", "自动"), C("dark", "深色"), C("light", "浅色"), C("mono", "单色")]);
        AddFui("border-color", "外观", "框线配色", "结构线/边框配色预设或 #RRGGBB",
            EntrySchema.Text(), "windows", "text");
        AddFui("composer-shape", "外观", "输入框样式", "输入区外框样式",
            EntrySchema.Enum("box", "band", "rail", "borderless"), "box", "choice",
            [C("box", "圆角框"), C("band", "状态带"), C("rail", "强调轨"), C("borderless", "无框")]);
        AddFui("show-welcome", "外观", "欢迎标识", "空会话时显示 FUI/FUMO 欢迎标识",
            EntrySchema.Bool(), true, "toggle");

        // 阅读与消息
        AddFui("show-thinking", "阅读", "显示思考", "显示或隐藏正文中的思考块",
            EntrySchema.Bool(), true, "toggle");
        AddFui("expand-tools", "阅读", "工具卡片", "工具卡片默认折叠/紧凑/详细展开",
            EntrySchema.Enum("collapsed", "compact", "detailed"), "collapsed", "choice",
            [C("collapsed", "折叠"), C("compact", "紧凑展开"), C("detailed", "详细展开")]);
        AddFui("compact-cards", "阅读", "紧凑卡片", "使用卡片角色边框或紧凑行",
            EntrySchema.Bool(), true, "toggle");
        AddFui("plan-dock", "阅读", "待办底栏", "输入框上方待办/计划底栏显示方式",
            EntrySchema.Enum("compact", "expanded", "hide"), "compact", "choice",
            [C("compact", "紧凑"), C("expanded", "展开"), C("hide", "隐藏")]);
        AddFui("timeline-page-size", "阅读", "刻度每页条数", "侧栏会话刻度每页显示条数（6–40）",
            EntrySchema.IntRange(6, 40, 1), 16, "number");

        // 排版与公式
        AddFui("math-syntax", "排版与公式", "公式语法", "默认公式语法（latex / typst）",
            EntrySchema.Enum("latex", "typst"), "latex", "choice",
            [C("latex", "LaTeX"), C("typst", "Typst")]);
        AddFui("inline-math-mode", "排版与公式", "行内公式渲染", "行内公式渲染策略",
            EntrySchema.Enum("auto", "sixel", "unicode"), "auto", "choice",
            [C("auto", "智能自动"), C("sixel", "高清图形"), C("unicode", "纯字符")]);
        AddFui("math-color-mode", "排版与公式", "公式配色模式", "公式着色方式",
            EntrySchema.Enum("explicit", "semantic", "mono"), "explicit", "choice",
            [C("explicit", "显式颜色"), C("semantic", "语义着色"), C("mono", "单色")]);
        AddFui("math-scale", "排版与公式", "公式缩放倍率", "数学公式与图形缩放倍率（0.4–2.5）",
            EntrySchema.NumberRange(0.4, 2.5, 0.05), 1.0, "number");
        AddFui("math-brightness", "排版与公式", "公式笔划亮度", "公式清晰度与亮度增益（0.8–1.6）",
            EntrySchema.NumberRange(0.8, 1.6, 0.05), 1.15, "number");
        AddFui("tikz-renderer", "排版与公式", "TikZ 绘图引擎", "TikZ 绘图后端（builtin / auto / tex / typst）",
            EntrySchema.Enum("builtin", "auto", "tex", "typst"), "builtin", "choice",
            [C("builtin", "内置 T1"), C("auto", "智能回退"), C("tex", "本机 TeX T2"), C("typst", "Typst T3")]);
        AddFui("graphics-mode", "排版与公式", "终端图形协议", "终端像素图形协议（auto / sixel / off）",
            EntrySchema.Enum("auto", "sixel", "off"), "auto", "choice",
            [C("auto", "自动探测"), C("sixel", "强制 Sixel"), C("off", "半块字符")]);
        AddFui("markdown-typographer", "排版与公式", "排版标点美化", "将直引号/省略号等美化为印刷标点",
            EntrySchema.Bool(), false, "toggle");
        AddFui("markdown-numbered-headings", "排版与公式", "标题自动编号", "为 Markdown 标题自动添加层级编号",
            EntrySchema.Bool(), false, "toggle");

        // 编辑与输入
        AddFui("copy-on-select", "编辑", "选中自动复制", "松手后自动复制所选对话文字",
            EntrySchema.Bool(), false, "toggle");
        AddFui("large-paste-lines", "编辑", "大粘贴弹窗阈值", "触发大粘贴处理菜单的最小行数（20–2000）",
            EntrySchema.IntRange(20, 2000, 10), 100, "number");
        AddFui("max-draft-rows", "编辑", "输入框最大行数", "输入框自动增高上限（2–16）",
            EntrySchema.IntRange(2, 16, 1), 6, "number");
        AddFui("emoji-autocomplete", "编辑", "Emoji 短码", "输入短码时提示本地 Emoji 候选",
            EntrySchema.Enum("auto", "off"), "auto", "choice",
            [C("auto", "自动"), C("off", "关闭")]);
        AddFui("vim-mode", "编辑", "Vim 模式", "启用 Insert/Normal 输入模式",
            EntrySchema.Bool(), false, "toggle");
        AddFui("enter-scheme", "按键", "Enter 方案", "选择 Enter 换行或发送",
            EntrySchema.Enum("newline", "send"), "newline", "choice",
            [C("newline", "Enter 换行"), C("send", "Enter 发送")]);

        // 侧栏排布
        AddFui("side-panel-tabs", "侧栏", "侧栏可见页签", "隐藏/显示侧栏扩展页签列表",
            EntrySchema.StringArray(64), Array.Empty<string>(), "list");
        AddFui("left-panel-open", "侧栏", "左侧栏默认打开", "左侧栏默认打开状态",
            EntrySchema.Bool(), false, "toggle");
        AddFui("left-panel-tab", "侧栏", "左侧栏默认页签", "左侧栏默认显示的扩展面板 ID",
            EntrySchema.Text(), "", "text");
        AddFui("left-panel-ratio", "侧栏", "左侧栏宽度比例", "左侧栏宽度占比（0.15–0.55）",
            EntrySchema.NumberRange(0.15, 0.55, 0.01), 0.28, "number");
        AddFui("left-panel-timeline", "侧栏", "左侧栏会话刻度", "左侧栏会话刻度条开关",
            EntrySchema.Bool(), true, "toggle");
        AddFui("right-panel-open", "侧栏", "右侧栏默认打开", "右侧栏默认打开状态",
            EntrySchema.Bool(), false, "toggle");
        AddFui("right-panel-tab", "侧栏", "右侧栏默认页签", "右侧栏默认显示的扩展面板 ID",
            EntrySchema.Text(), "", "text");
        AddFui("right-panel-ratio", "侧栏", "右侧栏宽度比例", "右侧栏宽度占比（0.15–0.55）",
            EntrySchema.NumberRange(0.15, 0.55, 0.01), 0.28, "number");
        AddFui("right-panel-timeline", "侧栏", "右侧栏会话刻度", "右侧栏会话刻度条开关",
            EntrySchema.Bool(), true, "toggle");

        // 终端与状态栏
        AddFui("hyperlinks", "终端", "超链接", "OSC 8 终端超链接渲染模式",
            EntrySchema.Enum("auto", "on", "off"), "auto", "choice",
            [C("auto", "自动"), C("on", "开启"), C("off", "关闭")]);
        AddFui("mouse-wheel", "终端", "鼠标滚轮", "滚轮滚动对话与侧栏",
            EntrySchema.Bool(), true, "toggle");
        AddFui("wheel-lines", "终端", "滚轮行数", "每次滚轮滚动行数（0–20，0 为自动）",
            EntrySchema.IntRange(0, 20, 1), 0, "number");
        AddFui("terminal-progress", "终端", "标签页进度环", "通过 OSC 9;4 显示执行进度环",
            EntrySchema.Enum("auto", "on", "off"), "auto", "choice",
            [C("auto", "自动"), C("on", "开启"), C("off", "关闭")]);
        AddFui("keyboard-protocol", "终端", "键盘报告协议", "终端键盘增强报告协议",
            EntrySchema.Enum("auto", "win32", "kitty", "modifyOtherKeys"), "auto", "choice",
            [C("auto", "自动"), C("win32", "Win32 Input"), C("kitty", "Kitty CSI-u"), C("modifyOtherKeys", "modifyOtherKeys")]);
        AddFui("status-segments", "状态栏", "状态分段", "底部状态栏显示的基础分段 ID 列表",
            EntrySchema.StringArray(16), new[] { "model", "project", "runtime", "queue" }, "list");
        AddFui("status-tools", "状态栏", "右下角工具徽标", "右下角固定显示的工具状态徽标 ID 列表",
            EntrySchema.StringArray(16), new[] { "context" }, "list");

        // 退出与会话命名
        AddFui("exit-while-running", "终端", "退出时运行中任务", "退出时存在运行中任务的处置策略",
            EntrySchema.Enum("ask", "background", "stop"), "ask", "choice",
            [C("ask", "首次询问"), C("background", "后台继续"), C("stop", "停止任务")]);
        AddFui("auto-title", "终端", "会话命名模式", "自动生成会话标题策略",
            EntrySchema.Enum("first", "every", "semi", "off"), "first", "choice",
            [C("first", "混合（首轮AI）"), C("every", "全自动"), C("semi", "半自动"), C("off", "全人工")]);
        AddFui("auto-title-interval", "终端", "全自动重命名间隔", "全自动模式下刷新标题的回合间隔（1–20）",
            EntrySchema.IntRange(1, 20, 1), 1, "number");
        AddFui("title-model", "终端", "会话命名模型", "自动命名使用的模型 ID（空为跟随主模型）",
            EntrySchema.Text(), "", "text");

        // 通知与提示音
        AddFui("desktop-notifications", "通知与提示音", "桌面通知", "终端协议桌面通知策略",
            EntrySchema.Enum("auto", "off", "on"), "auto", "choice",
            [C("auto", "自动"), C("off", "关闭"), C("on", "开启")]);
        AddFui("notification-sound", "通知与提示音", "通知提示音", "本机音频提示音总开关",
            EntrySchema.Bool(), true, "toggle");
        AddFui("sound-complete", "通知与提示音", "完成提示音", "回合完成提示音音色",
            EntrySchema.Text(), "chime", "text");
        AddFui("sound-attention", "通知与提示音", "问答与审批提示音", "ask_user 或审批请求提示音音色",
            EntrySchema.Text(), "bell", "text");
        AddFui("sound-error", "通知与提示音", "报错与崩溃提示音", "报错或异常提示音音色",
            EntrySchema.Text(), "error", "text");
        AddFui("sound-background", "通知与提示音", "后台任务提示音", "后台命令完成提示音音色",
            EntrySchema.Text(), "soft", "text");

        // FUI 快捷键（16 项）
        (string Id, string Label, string DefaultChord)[] keyActions =
        [
            ("commands", "打开命令面板", "ctrl+p"),
            ("search", "搜索对话正文", "ctrl+f"),
            ("tools", "工具详细视图", "ctrl+o"),
            ("tools-compact", "工具紧凑视图", "alt+h"),
            ("thoughts", "切换思考显示", "ctrl+t"),
            ("panel-left", "开关左侧栏", "ctrl+alt+l"),
            ("panel-right", "开关右侧栏", "ctrl+alt+r"),
            ("panel-timeline", "会话刻度预览", "ctrl+alt+t"),
            ("model", "切换模型与档位", "ctrl+alt+m"),
            ("thinking-cycle", "切换思考等级", "alt+t"),
            ("resume", "恢复历史会话", "ctrl+alt+o"),
            ("new-session", "新建会话", "ctrl+alt+n"),
            ("settings", "打开设置中心", "ctrl+alt+s"),
            ("copy-selection", "复制选中正文", "ctrl+shift+c"),
            ("plan-dock", "切换待办底栏", "ctrl+alt+p"),
            ("markdown-preview", "输入框 Markdown 预览", "alt+m"),
        ];
        foreach (var (id, label, defChord) in keyActions)
        {
            AddFui("key." + id, "按键", label, $"FUI 快捷键：{label}",
                EntrySchema.Text(), defChord, "text");
        }
    }
}
