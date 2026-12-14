using System.Threading.Channels;
using FuFuCode.Fui;

namespace FuFuCode.Fui.Tests;

internal static class MarkdownFeatureTests
{
    internal static async Task RunAsync()
    {
        SyntaxHighlighting();
        WideCharacters();
        StreamingFence();
        LinksAndHyperlinks();
        Mermaid();
        await LinkPickerAndCopyAsync();
        await LocalFileLinksAndClickOpenAsync();
    }

    private static void SyntaxHighlighting()
    {
        var samples = new (string Language, string Code, Ink Expected)[]
        {
            ("csharp", "public string Name = \"值\"; // note", Ink.SyntaxKeyword),
            ("powershell", "$name = Get-Process -Name pwsh # note", Ink.SyntaxProperty),
            ("json", "{\"name\": \"值\", \"ok\": true, \"n\": 1}", Ink.SyntaxProperty),
            ("javascript", "const fn = (x) => `值${x}`; // note", Ink.SyntaxKeyword),
            ("typescript", "interface User { name: string }", Ink.SyntaxType),
            ("python", "def f(x):\n    return \"值\" # note", Ink.SyntaxKeyword),
            ("bash", "for f in *.sh; do echo \"$f\"; done # note", Ink.SyntaxKeyword),
            ("rust", "fn main() { let x: i32 = 1; }", Ink.SyntaxKeyword),
            ("go", "func main() { fmt.Println(\"x\") }", Ink.SyntaxKeyword),
            ("sql", "SELECT id FROM users WHERE id = 1; -- note", Ink.SyntaxKeyword),
            ("diff", "+added\n-removed\n@@ -1 +1 @@", Ink.DiffAdded)
        };
        foreach (var sample in samples)
        {
            var source = "```" + sample.Language + "\n" + sample.Code + "\n```";
            var rows = Render(source, 80);
            var codeRows = rows.Where(row => row.Ink == Ink.Code).ToArray();
            Require(codeRows.Length != 0, sample.Language + " emitted code rows");
            Require(codeRows.SelectMany(row => row.Spans is null ? Enumerable.Empty<StyledSpan>() : row.Spans)
                    .Any(span => span.Ink == sample.Expected),
                sample.Language + " uses " + sample.Expected);
            CheckSpans(rows, "syntax " + sample.Language);
        }

        var csharp = Render("```csharp\npublic string Name = \"值\";\n```", 30);
        var frame = new TerminalLayout().Arrange(
            new TuiView("/p", "s", "m", "就绪", [new("assistant", "```csharp\npublic string Name = \"值\";\n```")],
                "", 0, 0, null), 60, 16);
        Require(csharp.Any(row => row.Spans?.Any(span => span.Ink == Ink.SyntaxType) == true),
            "C# type has a semantic span");
        var trueColor = TuiTheme.Resolve("dark", colorTerm: "truecolor");
        var ansi256 = TuiTheme.Resolve("dark", term: "xterm-256color");
        var ansi16 = TuiTheme.Resolve("dark", term: "vt100");
        var noColor = TuiTheme.Resolve("dark", noColor: true, colorTerm: "truecolor");
        Require(trueColor.Style(Ink.SyntaxKeyword).Contains("38;2;", StringComparison.Ordinal), "truecolor syntax");
        Require(ansi256.Style(Ink.SyntaxKeyword).Contains("38;5;", StringComparison.Ordinal), "256-color syntax");
        Require(!ansi16.Style(Ink.SyntaxKeyword).Contains("38;", StringComparison.Ordinal), "16-color syntax");
        Require(!noColor.Style(Ink.SyntaxKeyword).Contains("38;", StringComparison.Ordinal), "NO_COLOR syntax");
        var hyperlinks = TuiHyperlinkPolicy.Disabled;
        var rich = TerminalSurface.Diff(null, frame, trueColor, hyperlinks);
        var degraded = TerminalSurface.Diff(null, frame, ansi16, hyperlinks);
        var plain = TerminalSurface.Diff(null, frame, noColor, hyperlinks);
        var frameCode = frame.Rows.Single(row => row.Text.Contains("public string", StringComparison.Ordinal));
        Require(frameCode.Spans is { Count: >= 2 } &&
            string.Concat(frameCode.Spans.Select(span => span.Text)) == frameCode.Text &&
            frameCode.Spans.Select(span => span.Ink).Distinct().Count() >= 2,
            "card framing preserves multiple syntax spans");
        Require(rich.Contains("38;2;", StringComparison.Ordinal), "painted truecolor spans");
        Require(degraded.Contains("[9", StringComparison.Ordinal) && !degraded.Contains("38;5;", StringComparison.Ordinal),
            "painted 16-color spans");
        Require(!plain.Contains("38;", StringComparison.Ordinal) && plain.Contains("public", StringComparison.Ordinal),
            "NO_COLOR keeps readable code");
    }

