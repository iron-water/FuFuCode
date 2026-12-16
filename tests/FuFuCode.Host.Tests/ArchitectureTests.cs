using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace FuFuCode.Host.Tests;

/// <summary>
/// 扩展体系的两把量尺（docs/design/extension-cleanup-plan.md 第 3 节）：
/// 拔除测试——宿主源码不得耦合扩展的 id、常量、专用动作、程序集名与源码路径；
/// 新增测试——每个挂载点用一个宿主不认识的夹具扩展走真实安装与激活路径，贡献必须生效。
/// 现有违规记在基线文件里，只减不增：多了是新违规，少了要求同步收紧基线（--shrink）。
/// </summary>
internal static class ArchitectureTests
{
    private static int _failures;

    public static async Task RunAsync(string root, bool shrink)
    {
        _failures = 0;
        var baselines = Path.Combine(root, "tests", "FuFuCode.Host.Tests");
        RemovalCheckRegression.Run();
        RemovalCheck.Run(root, Path.Combine(baselines, "removal-baseline.tsv"), shrink);
        await AdditionCheck.RunAsync(Path.Combine(baselines, "addition-baseline.tsv"), shrink);
        Console.WriteLine(_failures == 0 ? "PASS" : $"FAIL ({_failures})");
        if (_failures > 0) throw new InvalidOperationException($"ArchitectureTests failed ({_failures}).");
    }

    internal static void Fail(string message)
    {
        _failures++;
        Console.WriteLine("FAIL " + message);
    }

    internal static void Pass(string message) => Console.WriteLine("ok   " + message);



    /// <summary>基线写回：只在没有任何新增违规时调用，保证基线单调收紧。</summary>
    internal static void WriteBaseline(string path, string header, IEnumerable<string> lines)
    {
        var text = new StringBuilder(header).Append('\n');
        foreach (var line in lines) text.Append(line).Append('\n');
        File.WriteAllText(path, text.ToString(), new UTF8Encoding(false));
        Console.WriteLine("基线已收紧：" + path);
    }

    internal static IEnumerable<string> ReadBaseline(string path) => File.Exists(path)
        ? File.ReadAllLines(path).Where(line => line.Length > 0 && !line.StartsWith('#'))
        : [];
}

/// <summary>拔除测试：扫描 src/ 下全部宿主源码，按（扩展 id, 文件）计数违规。</summary>
internal static class RemovalCheck
{
    private const string Header = "# 拔除测试基线：<扩展 id>\t<宿主文件>\t<违规次数>。只减不增，收紧用 --shrink。";
    private static readonly string[] SourceExtensions = [".cs", ".axaml", ".xaml", ".csproj", ".props", ".targets"];
    private static readonly Regex StringConstant = new(@"\b(?:const|readonly|static)\s+(?:string|(?:global::)?(?:System\.)?String)\b");

    public static void Run(string root, string baselinePath, bool shrink)
    {
        var actual = Scan(root);
        var baseline = new Dictionary<(string Id, string File), int>();
        foreach (var line in ArchitectureTests.ReadBaseline(baselinePath))
        {
            var parts = line.Split('\t');
            baseline[(parts[0], parts[1])] = int.Parse(parts[2]);
        }

        // --shrink 也不能把新增违规写入空白或丢失的基线。
        var increased = false;
        var stale = 0;
        foreach (var ((id, file), count) in actual)
        {
            var allowed = baseline.GetValueOrDefault((id, file));
            if (count > allowed)
            {
                increased = true;
                ArchitectureTests.Fail($"拔除：{file} 新增引用扩展 {id}（{allowed} → {count}）");
            }
            else if (count < allowed) stale++;
        }
        stale += baseline.Keys.Count(key => !actual.ContainsKey(key));

        if (!increased && (shrink || stale > 0))
            ArchitectureTests.WriteBaseline(baselinePath, Header,
                actual.Select(pair => $"{pair.Key.Id}\t{pair.Key.File}\t{pair.Value}"));
        if (!increased)
            ArchitectureTests.Pass($"拔除：无新增违规（现存 {actual.Values.Sum()} 处 / " +
                $"{actual.Keys.Select(k => k.File).Distinct().Count()} 文件 / {actual.Keys.Select(k => k.Id).Distinct().Count()} 个扩展" +
                (stale > 0 ? $"；已自动收紧 {stale} 条过期基线" : "") + "）");
    }

