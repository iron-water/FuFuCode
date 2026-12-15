using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuFuCode.Core;

namespace FuFuCode.App.ViewModels;

public enum WorkspaceChangeScope { Workspace, SessionWrites }

public sealed partial class WorkspacePanelChangedFileViewModel : ViewModelBase
{
    public WorkspacePanelChangedFileViewModel(ChangedFile source, string root)
    {
        Source = source;
        FullPath = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, source.Path));
        var name = System.IO.Path.GetFileName(source.Path.Replace('/', System.IO.Path.DirectorySeparatorChar));
        Name = name.Length > 0 ? name : source.Path;
        Folder = source.Path.Length > Name.Length
            ? source.Path[..(source.Path.Length - Name.Length - 1)]
            : string.Empty;
    }

    public ChangedFile Source { get; }
    public string Path => Source.Path;
    public string FullPath { get; }
    public string Name { get; }
    public string Folder { get; }
    public string Extension => System.IO.Path.GetExtension(Name).TrimStart('.').ToLowerInvariant();
    public int? AddedLines => Source.AddedLines;
    public int? RemovedLines => Source.RemovedLines;
    public bool HasLineCounts => Source.AddedLines is not null || Source.RemovedLines is not null;
    public bool HasFolder => Folder.Length > 0;
    [ObservableProperty] private bool _isSelected;
    public string AddedText => Source.AddedLines is { } added ? "+" + added : string.Empty;
    public string RemovedText => Source.RemovedLines is { } removed ? "−" + removed : string.Empty;
    public bool HasAdded => Source.AddedLines is > 0;
    public bool HasRemoved => Source.RemovedLines is > 0;
    public string StatusMark => Source.Kind switch
    {
        "added" or "untracked" or "written" => "A",
        "deleted" or "missing" => "D",
        "renamed" => "R",
        "copied" => "C",
        "unmerged" => "!",
        "type-changed" => "T",
        _ => "M",
    };
    public string? OldPath => Source.OldPath;
    public bool HasOldPath => OldPath is not null;
    public bool IsNew => Source.IsNew == true;
    public bool IsDeleted => Source.IsDeleted == true;
    public bool IsBinary => Source.IsBinary == true;
}

public sealed partial class WorkspaceChangeGroupViewModel : ViewModelBase
{
    public WorkspaceChangeGroupViewModel(string folder)
    {
        Folder = folder;
        Header = folder.Length == 0 ? "根目录" : folder;
    }

    public string Folder { get; }
    public string Header { get; }
    public ObservableCollection<WorkspacePanelChangedFileViewModel> Files { get; } = new();
    [ObservableProperty] private bool _isExpanded = true;
    public bool IsCollapsed => !IsExpanded;
    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(IsCollapsed));
    public string CountText => Files.Count.ToString();
}

public sealed partial class WorkspaceChangeGroupRowViewModel : ViewModelBase
{
    public WorkspaceChangeGroupRowViewModel(WorkspaceChangeGroupViewModel group) => Group = group;
    public WorkspaceChangeGroupViewModel Group { get; }
    public string Header => Group.Header;
    public string CountText => Group.CountText;
    public bool IsExpanded => Group.IsExpanded;
    public bool IsCollapsed => Group.IsCollapsed;
}

/// <summary>工作区变更列表与逐行 Diff 视图模型。</summary>
public sealed partial class WorkspaceChangesViewModel : ViewModelBase, IDisposable
{
    private readonly Func<string, Task> _copyText;
    private Func<CancellationToken, Task<ChangeRangeReport>>? _workspaceQuery;
    private Func<CancellationToken, Task<ChangeRangeReport>>? _sessionQuery;
    private CancellationTokenSource? _changeCancellation;
    private string _contextIdentity = string.Empty;
    private int _changeGeneration;
    private int _diffGeneration;
    private bool _suppressRowSync;
    private bool _disposed;

    public WorkspaceChangesViewModel(Func<string, Task> copyText)
    {
        _copyText = copyText ?? throw new ArgumentNullException(nameof(copyText));
    }

    public string ProjectPath { get; private set; } = string.Empty;
    public string? SessionId { get; private set; }
    public bool IsMock { get; private set; }

