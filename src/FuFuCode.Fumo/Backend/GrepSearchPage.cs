using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace FuFuCode.Core.Backend;

/// <summary>
/// 一次检索的输出预算与游标状态机。块由 <see cref="GrepFileScanner"/> 在**每个文件只读一遍**的扫描里产出，
/// 这里只负责按遍历顺序记账：真实字符计费、页脚只预留一次常量空间、命中块原子写入。
/// </summary>
internal sealed class GrepSearchPage
{
    internal const long DefaultFileLimit = 5 * 1024 * 1024;
    /// <summary><c>context_lines</c> 上限：足够覆盖一个完整函数体，同时仍受命中数与输出预算约束。</summary>
    internal const int MaxContextLines = 20;
    /// <summary><c>max_matches</c> 上限。</summary>
    internal const int MaxMatchesLimit = 1000;

    // 页面预算：留在 NativeAgentLoop 的 64K 剪枝阈值之下。页脚（游标、跳过说明、收敛提示）只预留一次常量空间，
    // 不再按每个命中行重复预扣——那是长路径下"100 行命中就凭空吃掉 30 KiB"的根因。
    private const int PageChars = 48 * 1024;
    private const int FooterReserve = 512;
    private const int BodyLimit = PageChars - FooterReserve;

    private readonly GrepOutputMode _mode;
    private readonly bool _multiline, _resumed;
    private readonly int _maxMatches, _context;
    private readonly long _fileLimit;
    private readonly List<Group> _groups = [];
    private readonly List<string> _notices = [];
    private int _matches, _bodyChars, _skippedLargeFiles, _skippedBinaryFiles, _nonUtf8Files;
    private long _skippedBytes, _totalHits;
    private volatile bool _full;
    private bool _matchLimit, _budgetStop, _cursorInvalid;
    private Group? _current;
    private Cursor? _resume, _lastHit;

    /// <summary>本页已写满：工作线程据此在块边界立刻收手。</summary>
    public bool Done => _full;

    /// <summary>游标文件还没在本次遍历里出现（可能已删除或不在范围内）。</summary>
    public bool CursorNotReached => _resume is not null;

    /// <summary>游标行越过文件末尾。</summary>
    public bool CursorInvalid => _cursorInvalid;

    private bool Aggregate => _mode != GrepOutputMode.Content;

    /// <summary>续页位置：content 模式为最后一处命中所在行；聚合模式行号为 0，表示"该文件之后"。</summary>
    internal readonly record struct Cursor(string File, int Line)
    {
        public static bool TryParse(string? text, out Cursor cursor)
        {
            cursor = default;
            if (string.IsNullOrEmpty(text)) return false;
            var split = text.IndexOf(':');
            if (split <= 0 || split == text.Length - 1 ||
                !int.TryParse(text.AsSpan(0, split), NumberStyles.None, CultureInfo.InvariantCulture, out var line) || line < 0)
                return false;
            cursor = new(text[(split + 1)..], line);
            return true;
        }

        public string Format() => FormattableString.Invariant($"{Line}:{File}");
    }

    private sealed class Group(string file)
    {
        public string File { get; } = file;
        public int Matches;
        public readonly StringBuilder Body = new();

        public int AppendLine(int number, bool match, string text)
        {
            var start = Body.Length;
            Body.Append(number).Append(match ? ": " : "- ").Append(text).Append('\n');
            return Body.Length - start;
        }

        public int AppendNote(string text)
        {
            var start = Body.Length;
            Body.Append("   ").Append(text).Append('\n');
            return Body.Length - start;
        }
    }

    public GrepSearchPage(GrepQuery query, int maxMatches, int context, Cursor? cursor,
        GrepOutputMode mode = GrepOutputMode.Content, long fileLimit = DefaultFileLimit)
    {
        _mode = mode;
        _multiline = query.Multiline;
        _fileLimit = fileLimit > 0 ? fileLimit : DefaultFileLimit;
        (_maxMatches, _context, _resume) = (maxMatches, context, cursor);
        _resumed = cursor is not null;
    }

    /// <summary>当前页面还需要的扫描预算：命中块数与字符数都按"离写满还差多少"下发，工作线程不做无用功。</summary>
    public GrepScanOptions ScanOptions() => new(_mode, _context, _fileLimit,
        Math.Clamp(_maxMatches - _matches, 1, GrepScanOptions.HitCeiling),
        Math.Clamp(BodyLimit - _bodyChars + 4096, 4096, GrepScanOptions.CharCeiling));

