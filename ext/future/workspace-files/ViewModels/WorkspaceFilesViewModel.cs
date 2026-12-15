using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuFuCode.App.Features.Extensions;
using FuFuCode.App.Features.FilePreview;
using FuFuCode.App.Infrastructure;

namespace FuFuCode.App.ViewModels;

public sealed class WorkspacePanelFileItemViewModel : ViewModelBase
{
    public WorkspacePanelFileItemViewModel(string name, string relativePath, string fullPath,
        bool isDirectory, bool isLink, int depth = 0)
    {
        Name = name;
        RelativePath = relativePath;
        FullPath = fullPath;
        IsDirectory = isDirectory;
        IsLink = isLink;
        Depth = depth;
    }

    public string Name { get; }
    public string RelativePath { get; }
    public string FullPath { get; }
    public bool IsDirectory { get; }
    public bool IsLink { get; }
    public int Depth { get; }
    public ObservableCollection<WorkspacePanelFileItemViewModel> Children { get; } = new();
    public bool HasChildren => IsDirectory && !IsLink && (Children.Count > 0 || !ChildrenLoaded);
    public bool ChildrenLoaded { get; private set; }
    public bool IsLoadingChildren { get; private set; }
    public bool IsExpanded { get; private set; }
    public bool IsCollapsedDirectory => IsDirectory && !IsExpanded;
    public string Glyph => IsDirectory ? (IsExpanded ? "▾" : "▸") : "";
    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            OnPropertyChanged();
        }
    }
    public Avalonia.Thickness Indent => new(Depth * 16, 0, 0, 0);
    public string? LoadError { get; private set; }
    public bool IsTruncated { get; private set; }
    public string Detail => LoadError ?? (IsLoadingChildren ? "正在读取…" : IsLink ? "链接 · 不展开" : IsTruncated ? "仅显示前 300 项" : "");
    public bool HasDetail => Detail.Length > 0;

    public void BeginChildrenLoad()
    {
        IsLoadingChildren = true;
        LoadError = null;
        NotifyLoadState();
    }

    public void EndChildrenLoad(string? error = null, bool truncated = false)
    {
        IsLoadingChildren = false;
        LoadError = error;
        IsTruncated = truncated;
        NotifyLoadState();
    }

    public void SetChildren(IEnumerable<WorkspacePanelFileItemViewModel> children)
    {
        Children.Clear();
        foreach (var child in children) Children.Add(child);
        ChildrenLoaded = true;
        NotifyLoadState();
    }

    public void SetExpanded(bool expanded)
    {
        if (IsExpanded == expanded) return;
        IsExpanded = expanded;
        OnPropertyChanged(nameof(IsExpanded));
        OnPropertyChanged(nameof(IsCollapsedDirectory));
        OnPropertyChanged(nameof(Glyph));
    }

    private void NotifyLoadState()
    {
        OnPropertyChanged(nameof(HasChildren));
        OnPropertyChanged(nameof(ChildrenLoaded));
        OnPropertyChanged(nameof(IsLoadingChildren));
        OnPropertyChanged(nameof(LoadError));
        OnPropertyChanged(nameof(IsTruncated));
        OnPropertyChanged(nameof(Detail));
        OnPropertyChanged(nameof(HasDetail));
    }
}

public sealed class FileTreeSectionViewModel
{
    public FileTreeSectionViewModel(WorkspacePanelFileItemViewModel? root,
        IEnumerable<WorkspacePanelFileItemViewModel> rows)
    {
        Root = root;
        Rows = new ObservableCollection<WorkspacePanelFileItemViewModel>(rows);
    }

    public WorkspacePanelFileItemViewModel? Root { get; }
    public ObservableCollection<WorkspacePanelFileItemViewModel> Rows { get; }
}

/// <summary>工作区文件树与内置多格式只读文件预览视图模型。</summary>
public sealed partial class WorkspaceFilesViewModel : ViewModelBase, IDisposable
{
    private const int DirectoryLimit = 300;
    private readonly Func<string, Task> _copyText;
    private CancellationTokenSource? _fileCancellation;
    private CancellationTokenSource? _searchCancellation;
    private string _contextIdentity = string.Empty;
    private int _fileGeneration;
    private IReadOnlyList<WorkspacePanelFileItemViewModel> _searchResults = [];
    private bool _disposed;