    private static void WideCharacters()
    {
        const string source = "```csharp\nvar 文本 = \"中文🙂e\\u0301\";\n```";
        var rows = Render(source, 12);
        Require(rows.All(row => TerminalText.Width(row.Text) <= 12), "code wrap respects wide glyph cells");
        Require(rows.Any(row => row.Text.Contains('中')) && rows.Any(row => row.Text.Contains("🙂", StringComparison.Ordinal)),
            "wide glyphs remain visible");
        CheckSpans(rows, "wide syntax rows");
    }

    private static void StreamingFence()
    {
        var markdown = new MarkdownLines();
        var source = "```csharp\npublic class Sample";
        markdown.Project(source, 36);
        var before = Rows(markdown);
        var body = before[1];
        Require(!before.Any(row => row.Text == "```" && row != before[0]), "unclosed fence has no fabricated closer");

        source += "\n    public void Run() => Console.WriteLine(\"x\");";
        markdown.Project(source, 36);
        var afterAppend = Rows(markdown);
        Require(afterAppend[1] == body, "streamed syntax keeps completed body rows stable");
        Require(afterAppend[1].Spans is not null, "streamed body is highlighted");

        source += "\n```";
        markdown.Project(source, 36);
        var final = Rows(markdown);
        Require(final[1] == body, "final fence does not restyle a settled line");
        Require(final.Count(row => row.Ink == Ink.CodeFence) == 2, "final frame has both fences");
        Require(source.Contains("public class Sample", StringComparison.Ordinal), "source text is not rewritten");
    }

    private static void LinksAndHyperlinks()
    {
        var lines = new[]
        {
            new TuiLine("assistant",
                "[Docs](https://example.com/a_(b)) and https://example.org/x?q=1.\n" +
                "`https://inline.example/not-a-link`\n```\nhttps://code.example/not-a-link\n```")
        };
        var targets = MarkdownLinks.Extract(lines);
        Eq(2, targets.Count, "Markdown and bare URL targets are indexed once");
        Eq("Docs", targets[0].Label, "Markdown label retained");
        Eq("https://example.com/a_(b)", targets[0].Url, "balanced URL parentheses retained");
        Eq("https://example.org/x?q=1", targets[1].Url, "bare URL sentence punctuation trimmed");
        var choices = MarkdownLinks.Choices(lines);
        Eq("https://example.com/a_(b)", choices[0].Detail, "picker detail is the exact URL");
        var extras = MarkdownLinks.Extract([
            new("assistant", "[Site](https://www.example.com \"title\") and www.example.net/path.")
        ]);
        Eq(2, extras.Count, "titled Markdown link and www target are indexed");
        Eq("https://www.example.com", extras[0].Url, "Markdown title is not copied into the URL");
        Eq("https://www.example.net/path", extras[1].Url, "www target is normalized for copying");

        var rows = Render("[Docs](https://example.com/a_(b)) and `https://inline.example`", 90);
        CheckSpans(rows, "link spans");
        var linked = rows.SelectMany(row => row.Spans is null ? Enumerable.Empty<StyledSpan>() : row.Spans)
            .Where(span => span.Link is not null).ToArray();
        Require(linked.Length != 0 && linked.All(span => span.Link == "https://example.com/a_(b)"),
            "only prose URL is decorated as a link: " +
            string.Join(" | ", rows.SelectMany(row => row.Spans is null ? Enumerable.Empty<StyledSpan>() : row.Spans)
                .Select(span => $"{span.Text}={span.Link}")));

        var spans = StyledSpanList.From([
            new StyledSpan("Docs ", Ink.Assistant),
            new StyledSpan("https://example.com/a_(b)", Ink.Link, "https://example.com/a_(b)")
        ]);
        var frame = new TerminalFrame(80, [new("Docs https://example.com/a_(b)", Ink.Assistant, Spans: spans)],
            -1, 0, 1, 0);
        var enabled = TuiHyperlinkPolicy.Resolve("on", noColor: false, terminalSupportsLinks: false);
        var disabled = TuiHyperlinkPolicy.Resolve("off", noColor: false, terminalSupportsLinks: true);
        var blocked = TuiHyperlinkPolicy.Resolve("on", noColor: true, terminalSupportsLinks: true);
        var on = TerminalSurface.Diff(null, frame, TuiTheme.Unstyled, enabled);
        var off = TerminalSurface.Diff(null, frame, TuiTheme.Unstyled, disabled);
        var noColor = TerminalSurface.Diff(null, frame, TuiTheme.Unstyled, blocked);
        Require(on.Contains("\x1b]8;;https://example.com", StringComparison.Ordinal), "OSC 8 emitted when forced on");
        Require(!off.Contains("\x1b]8;", StringComparison.Ordinal), "off keeps readable text only");
        Require(!noColor.Contains("\x1b]8;", StringComparison.Ordinal), "NO_COLOR suppresses OSC 8");
        Require(enabled.Wrap("visible", "javascript:alert(1)") == "visible", "unsafe scheme is not linked");
        Require(!enabled.Wrap("visible", "https://x/\x1b]8;;inject").Contains('\x1b'), "control injection is refused");
        var cleaned = enabled.Wrap("safe\x1b[31m text", "https://example.com");
        Require(!cleaned.Contains("[31m", StringComparison.Ordinal) && cleaned.Contains("safe text", StringComparison.Ordinal),
            "display controls are stripped before OSC wrapping");
    }