    /// <summary>
    /// 游标未到达时的串行判定：只比较展示路径，不开文件。
    /// 命中游标文件时返回 true 并给出续页起点行；聚合模式返回 <c>startAfter = -1</c>（跳过该文件本身）。
    /// </summary>
    public bool LocateCursor(string display, out int startAfter)
    {
        startAfter = 0;
        if (_resume is not { } cursor) return false;
        if (!string.Equals(cursor.File, display, StringComparison.Ordinal)) return false;
        _resume = null;
        if (Aggregate) { startAfter = -1; return true; }
        startAfter = cursor.Line;
        return true;
    }

    public void MarkCursorInvalid() => _cursorInvalid = true;

    /// <summary>登记一条可见提示（参数裁剪等），不静默改变语义。</summary>
    public void Note(string notice) => _notices.Add(notice);

    /// <summary>登记遍历期的跳过统计（默认排除目录、目录符号链接）。</summary>
    public void NoteTraversal(TraversalNotes? notes)
    {
        if (notes is null) return;
        if (notes.ExcludedDirectories > 0)
            _notices.Add($"已跳过 {notes.ExcludedDirectories} 个默认排除目录（bin、obj、node_modules、target 等）；" +
                         "需要检索它们请加 include_ignored: true");
        if (notes.LinkedDirectories > 0)
            _notices.Add($"已跳过 {notes.LinkedDirectories} 个目录符号链接/联接（不跟随，避免越出检索范围或成环）");
    }

    /// <summary>消费一个文件的扫描结论；返回 false 表示本页到此为止。</summary>
    public bool Accept(string display, GrepFileResult result)
    {
        if (_budgetStop) return false;
        if (result.NonUtf8) _nonUtf8Files++;
        if (result.Binary) { _skippedBinaryFiles++; return true; }
        if (result.Oversize) { _skippedLargeFiles++; _skippedBytes += result.Size; return true; }
        if (Aggregate) { AddAggregate(display, result.Count); return !_full; }
        if (result.Blocks is not { Count: > 0 } blocks) return true;
        foreach (var block in blocks)
        {
            // 命中上限已到：尾随上下文照收，再遇到命中块才收页（与 rg 的最后一处命中带上下文一致）。
            if (block.Hit > 0 && _matchLimit) return false;
            if (!AppendBlock(display, block)) return false;
        }
        return !_full;
    }

    private bool IsCurrent(string display) => _current is not null && string.Equals(_current.File, display, StringComparison.Ordinal);

    private Group EnsureGroup(string display)
    {
        if (IsCurrent(display)) return _current!;
        _current = new Group(display);
        _groups.Add(_current);
        return _current;
    }

    private bool AppendBlock(string display, GrepBlock block)
    {
        var header = IsCurrent(display) ? 0 : display.Length + 24;
        if (_bodyChars + header + block.Chars > BodyLimit)
        {
            // 已经有命中：命中块放不下就收页，游标停在上一个已完整输出的命中行。
            if (_matches > 0) { StopBudget(); return false; }
            // 空页仍放不下（only_matching 一行极多命中、或超长引导上下文）：按行截断，绝不报"路径过长"这种误导错误。
            return AppendTruncated(display, header, block);
        }
        AppendAll(display, header, block);
        return true;
    }

    private void AppendAll(string display, int header, GrepBlock block)
    {
        var group = EnsureGroup(display);
        _bodyChars += header;
        foreach (var row in block.Rows) _bodyChars += group.AppendLine(row.Number, row.Match, row.Text);
        if (block.Note is { } note) _bodyChars += group.AppendNote(note);
        group.Matches += block.Count;
        _matches += block.Count;
        if (block.Hit > 0) _lastHit = new Cursor(display, block.ResumeLine);
        if (_matches >= _maxMatches) { _full = true; _matchLimit = true; }
    }

    private bool AppendTruncated(string display, int header, GrepBlock block)
    {
        var group = EnsureGroup(display);
        _bodyChars += header;
        var shown = 0;
        foreach (var row in block.Rows)
        {
            if (_bodyChars + row.Chars > BodyLimit && shown > 0) break;
            _bodyChars += group.AppendLine(row.Number, row.Match, row.Text);
            shown++;
        }
        group.Matches += shown;
        _matches += shown;
        if (block.Hit > 0) _lastHit = new Cursor(display, block.ResumeLine);
        if (shown < block.Rows.Count)
            _bodyChars += group.AppendNote($"…[本处命中另有 {block.Rows.Count - shown} 处未展示]");
        StopBudget();
        return false;
    }