    public WorkspaceFilesViewModel(Func<string, Task> copyText, UiExtensionRegistry? uiRegistry = null)
    {
        _copyText = copyText ?? throw new ArgumentNullException(nameof(copyText));
        _previewHost = new FilePreviewHost(FilePreviewRegistry.CreateDefault(uiRegistry));
        _previewHost.PreviewChanged += (_, _) =>
        {
            if (_previewHost.Result is { } result)
            {
                PreviewFilePath = result.Path;
                PreviewFileName = Path.GetFileName(result.Path);
                PreviewFileSize = SafeFileReader.FormatSize(result.Size);
                PreviewFileDetail = result.IsError
                    ? "无法预览"
                    : string.Join("  ", new[] { result.DisplayType, result.Encoding, result.IsTruncated ? "已截断" : null }.Where(x => !string.IsNullOrWhiteSpace(x)));
            }
            else if (_previewHost.CurrentRequest is { } request)
            {
                PreviewFilePath = request.Path;
                PreviewFileName = Path.GetFileName(request.Path);
                PreviewFileSize = "正在读取…";
                PreviewFileDetail = "加载中";
            }
            OnPropertyChanged(nameof(CanShowPreviewSource));
            OnPropertyChanged(nameof(PreviewSourceToggleText));
            OnPropertyChanged(nameof(IsDiagramPreview));
            OnPropertyChanged(nameof(PreviewResult));
            OnPropertyChanged(nameof(PreviewSource));
            OnPropertyChanged(nameof(CanCopyPreviewSource));
            OnPropertyChanged(nameof(HasPreviewError));
            OnPropertyChanged(nameof(PreviewError));
            OnPropertyChanged(nameof(PreviewFileSize));
            OnPropertyChanged(nameof(PreviewFileDetail));
            OnPropertyChanged(nameof(CanPreviewBack));
            OnPropertyChanged(nameof(CanPreviewForward));
            OnPropertyChanged(nameof(IsPreviewLoading));
            OnPropertyChanged(nameof(FindStatus));
            OnPropertyChanged(nameof(IsPreviewWordWrapEnabled));
            OnPropertyChanged(nameof(IsImagePreview));
            OnPropertyChanged(nameof(IsTextPreviewToolbar));
        };
    }

    public event EventHandler? DiagramDownloadRequested;

    private readonly FilePreviewHost _previewHost;
    public FilePreviewHost PreviewHost => _previewHost;
    public FilePreviewResult? PreviewResult => _previewHost.Result;
    public string PreviewSource => PreviewResult?.Text ?? string.Empty;
    public bool CanCopyPreviewSource => PreviewResult?.Text is not null;
    public bool CanShowPreviewSource => _previewHost.CanShowSource && PreviewResult?.Kind != FilePreviewKind.Text;
    public string PreviewSourceToggleText => _previewHost.IsSourceMode ? "渲染视图" : "查看源码";
    public bool IsDiagramPreview => PreviewResult?.Kind == FilePreviewKind.Mermaid;
    public bool HasPreviewError => PreviewResult?.IsError == true;
    public string PreviewError => PreviewResult?.Error ?? string.Empty;