    private sealed class Extension(string slug, string? manifestId)
    {
        public string Id => manifestId ?? slug;
        public HashSet<string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Constants { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Assemblies { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void AddAction(string? name)
        {
            // refresh、plan、jobs、context-refresh 等可能是宿主本身的通用命令。
            if (name is not null && Regex.IsMatch(name, @"^[a-zA-Z][\w-]*(?:[.:][\w-]+)+$")) Names.Add(name);
        }

        public SearchValues<string> Candidates() => SearchValues.Create(
            [slug, .. Names, .. Assemblies, .. Constants.Select(c => c.Split('.')[0])], StringComparison.OrdinalIgnoreCase);

        public Regex BuildPattern()
        {
            var terms = new List<string> { @"(?<![\w.-])ext[\\/]+" + Regex.Escape(slug) + @"(?![\w.-])" };
            foreach (var name in Names)
            {
                var literal = Regex.Escape(name);
                // 无限定的单词只按旧的精确字符串匹配，不把变量名、描述文字算作依赖。
                terms.Add(name.IndexOfAny(['.', ':', '-', '_']) < 0 ? "\"" + literal + "\"" :
                    @"(?<![\w.-])" + literal + @"(?![\w.-])");
            }
            foreach (var constant in Constants)
                terms.Add(@"(?<![\w-])" + Regex.Escape(constant).Replace(@"\.", @"\s*\.\s*") + @"(?![\w-])");
            foreach (var assembly in Assemblies)
                terms.Add(@"(?<![\w.])" + Regex.Escape(assembly) + @"(?![\w-])");
            // 一个位置只计一次，即使多个声明使用同一 ID 或同一程序集名。
            return new Regex(string.Join('|', terms), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
    }

    internal static SortedDictionary<(string Id, string File), int> Scan(string root)
    {
        var extensions = LoadExtensions(root);
        // 先找宿主重导出的扩展常量，再查使用点，不能依赖文件系统枚举顺序。
        var sources = new List<(string File, string Text)>();
        foreach (var file in SourceFiles(Path.Combine(root, "src"), extension: false))
        {
            var text = File.ReadAllText(file);
            if (Path.GetExtension(file).Equals(".cs", StringComparison.OrdinalIgnoreCase) &&
                text.Contains('"') && StringConstant.IsMatch(text))
                text = InspectCode(text, (symbol, value) =>
                {
                    foreach (var extension in extensions)
                        if (extension.Names.Contains(value)) extension.Constants.Add(symbol);
                });
            sources.Add((Path.GetRelativePath(root, file).Replace('\\', '/'), text));
        }
        var matchers = extensions.Select(e => (e.Id, Candidates: e.Candidates(), Pattern: e.BuildPattern())).ToArray();
        var actual = new SortedDictionary<(string Id, string File), int>();
        foreach (var (file, text) in sources)
        {
            CompilationUnitSyntax? syntax = null;
            foreach (var (id, candidates, pattern) in matchers)
            {
                // 绝大多数文件不含该扩展的任一词干，避免对每个文件重复做整篇正则回溯。
                if (!text.AsSpan().ContainsAny(candidates)) continue;
                var count = 0;
                foreach (var match in pattern.EnumerateMatches(text))
                {
                    if (file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                    {
                        syntax ??= CSharpSyntaxTree.ParseText(text).GetCompilationUnitRoot();
                        if (syntax.FindTrivia(match.Index).Kind() is SyntaxKind.SingleLineCommentTrivia or
                            SyntaxKind.MultiLineCommentTrivia or SyntaxKind.SingleLineDocumentationCommentTrivia or
                            SyntaxKind.MultiLineDocumentationCommentTrivia) continue;
                    }
                    count++;
                }
                if (count > 0) actual[(id, file)] = count;
            }
        }
        return actual;
    }

    private static bool ActiveDirectory(string directory)
    {
        var name = Path.GetFileName(directory);
        return !name.EndsWith(".local", StringComparison.OrdinalIgnoreCase) &&
            !name.Equals("future", StringComparison.OrdinalIgnoreCase) && name is not ("bin" or "obj" or "node_modules");
    }

    private static IEnumerable<string> SourceFiles(string directory, bool extension = true)
    {
        foreach (var file in Directory.EnumerateFiles(directory))
            if (SourceExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) yield return file;
        foreach (var child in Directory.EnumerateDirectories(directory))
        {
            if (Path.GetFileName(child) is "bin" or "obj" or "node_modules" ||
                extension && !ActiveDirectory(child) || File.GetAttributes(child).HasFlag(FileAttributes.ReparsePoint)) continue;
            foreach (var file in SourceFiles(child, extension)) yield return file;
        }
    }

    private static List<Extension> LoadExtensions(string root)
    {
        var result = new List<Extension>();
        foreach (var directory in Directory.EnumerateDirectories(Path.Combine(root, "ext")).Where(ActiveDirectory))
        {
            string? id = null;
            var manifest = Path.Combine(directory, "manifest.json");
            if (File.Exists(manifest))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(manifest));
                if (document.RootElement.TryGetProperty("id", out var value) && value.ValueKind == JsonValueKind.String)
                    id = value.GetString();
            }
            var extension = new Extension(Path.GetFileName(directory), id);
            if (!string.IsNullOrWhiteSpace(id)) extension.Names.Add(id);
            foreach (var file in SourceFiles(directory))
            {
                if (file.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    var declared = Regex.Match(File.ReadAllText(file), "<AssemblyName>([^<]+)</AssemblyName>");
                    extension.Assemblies.Add(declared.Success ? declared.Groups[1].Value.Trim() : Path.GetFileNameWithoutExtension(file));
                }
                else if (file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                {
                    InspectCode(File.ReadAllText(file), (symbol, value) =>
                    {
                        extension.Constants.Add(symbol);
                        if (symbol.Contains("Action", StringComparison.OrdinalIgnoreCase) || symbol.EndsWith("Id"))
                            extension.AddAction(value);
                    }, extension.AddAction);
                }
            }
            result.Add(extension);
        }
        return result;
    }

    // 只读语法树，不加载、运行或构建任何被扫描的扩展。常量拼接还原后替换原表达式，避免重复计数。
    private static string InspectCode(string text, Action<string, string> onConstant, Action<string?>? onAction = null)
    {
        var syntax = CSharpSyntaxTree.ParseText(text).GetCompilationUnitRoot();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var replacements = new Dictionary<ExpressionSyntax, string>();
        string? Value(ExpressionSyntax expression) => expression switch
        {
            LiteralExpressionSyntax { Token.Value: string literal } => literal,
            BinaryExpressionSyntax sum when sum.IsKind(SyntaxKind.AddExpression) &&
                Value(sum.Left) is { } left && Value(sum.Right) is { } right => left + right,
            ParenthesizedExpressionSyntax inner => Value(inner.Expression),
            IdentifierNameSyntax or MemberAccessExpressionSyntax => values.GetValueOrDefault(expression.ToString()),
            _ => null
        };
        foreach (var field in syntax.DescendantNodes().OfType<FieldDeclarationSyntax>())
        {
            if (field.Parent is not TypeDeclarationSyntax type || !(field.Modifiers.Any(SyntaxKind.ConstKeyword) ||
                field.Modifiers.Any(SyntaxKind.StaticKeyword) && field.Modifiers.Any(SyntaxKind.ReadOnlyKeyword))) continue;
            foreach (var variable in field.Declaration.Variables)
            {
                if (variable.Initializer?.Value is not { } expression || Value(expression) is not { } value) continue;
                var member = variable.Identifier.ValueText;
                var symbol = type.Identifier.ValueText + "." + member;
                values[member] = values[symbol] = value;
                onConstant(symbol, value);
                if (expression is BinaryExpressionSyntax || expression is LiteralExpressionSyntax literal && literal.Token.Text.Contains('\\'))
                    replacements.Add(expression, value);
            }
        }
        if (onAction is not null)
        {
            foreach (var list in syntax.DescendantNodes().OfType<ArgumentListSyntax>())
            {
                var target = list.Parent switch
                {
                    InvocationExpressionSyntax call => call.Expression.GetLastToken().ValueText,
                    ObjectCreationExpressionSyntax creation => creation.Type.GetLastToken().ValueText,
                    _ => null
                };
                var argument = list.Arguments.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText is "actionId" or "ActionId");
                if (target is "RegisterAction" or "AddAction" or "ExtensionPanelAction")
                    argument ??= list.Arguments.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText is "id" or "Id")
                        ?? list.Arguments.FirstOrDefault();
                if (argument is not null) onAction(Value(argument.Expression));
            }
        }
        return replacements.Count == 0 ? text : syntax.ReplaceNodes(replacements.Keys, (original, _) =>
            SyntaxFactory.LiteralExpression(SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal(replacements[original]))).ToFullString();
    }
}

/// <summary>独立临时仓库：验证检测器本身，不能用真实仓库的基线掩盖漏报或误报。</summary>
internal static class RemovalCheckRegression
{
    internal static void Run()
    {
        var root = Directory.CreateTempSubdirectory("fufucode-removal-");
        void Write(string relative, string content)
        {
            var file = Path.Combine(root.FullName, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, content);
        }
        try
        {
            Write("ext/lens/manifest.json", """{"id":"fixture.lens"}""");
            Write("ext/lens/Package.csproj", "<Project><AssemblyName>Fixtures.LensPackage</AssemblyName></Project>");
            Write("ext/lens/Actions.cs", """
                class LensKeys
                {
                    public const string Id = "fixture.lens";
                    public const string Show = "preview." + "lens";
                    public static readonly string ActionId = "lens:copy";
                    void Start() {
                        host.RegisterAction(title: "preview", id: "session.lens");
                        host.RegisterAction(Show);
                        _ = new SidebarPanelLine("item", ActionId: "lens.select");
                        _ = new ExtensionPanelAction("session.lens", "repeat", Run);
                        host.RegisterAction("plan");
                        _ = new ExtensionPanelAction("refresh", "common", Run);
                        host.RegisterAction("context-refresh");
                    }
                }
                """);
            Write("ext/future/lens/Legacy.csproj", "<Project />");
            Write("ext/private.local/manifest.json", """{"id":"private.fixture"}""");
            Write("ext/lens/scratch.local/Local.csproj", "<Project />");
            Write("src/obj/Generated.cs", "fixture.lens");
            Write("src/Ids.cs", """
                class HostKeys
                {
                    const string Prefix = "fixture.";
                    const string Plugin = Prefix + "lens";
                    static readonly string Escaped = "fixture\u002elens";
                }
                """);
            Write("src/References.cs", """
                Use("fixture.lens", "enable FIXTURE.LENS here", LensKeys.Id, HostKeys.Plugin);
                Use("session.lens", "preview.lens", "lens:copy", "lens.select", fixture.lens);
                """);
            Write("src/Layout.axaml", "<TextBlock>fixture.lens</TextBlock>");
            Write("src/Host.csproj", """<Item Include="..\ext\lens\**" Link="Fixtures.LensPackage.dll" />""");
            Write("src/Ignore.cs", """
                // fixture.lens is only documentation.
                Use("other.fixture.lens", "fixture.lens-more", "session.lenses", "unrelated.preview.lens");
                Use("plan", "refresh", "context-refresh", "context", "preview", Id, Shared.Id, Other.Plugin);
                Use("private.fixture", "ext/private.local", "ext/future/lens", "Legacy", "Local");
                """);
            var expected = new Dictionary<string, int>
            {
                ["src/Ids.cs"] = 2, ["src/References.cs"] = 9, ["src/Layout.axaml"] = 1, ["src/Host.csproj"] = 2
            };
            var actual = RemovalCheck.Scan(root.FullName);
            if (actual.Count != expected.Count || expected.Any(p => actual.GetValueOrDefault(("fixture.lens", p.Key)) != p.Value))
                throw new InvalidOperationException("拔除测试夹具计数不符：" + string.Join(", ", actual));
            ArchitectureTests.Pass("拔除夹具：ID、常量、限定动作、程序集和源码路径均可识别；通用词、相邻词及隔离目录不误报");
        }
        finally { root.Delete(recursive: true); }
    }
}

/// <summary>
/// 新增测试：对每个挂载点造一个宿主不认识的夹具扩展，走真实的安装→激活路径，检查贡献是否出现。
/// 基线列出当前已知走不通的挂载点。
/// </summary>
internal static class AdditionCheck
{
    private const string Header = "# 新增测试基线：当前走不通的挂载点（每行一个）。只减不增，收紧用 --shrink。";

