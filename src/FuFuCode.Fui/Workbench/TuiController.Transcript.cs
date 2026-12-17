namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private const string OutlineFooter = "↑↓ 选择 · Enter 定位 · F5 刷新 · Esc 关闭";
    private const string TranscriptFooter = "Tab 过滤 · ↑↓ 选择 · Enter 定位 · F5 刷新 · Esc 关闭";
    private const string CopyFooter = "↑↓ 选择 · Enter 复制 · Esc 关闭";
    private FuiTranscriptFilter _transcriptFilter;
    private FuiCopyCatalog _copyCatalog = FuiCopyCatalog.Empty;
    private FuiTranscriptCatalog _transcriptCatalog = FuiTranscriptCatalog.Empty;
    private long _transcriptGeneration;
    private long _outlineGeneration = -1;
    private long _outlineRefreshedAt;

    private const string DraftImagePreviewSourcePrefix = "draft-image-preview:";

    private void AppendLine(string kind, string text, string? source = null, ToolCallSnapshot? tool = null,
        IReadOnlyList<TuiImage>? images = null)
    {
        _lines.Add(new(kind, text, tool, images));
        _lineSources.Add(source);
        NoteTranscriptAppended(kind);
        _transcriptGeneration++;
        Dirty = true;
    }

    private void RemoveSentDraftImagePreviews(IReadOnlyCollection<FileAttachment> sentFiles)
    {
        var count = Math.Min(_lines.Count, _lineSources.Count);
        if (count == 0) return;

        bool ShouldRemovePreviewAt(int index)
        {
            var source = _lineSources[index];
            if (source is null || !source.StartsWith(DraftImagePreviewSourcePrefix, StringComparison.Ordinal))
                return false;

            var previewPath = source[DraftImagePreviewSourcePrefix.Length..];
            foreach (var file in sentFiles)
            {
                if (SamePath(file.Path, previewPath))
                    return true;
            }
            for (var i = 0; i < _attachments.Count; i++)
            {
                if (SamePath(_attachments[i].Path, previewPath))
                    return false;
            }
            return true;
        }

        var hasRemoval = false;
        for (var i = 0; i < count; i++)
        {
            if (ShouldRemovePreviewAt(i))
            {
                hasRemoval = true;
                break;
            }
        }
        if (!hasRemoval) return;

        var oldCount = _lines.Count;
        var newIndexForOld = new int[oldCount];
        var write = 0;
        for (var read = 0; read < oldCount; read++)
        {
            if (read < count && ShouldRemovePreviewAt(read))
            {
                newIndexForOld[read] = -1;
                continue;
            }
            newIndexForOld[read] = write;
            if (write != read)
            {
                _lines[write] = _lines[read];
                if (read < _lineSources.Count) _lineSources[write] = _lineSources[read];
            }
            write++;
        }
        _lines.RemoveRange(write, oldCount - write);
        if (_lineSources.Count > write)
            _lineSources.RemoveRange(write, _lineSources.Count - write);

        if (_indices.Count > 0)
        {
            var staleIds = new List<string>();
            var remappedIds = new List<(string Id, int Index)>();
            foreach (var (id, oldIdx) in _indices)
            {
                var mapped = (uint)oldIdx < (uint)oldCount ? newIndexForOld[oldIdx] : -1;
                if (mapped < 0) staleIds.Add(id);
                else if (mapped != oldIdx) remappedIds.Add((id, mapped));
            }
            foreach (var id in staleIds) _indices.Remove(id);
            foreach (var (id, mapped) in remappedIds) _indices[id] = mapped;
        }

        if (_deltas.Count > 0)
        {
            var remappedDeltas = new Dictionary<int, System.Text.StringBuilder>(_deltas.Count);
            foreach (var (oldIdx, sb) in _deltas)
            {
                var mapped = (uint)oldIdx < (uint)oldCount ? newIndexForOld[oldIdx] : -1;
                if (mapped >= 0) remappedDeltas[mapped] = sb;
            }
            _deltas = remappedDeltas;
        }

        if (_toolOverrides.Count > 0)
        {
            var remappedOverrides = new Dictionary<int, string>(_toolOverrides.Count);
            foreach (var (oldIdx, state) in _toolOverrides)
            {
                var mapped = (uint)oldIdx < (uint)oldCount ? newIndexForOld[oldIdx] : -1;
                if (mapped >= 0) remappedOverrides[mapped] = state;
            }
            _toolOverrides = remappedOverrides;
        }

        if (_scrollTarget is { } st)
        {
            _scrollTarget = (uint)st < (uint)oldCount && newIndexForOld[st] >= 0
                ? newIndexForOld[st]
                : null;
        }

        _transcriptGeneration++;
        if (!_drainingBackgroundTab) MarkSidebarContextDirty();
        Dirty = true;
    }

    private void OpenCopy()
    {
        var lines = _lines.ToArray();
        var sources = _lineSources.ToArray();
        var session = _active.Id;
        Begin("copy", ct => Task.Run(() => new Result(
            Copy: FuiTranscriptWorkbench.BuildCopy(lines, sources, session)), ct), cancellable: true);
    }

    private void OpenTranscript(string query = "")
    {
        var lines = _lines.ToArray();
        var sources = _lineSources.ToArray();
        var filterQuery = query.Trim();
        Begin("transcript", ct => Task.Run(() =>
        {
            var catalog = FuiTranscriptWorkbench.Build(lines, sources);
            return new Result(Transcript: catalog, Query: filterQuery);
        }, ct), cancellable: true);
    }

    private void OpenInfo()
    {
        if (_active is not IFuiSessionInspector inspector)
        {
            Error("当前会话没有可证明的会话详情接口。");
            return;
        }
        var drafts = _attachments.Count;
        var currentVersion = FuiDoctor.ShortBuildLabel();
        var liveCtxTokens = CurrentContextTokens();
        var liveCtxWindow = CurrentContextWindow();
        var threshold = CurrentCompactionThreshold();
        var checkRemote = _active is IFuiDoctorSession;
        Begin("info", async ct =>
        {
            var inspectTask = inspector.InspectAsync(ct);
            var versionTask = checkRemote
                ? FuiVersionChecker.CheckLatestAsync(RunningFuiBuild, force: false, timeoutMs: 3000, ct: ct)
                : Task.FromResult(FuiVersionChecker.GetQuickSnapshot(RunningFuiBuild));
            await Task.WhenAll(inspectTask, versionTask).ConfigureAwait(false);
            var info = await inspectTask.ConfigureAwait(false);
            var ver = await versionTask.ConfigureAwait(false);
            _versionSnapshot = ver;
            return new Result(Action: new(FuiTranscriptWorkbench.FormatInfo(
                info,
                drafts,
                currentVersion,
                ver.Summary,
                liveCtxTokens,
                liveCtxWindow,
                threshold)));
        }, cancellable: true);
    }

    private void Retry()
    {
        if (_active is not IFuiSessionInspector inspector)
        {
            Error("当前会话没有可证明的重试接口。");
            return;
        }
        Begin("retry", async ct =>
        {
            var text = await inspector.RetryLastUserAsync(ct);
            return new Result(Action: new($"已重发上一条用户消息：{FuiTranscriptWorkbench.MarkdownSummary(text)}"));
        });
    }

    private void OpenCopyPicker(FuiCopyCatalog catalog)
    {
        _copyCatalog = catalog;
        OpenPicker("copy", "复制", catalog.Choices, options: new(
            PreserveOrder: true, Footer: CopyFooter, Kind: FuiOverlayKind.Copy));
    }

    private void OpenTranscriptPicker(FuiTranscriptCatalog catalog, string query = "")
    {
        _transcriptCatalog = catalog;
        _outlineGeneration = _transcriptGeneration;
        _outlineRefreshedAt = 0;
        OpenPicker("transcript", "对话 · " + FuiTranscriptWorkbench.FilterLabel(_transcriptFilter),
            catalog.Choices(_transcriptFilter), query: query, options: new(
                PreserveOrder: true, Footer: TranscriptFooter, Kind: FuiOverlayKind.Transcript));
    }

    private void CycleTranscriptFilter(bool backward)
    {
        if (_picker is not { } picker) return;
        var query = picker.View.Query;
        _transcriptFilter = FuiTranscriptWorkbench.NextFilter(_transcriptFilter, backward);
        _picker = new("对话 · " + FuiTranscriptWorkbench.FilterLabel(_transcriptFilter),
            _transcriptCatalog.Choices(_transcriptFilter), query, options: new(
                PreserveOrder: true, Footer: TranscriptFooter, Kind: FuiOverlayKind.Transcript));
        Dirty = true;
    }

    private void RefreshTranscript(bool force)
    {
        if (_pickerAction != "transcript" || _picker is not { } picker) return;
        var now = Environment.TickCount64;
        if (!force && (_transcriptGeneration == _outlineGeneration || now - _outlineRefreshedAt < 350)) return;
        var lines = _lines.ToArray();
        var sources = _lineSources.ToArray();
        _transcriptCatalog = FuiTranscriptWorkbench.Build(lines, sources);
        picker.ReplaceChoices(_transcriptCatalog.Choices(_transcriptFilter));
        _outlineGeneration = _transcriptGeneration;
        _outlineRefreshedAt = now;
        Dirty = true;
    }

    private void RefreshOpenTranscriptPanels()
    {
        if (_pickerAction == "transcript") RefreshTranscript(force: false);
    }

    private void LocateTranscriptChoice(FuiChoice choice)
    {
        var separator = choice.Value.IndexOf(':');
        if (separator < 0 || !int.TryParse(choice.Value.AsSpan(separator + 1), out var index) ||
            (uint)index >= (uint)_lines.Count)
        {
            Error("所选项已不在当前对话中，未跳转。");
            return;
        }
        _scrollTarget = index;
        if (_lines[index].Kind == "thinking") _showThinking = true;
        if (_lines[index].Kind == "tool") (_expandTools, _detailedTools) = (true, true);
        _status = "已定位 · " + TerminalText.SingleLine(choice.Label);
    }

    private void CopyChoice(FuiChoice choice)
    {
        if (!_copyCatalog.Targets.TryGetValue(choice.Value, out var target))
        {
            Error("复制目标已失效，请重新打开 /copy。");
            return;
        }
        var result = _clipboard.CopyText(target.Text);
        if (!result.Success)
        {
            Error($"复制失败：{result.Error ?? "未知原因"}");
            return;
        }
        Info($"已复制 {result.Characters} 字符 · {result.Bytes} 字节（UTF-8）");
    }
}