    private static void Mermaid()
    {
        const string source = """
            flowchart TD
              A[开始] -->|成功| B{可用?}
              B -->|是| C[完成]
              B -->|否| D[重试]
            """;
        Require(MermaidDiagram.TryRender(source, 80, out var diagram, out _), "TD flowchart renders");
        var td = string.Join('\n', diagram);
        Require(td.Contains("开始", StringComparison.Ordinal) && td.Contains("成功", StringComparison.Ordinal) &&
            td.Contains("可用?", StringComparison.Ordinal) && td.Contains('┌') && td.Contains('▼'),
            "TD direction, 2D boxes, nodes and conditional edges are visible");
        Require(diagram.All(line => TerminalText.Width(line) <= 80 && !line.Any(char.IsControl)),
            "TD diagram is terminal safe");

        const string lr = "flowchart LR\n A[输入] -->|确认| B[输出]";
        Require(MermaidDiagram.TryRender(lr, 60, out var horizontal, out _), "LR flowchart renders");
        var lrText = string.Join('\n', horizontal);
        Require(lrText.Contains("输入", StringComparison.Ordinal) && lrText.Contains("输出", StringComparison.Ordinal) &&
            lrText.Contains('┌') && lrText.Contains('▶'), "LR direction uses 2D boxes and horizontal arrows");
        Require(MermaidDiagram.TryRender("flowchart TD\nA[开始]-->B[结束]", 40, out var compact, out _) &&
            compact.Any(line => line.Contains("结束", StringComparison.Ordinal)),
            "compact --> edges without surrounding spaces render");

        var unsupported = Render("```mermaid\nquadrantChart\n  title Reach\n```", 80);
        var unsupportedText = string.Join('\n', unsupported.Select(row => row.Text));
        Require(unsupportedText.Contains("此 Mermaid 子集不支持", StringComparison.Ordinal) &&
            unsupportedText.Contains("quadrantChart", StringComparison.Ordinal),
            "unsupported Mermaid states the limit and preserves source");

        var supported = Render("```mermaid\n" + source + "\n```", 80);
        var supportedText = string.Join('\n', supported.Select(row => row.Text));
        Require(supportedText.Contains("开始", StringComparison.Ordinal) && supportedText.Contains('┌'),
            "Mermaid fence reaches Markdown frame");

        Require(MermaidDiagram.TryRender("sequenceDiagram\nparticipant A\nparticipant B\nA->>B: hello\nB-->>A: ok", 80,
                out var sequence, out _) && sequence.Any(line => line.Contains("hello", StringComparison.Ordinal)) &&
                sequence.Any(line => line.Contains('│')) && sequence.Any(line => line.Contains('▶')),
            "sequenceDiagram renders 2D participant boxes, lifelines, and labeled arrows");
        var sequenceFence = Render("```mermaid\nsequenceDiagram\nA->>B: hello\n```", 80);
        Require(sequenceFence.Any(row => row.Text.Contains("hello", StringComparison.Ordinal) && row.Text.Contains('│')),
            "sequenceDiagram reaches Markdown frame");
        var shorthand = Render("mermaid:\nflowchart TD\nA[开始] --> B[结束]", 80);
        Require(shorthand.Any(row => row.Text.Contains("开始", StringComparison.Ordinal)),
            "mermaid: shorthand reaches Markdown frame");
        Require(MermaidDiagram.TryRender("stateDiagram-v2\n[*] --> Ready\nReady --> Done : finish", 80,
                out var state, out _) && state.Any(line => line.Contains("Ready", StringComparison.Ordinal)) &&
                state.Any(line => line.Contains("Done", StringComparison.Ordinal)),
            "stateDiagram renders transitions");
        Require(MermaidDiagram.TryRender("classDiagram\nclass User {\n+string name\n}\nUser --> Order : owns", 80,
                out var @class, out _) && @class.Any(line => line.Contains("+string name", StringComparison.Ordinal)),
            "classDiagram renders members");
        Require(MermaidDiagram.TryRender("erDiagram\nCUSTOMER ||--o{ ORDER : places", 80,
                out var er, out _) && er.Any(line => line.Contains("CUSTOMER", StringComparison.Ordinal) &&
                line.Contains("places", StringComparison.Ordinal)),
            "erDiagram renders relationships");
        Require(MermaidDiagram.TryRender("xychart-beta\nx-axis [A B]\nbar [1 3]", 60,
                out var chart, out _) && chart.Any(line => line.Contains("A", StringComparison.Ordinal) &&
                line.Contains('█')),
            "xychart renders bars");
        Require(MermaidDiagram.TryRender("pie\n  title Demo\n  \"Alpha\" : 60\n  \"Beta\" : 40", 60,
                out var pie, out _) && pie.Any(line => line.Contains("Alpha", StringComparison.Ordinal) &&
                line.Contains('█')),
            "pie renders proportional bars");
    }