    private enum Mount { Tools, PromptSection, SettingsSection, DataPanel, SidebarPanel }

    public static async Task RunAsync(string baselinePath, bool shrink)
    {
        var bootstrap = shrink && !File.Exists(baselinePath);
        var expected = ArchitectureTests.ReadBaseline(baselinePath).Select(line => line.Split('\t')[0]).ToHashSet();
        var failing = new SortedSet<string>(StringComparer.Ordinal);
        var increased = false;
        foreach (var mount in Enum.GetValues<Mount>())
        {
            var name = mount.ToString();
            var reason = await TryMountAsync(mount);
            if (reason is null)
            {
                ArchitectureTests.Pass($"新增：夹具扩展的 {name} 贡献无需改宿主即生效");
                continue;
            }
            failing.Add(name);
            if (bootstrap || expected.Contains(name)) Console.WriteLine($"base 新增：{name} 仍走不通（基线内）：{reason}");
            else
            {
                increased = true;
                ArchitectureTests.Fail($"新增：{name} 走不通：{reason}");
            }
        }
        var stale = expected.Where(name => !failing.Contains(name)).ToArray();
        if (!increased && (shrink || stale.Length > 0))
        {
            ArchitectureTests.WriteBaseline(baselinePath, Header, failing);
            if (stale.Length > 0)
                ArchitectureTests.Pass("新增：已自动收紧基线（" + string.Join(", ", stale) + " 已通过）");
        }
    }