    private void StopBudget()
    {
        _full = true;
        _budgetStop = true;
    }

    /// <summary>登记一个聚合条目（纯路径或路径 + 计数）：只占一行预算，受 max_matches 条目数约束。</summary>
    private void AddAggregate(string display, int count)
    {
        if (count == 0) return;
        _groups.Add(new Group(display) { Matches = count });
        _totalHits += count;
        _lastHit = new Cursor(display, 0);
        _matches++;
        _bodyChars += display.Length + 16;
        if (_matches >= _maxMatches) { _full = true; _matchLimit = true; }
        else if (_bodyChars > BodyLimit) StopBudget();
    }

    /// <summary>页内按遍历顺序（与 cursor 续页顺序一致）输出。</summary>
    public string Format()
    {
        if (Aggregate) return FormatAggregate();
        var output = new StringBuilder();
        if (_groups.Count == 0) output.Append("未找到匹配项。");
        else
        {
            foreach (var group in _groups)
                output.Append("## ").Append(group.File).Append(" (").Append(group.Matches).Append(" 处命中)\n").Append(group.Body);
        }
        AppendNotices(output);
        AppendSkipNotes(output);
        if (_full && _lastHit is { } last)
        {
            output.Append('\n');
            output.Append(_matchLimit
                ? "\n[本页已达命中上限；保持原查询用 cursor 继续，或改用 output_mode: files_with_matches / count 只看文件与计数，" +
                  "或用更具体的 glob/pattern 收窄命中]"
                : "\n[本页已达输出字节预算；保持原查询用 cursor 继续，或改用 output_mode: files_with_matches / count，" +
                  "或收窄 glob/pattern 与 context_lines]");
            output.Append("\nnext_cursor: ").Append(JsonSerializer.Serialize(last.Format()));
        }
        return output.ToString().TrimEnd();
    }

    /// <summary>聚合模式输出：files_with_matches 每行一个路径，count 每行 `路径: 命中数`；附总计与续页游标。</summary>
    private string FormatAggregate()
    {
        var output = new StringBuilder();
        if (_groups.Count == 0)
        {
            output.Append("未找到匹配项。");
            AppendNotices(output);
            AppendSkipNotes(output);
            return output.ToString().TrimEnd();
        }
        foreach (var group in _groups)
        {
            output.Append(group.File);
            if (_mode == GrepOutputMode.Count) output.Append(": ").Append(group.Matches);
            output.Append('\n');
        }
        var unit = _multiline ? "处" : "行";
        output.Append(_full || _resumed ? "\n[本页 " : "\n[共 ").Append(_groups.Count).Append(" 个文件");
        if (_mode == GrepOutputMode.Count) output.Append("，").Append(_totalHits).Append(' ').Append(unit).Append("命中");
        output.Append(']');
        AppendNotices(output);
        AppendSkipNotes(output);
        if (_full && _lastHit is { } last)
        {
            output.Append(_matchLimit
                ? "\n\n[本页已达条目上限；保持原查询用 cursor 继续，或收窄 glob/pattern 减少命中文件]"
                : "\n\n[本页已达输出字节预算；保持原查询用 cursor 继续，或收窄 glob/pattern]");
            output.Append("\nnext_cursor: ").Append(JsonSerializer.Serialize(last.Format()));
        }
        return output.ToString().TrimEnd();
    }

    private void AppendNotices(StringBuilder output)
    {
        foreach (var notice in _notices) output.Append("\n[").Append(notice).Append(']');
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.#}GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#}MB",
        _ => $"{Math.Max(1, bytes / 1024)}KB",
    };

    private void AppendSkipNotes(StringBuilder output)
    {
        if (_skippedLargeFiles > 0)
            output.Append($"\n[另有 {_skippedLargeFiles} 个超过 {FormatSize(_fileLimit)} 的文件未参与检索（合计 {FormatSize(_skippedBytes)}）]");
        if (_skippedBinaryFiles > 0)
            output.Append($"\n[另有 {_skippedBinaryFiles} 个二进制文件未参与检索；需要文本内容请用 read_file 确认]");
        if (_nonUtf8Files > 0)
            output.Append($"\n[另有 {_nonUtf8Files} 个文件不是 UTF-8（可能是 GBK），其中的非 ASCII 文本无法匹配；需要时用 run_command 按原编码检索]");
    }
}