    private static async Task LinkPickerAndCopyAsync()
    {
        var session = new LinkSession();
        var clipboard = new RecordingClipboard();
        var ui = new TuiController(session, CancellationToken.None, clipboard: clipboard);
        try
        {
            Type(ui, "/copy");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            for (var i = 0; i < 400 && ui.View().Overlay is null; i++)
            {
                ui.Update();
                await Task.Delay(5);
            }
            var overlay = ui.View().Overlay;
            Require(overlay is { Kind: FuiOverlayKind.Copy } &&
                overlay.Items.Any(c => c.Detail?.Contains("https://example.com/a_(b)", StringComparison.Ordinal) == true),
                "/copy indexes URL targets from assistant responses");
            Type(ui, "URL 1");
            Key(ui, ConsoleKey.Enter);
            Eq("https://example.com/a_(b)", clipboard.Text, "/copy writes the exact URL");
            Require(ui.View().Overlay is null && ui.View().Lines.Any(line => line.Text.Contains("已复制", StringComparison.Ordinal)),
                "copy reports success without opening an external site");
            Eq(LinkSession.Original, session.History[0].Text, "link indexing never rewrites exported transcript text");
        }
        finally { await ui.FinishAsync(); }
    }

    private static async Task LocalFileLinksAndClickOpenAsync()
    {
        var tempBase = Path.Combine(Path.GetTempPath(), "fufucode-filelinks-" + Guid.NewGuid().ToString("N")[..8]);
        var projectRoot = Path.Combine(tempBase, "repo");
        var srcDir = Path.Combine(projectRoot, "src");
        var docsDir = Path.Combine(projectRoot, "docs");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(docsDir);
        var demoCs = Path.Combine(srcDir, "Demo.cs");
        var noteMd = Path.Combine(docsDir, "My Note.md");
        var readmeMd = Path.Combine(projectRoot, "README.md");
        var outsideTxt = Path.Combine(tempBase, "outside.txt");
        File.WriteAllText(demoCs, "class Demo {}\n");
        File.WriteAllText(noteMd, "# Note\n");
        File.WriteAllText(readmeMd, "# Repo\n");
        File.WriteAllText(outsideTxt, "outside\n");
        FuiFileLinks.ClearCacheForTests();

        try
        {
            var expectedDemoUri = FuiFileLinks.BuildFileUri(demoCs);
            var expectedDemoL42 = FuiFileLinks.BuildFileUri(demoCs, 42);
            var expectedDemoL15 = FuiFileLinks.BuildFileUri(demoCs, 15);
            var expectedNoteUri = FuiFileLinks.BuildFileUri(noteMd);
            var expectedReadmeUri = FuiFileLinks.BuildFileUri(readmeMd);

            // 1. Explicit Markdown links (file:/// and relative + URL-encoded), inline code, and bare paths.
            var md = new MarkdownLines();
            var source =
                $"[Demo.cs]({expectedDemoL42}) and [RelDemo](src/Demo.cs:15) and [My Note](docs/My%20Note.md)\n" +
                $"Inline `src/Demo.cs:15` and `src/Missing.cs`\n" +
                $"Bare src/Demo.cs:15, README.md, {demoCs}, and src/Missing.cs.";
            md.Project(source, 140, MarkdownRenderOptions.Default, projectRoot);
            var rows = Rows(md);
            CheckSpans(rows, "local file links");

            // Explicit file links render clean label without noisy (file:///...) suffix.
            Require(!rows[0].Text.Contains("file:///", StringComparison.Ordinal),
                "explicit file Markdown link omits noisy (file:///...) suffix: " + rows[0].Text);
            var row0Links = rows[0].Spans!.Where(s => s.Link is not null).ToArray();
            Require(row0Links.Any(s => s.Text == "Demo.cs" && s.Link == expectedDemoL42),
                "explicit file:/// link preserves #L42 target");
            Require(row0Links.Any(s => s.Text == "RelDemo" && s.Link == expectedDemoL15),
                "relative Markdown link resolves with :15 line anchor");
            Require(row0Links.Any(s => s.Text == "My Note" && s.Link == expectedNoteUri),
                "URL-encoded relative Markdown link unescapes spaces");

            // Inline code existing path -> Ink.Link; missing path -> stays Ink.Code without Link.
            var row1Spans = rows[1].Spans!;
            Require(row1Spans.Any(s => s.Text == "src/Demo.cs:15" && s.Ink == Ink.Link && s.Link == expectedDemoL15),
                "inline code existing file path becomes clickable link");
            Require(row1Spans.Any(s => s.Text == "src/Missing.cs" && s.Ink == Ink.Code && s.Link is null),
                "inline code non-existent file stays plain code");

            // Bare prose existing paths -> linked; missing path -> unlinked.
            var bareSpans = rows.Skip(2).SelectMany(r => r.Spans ?? (IEnumerable<StyledSpan>)[]).ToArray();
            Require(bareSpans.Any(s => s.Text == "src/Demo.cs:15" && s.Link == expectedDemoL15),
                "bare relative path with line anchor linked");
            Require(bareSpans.Any(s => s.Text == "README.md" && s.Link == expectedReadmeUri),
                "bare root filename linked");
            Require(bareSpans.Any(s => s.Text == demoCs && s.Link == expectedDemoUri),
                "bare absolute path linked");
            Require(!bareSpans.Any(s => s.Text.Contains("Missing.cs", StringComparison.Ordinal) && s.Link is not null),
                "bare non-existent path stays unlinked");

            // 2. Security & OSC 8 hygiene.
            Require(!TuiHyperlinkPolicy.IsSafeLocalFileUri("file://evil/share/a.txt"), "UNC file:// rejected");
            Require(!FuiFileLinks.TryResolveExisting(@"\\evil\share\a.txt", projectRoot, out _), "UNC backslash path rejected");
            Require(!FuiFileLinks.TryResolveExisting("../outside.txt", projectRoot, out _), "relative traversal outside projectRoot rejected");
            Require(!FuiFileLinks.TryResolveMarkdownLink("javascript:alert(1)", projectRoot, out _), "javascript scheme rejected");
            Require(!FuiFileLinks.TryResolveMarkdownLink("file://evil/share/a.txt", projectRoot, out _), "UNC markdown file link rejected");

            var enabled = TuiHyperlinkPolicy.Resolve("on", noColor: false, terminalSupportsLinks: false);
            var osc = enabled.Wrap("Demo.cs", expectedDemoL42);
            Require(osc.Contains($"\x1b]8;;{expectedDemoUri}\x1b\\Demo.cs\x1b]8;;\x1b\\", StringComparison.Ordinal),
                "OSC 8 wraps local file:/// stripping #L42 fragment on wire: " + osc);
            Require(enabled.Wrap("Bad", "file://evil/share/a.txt") == "Bad", "OSC 8 rejects UNC file URI");
            Require(enabled.Wrap("run.bat", "file:///C:/tmp/run.bat") == "run.bat", "OSC 8 suppresses executable .bat links");
            Require(enabled.Wrap("script.ps1", "file:///C:/tmp/script.ps1") == "script.ps1", "OSC 8 suppresses shell-unsafe .ps1 links");
            Eq($"{demoCs}:42", FuiFileLinks.FormatForCopy(expectedDemoL42), "FormatForCopy renders clean local path:line");

            // 3. End-to-end click, Ctrl+click, right-click, and user attachment card opening via TuiController.
            var openedTargets = new List<string>();
            var clipboard = new RecordingClipboard();
            var session = new FileLinkSession(projectRoot, [
                new("user", "[项目文件：src/Demo.cs]\nclass Demo {}\n[文件结束]"),
                new("assistant", "Open [Demo.cs](src/Demo.cs#L42) or https://example.com/docs")
            ]);
            var ui = new TuiController(session, CancellationToken.None,
                clipboard: clipboard,
                openLink: target =>
                {
                    openedTargets.Add(target);
                    return new(true, "OPENED:" + target);
                });
            try
            {
                var layout = new TerminalLayout();
                var frame = layout.Arrange(ui.View(), 100, 24);
                ui.UpdateLayoutMetrics(100, 0, 0, lastFrame: frame);

                var links = frame.Mouse?.TranscriptLinks;
                Require(links is { Count: >= 2 }, "transcript publishes file and web link zones");

                // Find file link zone in assistant row and web link zone in assistant row.
                (int Row, MouseZone Zone)? demoLink = null;
                (int Row, MouseZone Zone)? webLink = null;
                (int Row, MouseZone Zone)? cardLink = null;
                foreach (var (rowIdx, zones) in links!)
                {
                    foreach (var z in zones)
                    {
                        if (z.Action == expectedDemoL42) demoLink ??= (rowIdx, z);
                        else if (z.Action == "https://example.com/docs") webLink ??= (rowIdx, z);
                        else if (z.Action == expectedDemoUri) cardLink ??= (rowIdx, z);
                    }
                }
                Require(demoLink is not null, "assistant file link zone exists");
                Require(webLink is not null, "assistant web link zone exists");
                Require(cardLink is not null, "submitted user attachment card exposes clickable file link");

                var chatOffsetX = frame.Mouse!.ChatOffsetX;

                // Plain left-click on local file link -> opens file.
                var clickDemo = new MouseEvent(0, chatOffsetX + demoLink!.Value.Zone.Start, demoLink.Value.Row, false, MouseWheel.None, false, true);
                var hitDemo = MouseInput.HitTest(frame.Mouse, clickDemo);
                Eq(MouseHitKind.TranscriptLink, hitDemo.Kind, "plain left-click hits transcript file link");
                ui.Mouse(clickDemo, 20, frame.MaxScroll, 10, hitDemo);
                Eq(1, openedTargets.Count, "plain left-click opens local file link");
                Eq(expectedDemoL42, openedTargets[0], "opened target preserves #L42");

                // Ctrl+Left-Click (button 16) on local file link -> also opens file.
                var ctrlClickDemo = new MouseEvent(16, chatOffsetX + demoLink.Value.Zone.Start, demoLink.Value.Row, false, MouseWheel.None, false, true);
                var ctrlHitDemo = MouseInput.HitTest(frame.Mouse, ctrlClickDemo);
                Eq(MouseHitKind.TranscriptLink, ctrlHitDemo.Kind, "Ctrl+left-click hits transcript file link");
                ui.Mouse(ctrlClickDemo, 20, frame.MaxScroll, 10, ctrlHitDemo);
                Eq(2, openedTargets.Count, "Ctrl+left-click also opens local file link");

                // Right-click (button 2) on local file link -> copies clean local path:line without opening.
                var rightClickDemo = new MouseEvent(2, chatOffsetX + demoLink.Value.Zone.Start, demoLink.Value.Row, false, MouseWheel.None, false, false);
                ui.Mouse(rightClickDemo, 20, frame.MaxScroll, 10, MouseHit.None);
                Eq(2, openedTargets.Count, "right-click does not open file");
                Eq($"{demoCs}:42", clipboard.Text, "right-click copies clean local path:line");

                // Plain left-click on web URL -> copies URL (preserves existing behavior).
                var clickWeb = new MouseEvent(0, chatOffsetX + webLink!.Value.Zone.Start, webLink.Value.Row, false, MouseWheel.None, false, true);
                var hitWeb = MouseInput.HitTest(frame.Mouse, clickWeb);
                ui.Mouse(clickWeb, 20, frame.MaxScroll, 10, hitWeb);
                Eq(2, openedTargets.Count, "plain left-click on web URL copies instead of opening");
                Eq("https://example.com/docs", clipboard.Text, "plain left-click copies web URL");

                // Ctrl+Left-Click on web URL -> opens in browser.
                var ctrlClickWeb = new MouseEvent(16, chatOffsetX + webLink.Value.Zone.Start, webLink.Value.Row, false, MouseWheel.None, false, true);
                var ctrlHitWeb = MouseInput.HitTest(frame.Mouse, ctrlClickWeb);
                ui.Mouse(ctrlClickWeb, 20, frame.MaxScroll, 10, ctrlHitWeb);
                Eq(3, openedTargets.Count, "Ctrl+left-click opens web URL");
                Eq("https://example.com/docs", openedTargets[2], "Ctrl+left-click passes exact web URL");

                // Left-click on submitted user attachment card -> opens attached file.
                var clickCard = new MouseEvent(0, chatOffsetX + cardLink!.Value.Zone.Start, cardLink.Value.Row, false, MouseWheel.None, false, true);
                var hitCard = MouseInput.HitTest(frame.Mouse, clickCard);
                Eq(MouseHitKind.TranscriptLink, hitCard.Kind, "attachment card hit resolves as transcript link");
                ui.Mouse(clickCard, 20, frame.MaxScroll, 10, hitCard);
                Eq(4, openedTargets.Count, "clicking attachment card opens local file");
                Eq(expectedDemoUri, openedTargets[3], "attachment card opens exact file URI");
            }
            finally { await ui.FinishAsync(); }
        }
        finally
        {
            FuiFileLinks.ClearCacheForTests();
            try { Directory.Delete(tempBase, recursive: true); } catch { }
        }
    }