    public ObservableCollection<WorkspacePanelFileItemViewModel> Files { get; } = new();
    public ObservableCollection<FileTreeSectionViewModel> FileTreeSections { get; } = new();
    public IEnumerable<WorkspacePanelFileItemViewModel> VisibleFiles =>
        FileTreeSections.SelectMany(section => section.Rows);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleFiles))]
    [NotifyPropertyChangedFor(nameof(IsFilesEmpty))]
    private string _fileFilter = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFileOperationLoading))]
    [NotifyPropertyChangedFor(nameof(IsFilesEmpty))]
    private bool _isFileSearchLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FileLimitText))]
    [NotifyPropertyChangedFor(nameof(HasFileLimit))]
    private bool _isFileSearchTruncated;

    public bool IsFileOperationLoading => IsFilesLoading || IsFileSearchLoading;
    public bool HasFileLimit => IsDirectoryTruncated || IsFileSearchTruncated;
    public string FileLimitText => IsFileSearchTruncated
        ? "搜索达到上限（20,000 个路径 / 500 个结果），请缩小关键词。"
        : "部分目录仅显示前 300 项；搜索可继续查找项目内文件。";
    public string FileStatusText => CopyFeedback.Length > 0 ? CopyFeedback : SelectedFile?.RelativePath ?? FileCountText;

    public string ProjectPath { get; private set; } = string.Empty;

    public bool CanPreviewBack => _previewHost.CanGoBack;
    public bool CanPreviewForward => _previewHost.CanGoForward;
    public bool IsPreviewLoading => _previewHost.IsLoading;
    public string FindQuery { get; private set; } = string.Empty;
    public string FindStatus => _previewHost.FindStatus;
    public bool IsPreviewWordWrapEnabled => _previewHost.IsWordWrapEnabled;
    public bool IsImagePreview => _previewHost.ImageContent is not null;
    public bool IsTextPreviewToolbar => _previewHost.Content is TextPreviewControl;

    [ObservableProperty] private bool _isFilePreviewOpen;
    [ObservableProperty] private string _previewFileName = string.Empty;
    [ObservableProperty] private string _previewFilePath = string.Empty;
    [ObservableProperty] private string _previewFileSize = string.Empty;
    [ObservableProperty] private string _previewFileDetail = string.Empty;

    [ObservableProperty] private string _currentDirectory = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFilesEmpty))]
    [NotifyPropertyChangedFor(nameof(IsFileOperationLoading))]
    private bool _isFilesLoading;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFilesError))]
    [NotifyPropertyChangedFor(nameof(IsFilesEmpty))]
    private string? _filesError;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFileLimit))]
    [NotifyPropertyChangedFor(nameof(FileLimitText))]
    private bool _isDirectoryTruncated;
    [ObservableProperty] private WorkspacePanelFileItemViewModel? _selectedFile;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FileStatusText))]
    private string _copyFeedback = string.Empty;

    public bool HasFilesError => FilesError is not null;
    public bool IsFilesEmpty => !IsFileOperationLoading && !HasFilesError && !VisibleFiles.Any();
    public bool CanGoUp => ProjectPath.Length > 0 && !PathEquals(CurrentDirectory, ProjectPath);
    public string CurrentDirectoryText => CurrentDirectory.Length == 0 ? "尚未选择项目" : CurrentDirectory;
    public string FileSelectionText => SelectedFile?.FullPath ?? "选择文件查看完整路径";
    public bool HasSelectedFile => SelectedFile is not null;
    public bool CanPreviewSelectedFile => SelectedFile is { IsDirectory: false };
    public string FileCountText => $"{VisibleFiles.Count()} 项";

    public void AttachProject(string? projectPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(projectPath)) return;
        var full = Path.GetFullPath(projectPath);
        if (_contextIdentity == full) return;
        _contextIdentity = full;
        ProjectPath = full;
        OnPropertyChanged(nameof(ProjectPath));

        _fileCancellation?.Cancel();
        _searchCancellation?.Cancel();
        _searchResults = [];
        FileFilter = "";
        CloseFilePreview();
        _previewHost.ClearHistory();
        _fileGeneration++;
        Files.Clear();
        SelectedFile = null;
        FilesError = null;
        IsFilesLoading = false;
        IsDirectoryTruncated = false;
        CopyFeedback = string.Empty;
        CurrentDirectory = full;
        NotifyFileRows();
        _ = RefreshFilesAsync();
    }

    partial void OnFileFilterChanged(string value) => _ = SearchFilesAsync(value);

    partial void OnSelectedFileChanged(WorkspacePanelFileItemViewModel? value)
    {
        CopyFeedback = string.Empty;
        foreach (var row in FileTreeSections.SelectMany(section => section.Rows))
            row.IsSelected = ReferenceEquals(row, value);
        OnPropertyChanged(nameof(HasSelectedFile));
        OnPropertyChanged(nameof(CanPreviewSelectedFile));
        OnPropertyChanged(nameof(FileSelectionText));
        OnPropertyChanged(nameof(FileStatusText));
    }

    partial void OnCurrentDirectoryChanged(string value)
    {
        FileFilter = "";
        OnPropertyChanged(nameof(CanGoUp));
        OnPropertyChanged(nameof(CurrentDirectoryText));
    }

    [RelayCommand] private void TogglePreviewSource() => _previewHost.ToggleSource();

    [RelayCommand]
    public void CloseFilePreview()
    {
        IsFilePreviewOpen = false;
        _previewHost.Close();
        PreviewFileName = string.Empty;
        PreviewFilePath = string.Empty;
        PreviewFileSize = string.Empty;
        PreviewFileDetail = string.Empty;
    }

    [RelayCommand]
    private async Task CopyPreviewSourceAsync()
    {
        if (PreviewResult?.Text is { } source && CanCopyPreviewSource)
            await CopyPathTextAsync(source, "已复制源码");
    }

    public void SetFindQuery(string? query)
    {
        FindQuery = query ?? string.Empty;
        _previewHost.Find(FindQuery);
    }

    [RelayCommand] private void FindNext() => _previewHost.Find(FindQuery, forward: true);
    [RelayCommand] private void FindPrevious() => _previewHost.Find(FindQuery, forward: false);
    [RelayCommand] private void TogglePreviewWordWrap() => _previewHost.ToggleWordWrap();
    [RelayCommand] private void ZoomImageIn() => _previewHost.ImageZoomIn();
    [RelayCommand] private void ZoomImageOut() => _previewHost.ImageZoomOut();
    [RelayCommand] private void FitImage() => _previewHost.ImageFit();
    [RelayCommand] private void OriginalImage() => _previewHost.ImageOriginal();
    [RelayCommand] private void RotateImageLeft() => _previewHost.ImageRotateLeft();
    [RelayCommand] private void RotateImageRight() => _previewHost.ImageRotateRight();
    [RelayCommand] private void ToggleImageCheckerboard() => _previewHost.ImageToggleCheckerboard();
    [RelayCommand] private Task PreviewBackAsync() => _previewHost.GoBackAsync();
    [RelayCommand] private Task PreviewForwardAsync() => _previewHost.GoForwardAsync();
    [RelayCommand] private async Task CopyPreviewPathAsync() => await CopyPathTextAsync(PreviewFilePath, "已复制完整路径");
    [RelayCommand] private void DownloadDiagram() => DiagramDownloadRequested?.Invoke(this, EventArgs.Empty);

    public void OpenFilePreview(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        PreviewFileName = Path.GetFileName(path);
        PreviewFilePath = path;
        PreviewFileSize = "正在读取…";
        PreviewFileDetail = "加载中";
        IsFilePreviewOpen = true;
        _ = LoadPreviewAsync(path);
    }

    private async Task LoadPreviewAsync(string path)
    {
        try { await _previewHost.OpenAsync(ProjectPath, path); }
        catch (ObjectDisposedException) { }
    }

    [RelayCommand]
    public async Task RefreshFilesAsync()
    {
        if (_disposed) return;
        _fileCancellation?.Cancel();
        _fileCancellation?.Dispose();
        _fileCancellation = new();
        var cancellation = _fileCancellation.Token;
        var generation = ++_fileGeneration;
        var directory = CurrentDirectory;
        var root = ProjectPath;
        IsFilesLoading = true;
        FilesError = null;
        try
        {
            var result = await Task.Run(() => ReadDirectory(directory, root, cancellation), cancellation);
            if (generation != _fileGeneration || _disposed) return;
            var selection = SelectedFile?.FullPath;
            Files.Clear();
            foreach (var item in result.Items) Files.Add(item);
            IsDirectoryTruncated = result.Truncated;
            SelectedFile = Files.FirstOrDefault(x => PathEquals(x.FullPath, selection));
            NotifyFileRows();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (generation == _fileGeneration && !_disposed)
            {
                Files.Clear();
                SelectedFile = null;
                FilesError = $"目录不可读取：{error.Message}";
                NotifyFileRows();
            }
        }
        finally { if (generation == _fileGeneration && !_disposed) IsFilesLoading = false; }
    }

    public async Task ToggleDirectoryAsync(WorkspacePanelFileItemViewModel? item)
    {
        if (item is not { IsDirectory: true, IsLink: false } || _disposed || item.IsLoadingChildren) return;
        if (!Flatten(Files).Contains(item) && !_searchResults.Contains(item)) return;
        if (item.IsExpanded)
        {
            item.SetExpanded(false);
            if (SelectedFile is { } selected && selected.FullPath.StartsWith(item.FullPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                SelectedFile = item;
            NotifyFileRows();
            return;
        }
        var generation = _fileGeneration;
        var root = ProjectPath;
        var token = _fileCancellation?.Token ?? CancellationToken.None;
        if (!item.ChildrenLoaded)
        {
            item.BeginChildrenLoad();
            try
            {
                var resolved = new SafeFileReader().ResolvePathWithinRoot(root, item.FullPath, out var error);
                if (resolved is null) throw new IOException(error);
                var result = await Task.Run(() => ReadDirectoryItems(resolved, root, token, item.Depth + 1), token);
                if (generation != _fileGeneration || _disposed || token.IsCancellationRequested) return;
                item.SetChildren(result.Items);
                item.EndChildrenLoad(truncated: result.Truncated);
                if (result.Truncated) IsDirectoryTruncated = true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (generation != _fileGeneration || _disposed) return;
                item.EndChildrenLoad("无法读取：" + error.Message);
                return;
            }
        }
        item.SetExpanded(true);
        NotifyFileRows();
    }

    private async Task SearchFilesAsync(string query)
    {
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        _searchCancellation = new();
        var token = _searchCancellation.Token;
        var root = ProjectPath;
        _searchResults = [];
        IsFileSearchTruncated = false;
        IsFileSearchLoading = !string.IsNullOrWhiteSpace(query);
        NotifyFileRows();
        if (!IsFileSearchLoading) return;
        try
        {
            await Task.Delay(180, token);
            var result = await Task.Run(() => SearchProject(root, query.Trim(), token), token);
            if (token.IsCancellationRequested || _disposed) return;
            _searchResults = result.Items;
            IsFileSearchTruncated = result.Truncated;
            NotifyFileRows();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (!token.IsCancellationRequested && !_disposed) IsFileSearchLoading = false;
        }
    }

    private static (IReadOnlyList<WorkspacePanelFileItemViewModel> Items, bool Truncated) SearchProject(
        string root, string query, CancellationToken token)
    {
        var matches = new List<WorkspacePanelFileItemViewModel>();
        var pending = new Stack<string>();
        pending.Push(root);
        var scanned = 0;
        while (pending.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if (++scanned > 20000) return (matches, true);
                    var link = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
                    var folder = (entry.Attributes & FileAttributes.Directory) != 0;
                    var relative = Path.GetRelativePath(root, entry.FullName).Replace('\\', '/');
                    if (relative.Contains(query, StringComparison.OrdinalIgnoreCase))
                    {
                        matches.Add(new(relative, relative, entry.FullName, folder, link));
                        if (matches.Count >= 500) return (matches, true);
                    }
                    if (folder && !link && entry.Name is not ".git" and not "node_modules" and not "bin" and not "obj")
                        pending.Push(entry.FullName);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return (matches.OrderByDescending(x => x.IsDirectory).ThenBy(x => x.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray(), false);
    }

    private static (IReadOnlyList<WorkspacePanelFileItemViewModel> Items, bool Truncated) ReadDirectory(
        string directory, string root, CancellationToken cancellation)
    {
        if (directory.Length == 0 || root.Length == 0) throw new IOException("尚未选择项目。");
        if (!IsUnderRoot(directory, root)) throw new IOException("目录超出项目范围。");
        return ReadDirectoryItems(directory, root, cancellation, 0);
    }

    private static (IReadOnlyList<WorkspacePanelFileItemViewModel> Items, bool Truncated) ReadDirectoryItems(
        string directory, string root, CancellationToken cancellation, int depth)
    {
        var rows = new List<WorkspacePanelFileItemViewModel>();
        var truncated = false;
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            cancellation.ThrowIfCancellationRequested();
            var isDirectory = (entry.Attributes & FileAttributes.Directory) != 0;
            var isLink = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
            if (rows.Count == DirectoryLimit)
            {
                truncated = true;
                break;
            }
            rows.Add(new(entry.Name, Path.GetRelativePath(root, entry.FullName).Replace('\\', '/'), entry.FullName, isDirectory, isLink, depth));
        }
        return (rows.OrderByDescending(x => x.IsDirectory).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray(), truncated);
    }

    private static IEnumerable<WorkspacePanelFileItemViewModel> Flatten(IEnumerable<WorkspacePanelFileItemViewModel> items)
    {
        foreach (var item in items)
        {
            yield return item;
            if (!item.IsExpanded) continue;
            foreach (var child in Flatten(item.Children)) yield return child;
        }
    }

    private async Task CopyPathTextAsync(string text, string successMessage)
    {
        if (string.IsNullOrEmpty(text)) return;
        try { await _copyText(text); CopyFeedback = successMessage; }
        catch (Exception error) { CopyFeedback = $"复制失败：{error.Message}"; }
    }

    private void NotifyFileRows()
    {
        RebuildFileTreeSections();
        OnPropertyChanged(nameof(VisibleFiles));
        OnPropertyChanged(nameof(IsFilesEmpty));
        OnPropertyChanged(nameof(FileCountText));
        OnPropertyChanged(nameof(FileStatusText));
    }

    private void RebuildFileTreeSections()
    {
        var targets = new List<(WorkspacePanelFileItemViewModel? Root, WorkspacePanelFileItemViewModel[] Rows)>();
        if (!string.IsNullOrWhiteSpace(FileFilter))
        {
            if (_searchResults.Count > 0) targets.Add((null, _searchResults.ToArray()));
        }
        else
        {
            foreach (var folder in Files.Where(item => item.IsDirectory))
                targets.Add((folder, SectionRows(folder).ToArray()));
            var rootFiles = Files.Where(item => !item.IsDirectory).ToArray();
            if (rootFiles.Length > 0) targets.Add((null, rootFiles));
        }
        for (var index = 0; index < targets.Count; index++)
        {
            var target = targets[index];
            var section = FileTreeSections.FirstOrDefault(item => ReferenceEquals(item.Root, target.Root));
            if (section is null)
            {
                section = new FileTreeSectionViewModel(target.Root, target.Rows);
                FileTreeSections.Insert(index, section);
            }
            else
            {
                var previous = FileTreeSections.IndexOf(section);
                if (previous != index) FileTreeSections.Move(previous, index);
                for (var row = 0; row < target.Rows.Length; row++)
                {
                    if (row < section.Rows.Count && ReferenceEquals(section.Rows[row], target.Rows[row])) continue;
                    var existing = section.Rows.IndexOf(target.Rows[row]);
                    if (existing >= 0) section.Rows.Move(existing, row);
                    else section.Rows.Insert(row, target.Rows[row]);
                }
                while (section.Rows.Count > target.Rows.Length) section.Rows.RemoveAt(section.Rows.Count - 1);
            }
        }
        while (FileTreeSections.Count > targets.Count) FileTreeSections.RemoveAt(FileTreeSections.Count - 1);
        foreach (var row in FileTreeSections.SelectMany(section => section.Rows))
            row.IsSelected = ReferenceEquals(row, SelectedFile);
    }

    private static IEnumerable<WorkspacePanelFileItemViewModel> SectionRows(WorkspacePanelFileItemViewModel folder)
    {
        yield return folder;
        if (!folder.IsExpanded) yield break;
        foreach (var child in Flatten(folder.Children)) yield return child;
    }

    private static bool PathEquals(string? a, string? b) => string.Equals(a, b,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool IsUnderRoot(string path, string root) => PathEquals(path, root) || path.StartsWith(
        Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _fileGeneration++;
        _fileCancellation?.Cancel();
        _fileCancellation?.Dispose();
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        _previewHost.Dispose();
    }
}