    public ObservableCollection<WorkspacePanelChangedFileViewModel> Changes { get; } = new();
    public ObservableCollection<object> ChangeRows { get; } = new();
    private readonly List<WorkspaceChangeGroupViewModel> _groups = new();
    public IReadOnlyList<WorkspaceChangeGroupViewModel> ChangeGroups => _groups;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWorkspaceScope))]
    [NotifyPropertyChangedFor(nameof(IsSessionScope))]
    private WorkspaceChangeScope _selectedScope;
    public bool IsWorkspaceScope => SelectedScope == WorkspaceChangeScope.Workspace;
    public bool IsSessionScope => SelectedScope == WorkspaceChangeScope.SessionWrites;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChangesEmpty))]
    [NotifyPropertyChangedFor(nameof(IsChangeListEmpty))]
    private bool _isChangesLoading;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChangesError))]
    [NotifyPropertyChangedFor(nameof(IsChangesEmpty))]
    [NotifyPropertyChangedFor(nameof(IsChangeListEmpty))]
    private string? _changesError;
    [ObservableProperty] private string _changesRoot = string.Empty;
    [ObservableProperty] private string _changesUpdatedText = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasExcludedPaths))]
    [NotifyPropertyChangedFor(nameof(ExcludedPathsText))]
    private int _excludedPaths;

    public bool HasExcludedPaths => ExcludedPaths > 0;
    public string ExcludedPathsText => $"已排除 {ExcludedPaths} 个超出项目范围的工具路径";
    public bool HasChangesError => ChangesError is not null;
    public bool HasChanges => Changes.Count > 0;
    public bool IsChangesEmpty => !IsChangesLoading && !HasChangesError && !HasChanges;
    public bool IsChangeListEmpty => IsChangesEmpty;

    [ObservableProperty] private WorkspacePanelChangedFileViewModel? _selectedChange;
    public bool HasSelectedChange => SelectedChange is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChangeFilter))]
    private string _changeFilter = string.Empty;
    public bool HasChangeFilter => ChangeFilter.Trim().Length > 0;
    public bool HasFilteredOut => HasChangeFilter && Changes.Count > 0 && ChangeRows.Count == 0;

    [ObservableProperty] private object? _selectedChangeRow;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChangeListVisible))]
    [NotifyPropertyChangedFor(nameof(IsChangeListNarrow))]
    private bool _isChangePaneWide;
    public bool IsChangeListVisible => IsChangePaneWide || !HasSelectedChange;
    public bool IsChangeListNarrow => !IsChangePaneWide;

    [ObservableProperty] private bool _isDark = true;
    [ObservableProperty] private string _copyFeedback = string.Empty;

    public string AddedTotalText => "+" + Changes.Sum(file => file.AddedLines ?? 0);
    public string RemovedTotalText => "−" + Changes.Sum(file => file.RemovedLines ?? 0);
    public bool HasTotals => Changes.Any(file => file.HasLineCounts);

    // ── Diff 状态 ──
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDiffModel))]
    private DiffViewModel? _diffModel;
    [ObservableProperty] private string _diffStatus = "选择文件查看差异";
    [ObservableProperty] private bool _isDiffLoading;
    [ObservableProperty] private bool _isDiffBinary;
    [ObservableProperty] private string _diffNote = string.Empty;
    [ObservableProperty] private bool _isWordWrapEnabled;
    [ObservableProperty] private double _diffRowWidth;

    public bool WordWrapUserOverride { get; private set; }
    public string WordWrapText => IsWordWrapEnabled ? "关闭自动换行" : "自动换行";
    internal DiffSides? DiffSides { get; private set; }
    public bool HasDiffModel => DiffModel is not null;
    public bool HasDiffNote => DiffNote.Length > 0;
    public bool HasDiffStatus => DiffStatus.Length > 0;

    partial void OnIsWordWrapEnabledChanged(bool value)
    {
        DiffModel?.Wrap = value;
        OnPropertyChanged(nameof(WordWrapText));
    }

    partial void OnDiffNoteChanged(string value) => OnPropertyChanged(nameof(HasDiffNote));
    partial void OnDiffStatusChanged(string value) => OnPropertyChanged(nameof(HasDiffStatus));
    partial void OnDiffModelChanged(DiffViewModel? value)
    {
        if (value is not null)
        {
            value.RowWidth = DiffRowWidth;
            value.Wrap = IsWordWrapEnabled;
        }
    }

    partial void OnDiffRowWidthChanged(double value) => DiffModel?.RowWidth = value;

    public void AttachContext(
        string projectPath,
        string? sessionId,
        Func<CancellationToken, Task<ChangeRangeReport>> workspaceQuery,
        Func<CancellationToken, Task<ChangeRangeReport>> sessionQuery,
        bool mock = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var full = Path.GetFullPath(projectPath);
        var identity = full + "|" + (sessionId ?? "no-session");
        _workspaceQuery = workspaceQuery;
        _sessionQuery = sessionQuery;
        ProjectPath = full;
        SessionId = sessionId;
        IsMock = mock;
        OnPropertyChanged(nameof(ProjectPath));
        OnPropertyChanged(nameof(SessionId));
        OnPropertyChanged(nameof(IsMock));
        if (_contextIdentity != identity)
        {
            _contextIdentity = identity;
            _changeCancellation?.Cancel();
            _changeGeneration++;
            Changes.Clear();
            ClearChangeRows();
            SelectedChange = null;
            ChangesError = null;
            IsChangesLoading = false;
            ChangesRoot = string.Empty;
            ChangesUpdatedText = string.Empty;
            ExcludedPaths = 0;
            CopyFeedback = string.Empty;
            NotifyChangeRows();
        }
    }

    public void AttachMock(string projectPath)
    {
        var root = Path.GetFullPath(projectPath);
        AttachContext(root, "mock-session",
            _ => Task.FromResult(CreateMockReport(root, WorkspaceChangeScope.Workspace)),
            _ => Task.FromResult(CreateMockReport(root, WorkspaceChangeScope.SessionWrites)),
            mock: true);
    }

    public void SetDarkTheme(bool dark)
    {
        if (IsDark == dark) return;
        IsDark = dark;
        if (SelectedChange is not null && DiffModel is not null) _ = RefreshSelectedDiffAsync();
    }

    internal void ToggleWordWrap()
    {
        WordWrapUserOverride = true;
        IsWordWrapEnabled = !IsWordWrapEnabled;
    }

    internal void ExpandGap(DiffViewModel model, DiffRowViewModel gap)
    {
        if (DiffSides is null) return;
        model.ExpandGap(gap, DiffSides);
    }

    internal async Task CopyDiffTextAsync()
    {
        if (DiffModel is null) return;
        var text = string.Join(Environment.NewLine, DiffModel.Rows
            .Where(row => row.IsBody)
            .Select(row => row.OldNumber.PadLeft(5) + " " + row.NewNumber.PadLeft(5) + " " + row.Marker + row.Text));
        try { await _copyText(text); CopyFeedback = "已复制差异文本"; }
        catch (Exception error) { CopyFeedback = "复制失败：" + error.Message; }
    }

    [RelayCommand]
    private async Task CopyChangePathAsync()
    {
        if (SelectedChange is null) return;
        try { await _copyText(SelectedChange.FullPath); CopyFeedback = "已复制完整路径"; }
        catch (Exception error) { CopyFeedback = "复制失败：" + error.Message; }
    }

    [RelayCommand] private void WorkspaceScope() => SelectedScope = WorkspaceChangeScope.Workspace;
    [RelayCommand] private void SessionScope() => SelectedScope = WorkspaceChangeScope.SessionWrites;

    partial void OnSelectedScopeChanged(WorkspaceChangeScope value)
    {
        SelectedChange = null;
        Changes.Clear();
        ClearChangeRows();
        ChangesRoot = string.Empty;
        ExcludedPaths = 0;
        NotifyChangeRows();
        if (_workspaceQuery is not null) _ = RefreshChangesAsync();
    }

    partial void OnSelectedChangeRowChanged(object? value)
    {
        if (value is WorkspaceChangeGroupRowViewModel header)
        {
            header.Group.IsExpanded = !header.Group.IsExpanded;
            _suppressRowSync = true;
            SelectedChangeRow = null;
            _suppressRowSync = false;
            return;
        }
        if (_suppressRowSync) return;
        SelectedChange = value as WorkspacePanelChangedFileViewModel;
    }

    partial void OnChangeFilterChanged(string value)
    {
        RebuildChangeGroups();
        OnPropertyChanged(nameof(HasChangeFilter));
    }

    partial void OnSelectedChangeChanged(WorkspacePanelChangedFileViewModel? value)
    {
        CopyFeedback = string.Empty;
        foreach (var file in Changes) file.IsSelected = ReferenceEquals(file, value);
        if (!_suppressRowSync)
        {
            _suppressRowSync = true;
            SelectedChangeRow = value;
            _suppressRowSync = false;
        }
        OnPropertyChanged(nameof(HasSelectedChange));
        OnPropertyChanged(nameof(IsChangeListVisible));
        _ = RefreshSelectedDiffAsync();
    }

    public async Task SelectPathAsync(string? filePath)
    {
        await RefreshChangesAsync();
        if (string.IsNullOrWhiteSpace(filePath)) return;
        var norm = filePath.Replace('\\', '/');
        var match = Changes.FirstOrDefault(f =>
            string.Equals(f.Path.Replace('\\', '/'), norm, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(f.FullPath, filePath, StringComparison.OrdinalIgnoreCase));
        if (match is not null) SelectedChange = match;
    }

    [RelayCommand]
    public async Task RefreshChangesAsync()
    {
        if (_disposed) return;
        _changeCancellation?.Cancel();
        _changeCancellation?.Dispose();
        _changeCancellation = new();
        var cancellation = _changeCancellation.Token;
        var generation = ++_changeGeneration;
        IsChangesLoading = true;
        ChangesError = null;
        try
        {
            var query = IsWorkspaceScope ? _workspaceQuery : _sessionQuery;
            var report = query is null
                ? new ChangeRangeReport(IsWorkspaceScope ? "workspace" : "session-writes", ProjectPath, false, [], "context-unavailable")
                : await query(cancellation);
            if (generation != _changeGeneration || _disposed) return;
            ApplyReport(report);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (generation == _changeGeneration && !_disposed)
            {
                Changes.Clear();
                ClearChangeRows();
                SelectedChange = null;
                ChangesError = $"变更查询失败：{error.Message}";
                NotifyChangeRows();
            }
        }
        finally { if (generation == _changeGeneration && !_disposed) IsChangesLoading = false; }
    }

    public void ApplyReport(ChangeRangeReport report)
    {
        var selectedPath = SelectedChange?.Path;
        Changes.Clear();
        ChangesRoot = report.Root;
        ExcludedPaths = report.ExcludedToolPaths;
        ChangesUpdatedText = $"已刷新 {DateTimeOffset.Now:HH:mm:ss}";
        if (!report.Available)
        {
            ChangesError = ErrorText(report.Error);
            SelectedChange = null;
        }
        else
        {
            ChangesError = null;
            foreach (var file in report.Files) Changes.Add(new(file, report.Root));
            SelectedChange = Changes.FirstOrDefault(x => x.Path == selectedPath);
        }
        RebuildChangeGroups();
        if (SelectedChange is { } current)
            foreach (var file in Changes) file.IsSelected = ReferenceEquals(file, current);
        NotifyChangeRows();
    }

    internal async Task RefreshSelectedDiffAsync()
    {
        var generation = ++_diffGeneration;
        var selected = SelectedChange;
        var identity = _contextIdentity;
        DiffModel = null;
        DiffSides = null;
        IsDiffBinary = false;
        DiffNote = string.Empty;
        if (selected is null)
        {
            DiffStatus = "选择文件查看差异";
            IsDiffLoading = false;
            return;
        }

        DiffStatus = string.Empty;
        IsDiffLoading = true;
        var dark = IsDark;
        try
        {
            var root = ChangesRoot.Length > 0 ? ChangesRoot : ProjectPath;
            var diff = await DiffQuery.FileAsync(root, selected.Path);
            if (_disposed || generation != _diffGeneration || identity != _contextIdentity) return;

            if (diff.Error is not null) { DiffStatus = ErrorText(diff.Error); return; }
            if (diff.IsBinary == true) { IsDiffBinary = true; DiffStatus = "二进制文件，无法显示逐行差异"; return; }

            var sides = await DiffQuery.SidesAsync(root, selected.Path);
            if (_disposed || generation != _diffGeneration || identity != _contextIdentity) return;

            var model = await Task.Run(() => DiffViewModel.Build(diff, sides, selected.Extension, dark));
            if (_disposed || generation != _diffGeneration || identity != _contextIdentity) return;

            DiffSides = sides;
            DiffModel = model;
            DiffStatus = string.Empty;
            var notes = new List<string>();
            if (diff.Hunks.Count == 0) notes.Add("没有文本差异");
            if (diff.Truncated) notes.Add("差异过长，仅显示前一部分");
            if (sides.Truncated) notes.Add("文件过大，已跳过语法着色");
            if (SelectedScope == WorkspaceChangeScope.SessionWrites) notes.Add("显示的是 Git 当前工作树差异，不是会话前后的快照");
            DiffNote = string.Join("  ", notes);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (generation == _diffGeneration && identity == _contextIdentity) DiffStatus = "差异读取失败：" + error.Message;
        }
        finally
        {
            if (generation == _diffGeneration && identity == _contextIdentity) IsDiffLoading = false;
        }
    }

    private void RebuildChangeGroups()
    {
        _groups.Clear();
        var filter = ChangeFilter.Trim();
        var visible = string.IsNullOrEmpty(filter)
            ? Changes.AsEnumerable()
            : Changes.Where(file => file.Path.Contains(filter, StringComparison.OrdinalIgnoreCase));
        foreach (var group in visible.GroupBy(file => file.Folder, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var item = new WorkspaceChangeGroupViewModel(group.Key);
            foreach (var file in group.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)) item.Files.Add(file);
            item.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(WorkspaceChangeGroupViewModel.IsExpanded)) RebuildChangeRows();
            };
            _groups.Add(item);
        }
        RebuildChangeRows();
        OnPropertyChanged(nameof(ChangeGroups));
        OnPropertyChanged(nameof(HasFilteredOut));
        OnPropertyChanged(nameof(IsChangeListEmpty));
    }

    private void ClearChangeRows()
    {
        _groups.Clear();
        ChangeRows.Clear();
        OnPropertyChanged(nameof(ChangeGroups));
    }

    private void RebuildChangeRows()
    {
        ChangeRows.Clear();
        foreach (var group in _groups)
        {
            ChangeRows.Add(new WorkspaceChangeGroupRowViewModel(group));
            if (!group.IsExpanded) continue;
            foreach (var file in group.Files) ChangeRows.Add(file);
        }
    }

    private void NotifyChangeRows()
    {
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(IsChangesEmpty));
        OnPropertyChanged(nameof(IsChangeListEmpty));
        OnPropertyChanged(nameof(HasFilteredOut));
        OnPropertyChanged(nameof(AddedTotalText));
        OnPropertyChanged(nameof(RemovedTotalText));
        OnPropertyChanged(nameof(HasTotals));
        OnPropertyChanged(nameof(HasSelectedChange));
    }

    private static string ErrorText(string? code) => code switch
    {
        "not-a-git-worktree" => "此目录不是 Git 工作树，无法读取工作区变更。",
        "git-unavailable" => "Git 不可用，无法读取工作区变更。",
        "context-unavailable" => "尚未连接项目与会话。",
        "no-session" => "尚未选择会话，无法读取确认写入路径。",
        _ => $"无法读取变更范围：{code ?? "原因未知"}",
    };

    public static ChangeRangeReport CreateMockReport(string root, WorkspaceChangeScope scope) => new(
        scope == WorkspaceChangeScope.Workspace ? "workspace" : "session-writes", Path.GetFullPath(root), true,
        [new("src/Workbench.cs", null, "modified", " ", "M", true, false, []),
         new("src/PanelLayout.cs", null, "added", "A", " ", true, false, scope == WorkspaceChangeScope.SessionWrites ? ["demo-write"] : []),
         new("assets/obsolete.bin", null, "deleted", "D", " ", false, true, []),
         new("notes/draft.md", null, "written", null, null, true, null, ["demo-edit"])], null);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _changeGeneration++;
        _diffGeneration++;
        _changeCancellation?.Cancel();
        _changeCancellation?.Dispose();
    }
}