    private static void Type(TuiController ui, string text)
    {
        foreach (var ch in text) ui.Key(new(ch, (ConsoleKey)0, false, false, false), 20, 40);
    }

    private static void Key(TuiController ui, ConsoleKey key, bool ctrl = false) =>
        ui.Key(new('\0', key, false, false, ctrl), 20, 40);

    private static MarkdownLines.Row[] Render(string source, int width)
    {
        var markdown = new MarkdownLines();
        markdown.Project(source, width);
        return Rows(markdown);
    }

    private static MarkdownLines.Row[] Rows(MarkdownLines markdown) =>
        Enumerable.Range(0, markdown.Count).Select(index => markdown[index]).ToArray();

    private static void CheckSpans(IEnumerable<MarkdownLines.Row> rows, string context)
    {
        foreach (var row in rows)
        {
            if (row.Spans is null) continue;
            Eq(row.Text, string.Concat(row.Spans.Select(span => span.Text)), context + " spans cover text");
            Require(!row.Text.Any(char.IsControl), context + " text has no terminal controls");
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Eq<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{message}: expected [{expected}], got [{actual}]");
    }

    private sealed class RecordingClipboard : IFuiClipboard
    {
        internal string? Text { get; private set; }
        public FuiClipboardResult CopyText(string text)
        {
            Text = text;
            return new(true, text.EnumerateRunes().Count(), System.Text.Encoding.UTF8.GetByteCount(text), null);
        }
    }

    private sealed class LinkSession : ITuiSession
    {
        internal const string Original =
            "[Docs](https://example.com/a_(b)) and https://example.org/x?q=1";
        public string Project => "project";
        public string Id => "links";
        public string? Model => "loopback";
        public IReadOnlyList<TuiLine> History { get; } = [new("assistant", Original)];
        public ChannelReader<TuiEvent> Events { get; } = Channel.CreateUnbounded<TuiEvent>().Reader;
        public Task SendAsync(string text, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FileLinkSession(string project, IReadOnlyList<TuiLine> history) : ITuiSession
    {
        public string Project => project;
        public string Id => "file-links";
        public string? Model => "loopback";
        public IReadOnlyList<TuiLine> History => history;
        public ChannelReader<TuiEvent> Events { get; } = Channel.CreateUnbounded<TuiEvent>().Reader;
        public Task SendAsync(string text, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