    private static async Task<string?> TryMountAsync(Mount mount)
    {
        var id = "fixture." + mount.ToString().ToLowerInvariant();
        var root = Path.Combine(Path.GetTempPath(), "fufucode-arch-" + Guid.NewGuid().ToString("N"));
        var extRoot = Directory.CreateDirectory(Path.Combine(root, "ext")).FullName;
        var payload = Directory.CreateDirectory(Path.Combine(extRoot, id)).FullName;
        File.WriteAllText(Path.Combine(payload, "manifest.json"),
            JsonSerializer.Serialize(new
            {
                sdk = 2,
                id,
                version = "1.0.0",
                name = "Fixture " + mount,
                category = "tool",
                enabledByDefault = true,
                fumo = "Fixture.dll",
            }));
        File.WriteAllBytes(Path.Combine(payload, "Fixture.dll"), []);
        var dataRoot = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
        await using var runtime = new ExtensionRuntime(new()
        {
            DataRoot = dataRoot,
            Face = null,
            Roots = [extRoot],
            Factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
            {
                [id] = () => [new FixtureExtension(mount)],
            },
            WatchState = false,
        });
        try
        {
            await runtime.StartAsync(projectPath: null);
            var status = runtime.Status(id);
            if (status is null) return "未发现夹具扩展";
            if (status.Error is { Length: > 0 } error) return "激活失败：" + error;
            if (!status.IsActive) return $"未激活（phase={status.Phase}）";
            var hostSidebar = new FuFuCode.Daemon.HostExtensionService(runtime, () => null, new FuFuCode.Daemon.HostLog(new AppDataLayout(root)))
                .ReadSidebarPanels();
            var visible = mount switch
            {
                Mount.Tools => runtime.Tools.Capabilities.Any(c => c.Descriptor.Name == FixtureExtension.ToolName),
                Mount.PromptSection => runtime.ComposePrompt()?.Contains(FixtureExtension.PromptText, StringComparison.Ordinal) == true,
                Mount.SettingsSection => runtime.Settings.For(id).Count > 0,
                Mount.DataPanel => runtime.Panels.For(id).Count > 0
                    && runtime.SidebarPanels.Find("fixture") is null
                    && hostSidebar.All(p => !string.Equals(p.PanelId, "fixture", StringComparison.Ordinal)),
                Mount.SidebarPanel => runtime.SidebarPanels.Find(FixtureExtension.SidebarPanelId) is not null
                    && hostSidebar.Any(p => string.Equals(p.PanelId, FixtureExtension.SidebarPanelId, StringComparison.Ordinal)),
                _ => false,
            };
            return visible ? null : "已激活但贡献不可见";
        }
        catch (Exception error)
        {
            return error.GetType().Name + "：" + error.Message;
        }
        finally
        {
            await runtime.DisposeAsync();
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class FixtureExtension(Mount mount) : IExtension
    {
        public const string ToolName = "fixture_tool";
        public const string PromptText = "fixture prompt section";
        public const string SidebarPanelId = "fixture-sidebar";

        public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken = default)
        {
            switch (mount)
            {
                case Mount.Tools:
                    scope.AddTools(ExtensionToolScopeExtensions.Tool(
                        ToolName,
                        "fixture",
                        """{"type":"object"}""",
                        (call, _) => Task.FromResult(new PureToolResult(call.Id, true, "ok"))));
                    break;
                case Mount.PromptSection:
                    scope.AddPromptSection(() => PromptText);
                    break;
                case Mount.SettingsSection:
                    scope.AddSettings(new ExtensionSettingsSection("fixture", "Fixture", []));
                    break;
                case Mount.DataPanel:
                    scope.AddPanel(new ExtensionPanel("fixture", "Fixture",
                        () => new ExtensionPanelSnapshot("Fixture", [], [], [])));
                    break;
                case Mount.SidebarPanel:
                    scope.AddPanel(new ExtensionPanel(SidebarPanelId, "Fixture Sidebar",
                        () => new ExtensionPanelSnapshot("Fixture Sidebar", [], ["ok"], [], Badge: "1", Lines: [new("ok")]),
                        Sidebar: new SidebarPanelOptions(ShowInSidebar: true, Icon: "★", AppIconKey: "AppsList", ShortTitle: "夹", DefaultZone: SidebarZone.Right, Order: 99)));
                    break;
            }
            return Task.CompletedTask;
        }
    }
}
