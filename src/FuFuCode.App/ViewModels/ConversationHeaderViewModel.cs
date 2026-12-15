using System;
using System.IO;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace FuFuCode.App.ViewModels;

/// <summary>只持有当前对话的页头信息；搜索按需读取宿主索引，不再维护另一棵会话树。</summary>
public sealed partial class ConversationHeaderViewModel : ViewModelBase
{
    private readonly Func<string, Task>? _rename;

    public ConversationHeaderViewModel(string? id = null, string? name = null, string? projectPath = null,
        Func<string, Task>? rename = null)
    {
        Id = id;
        _currentName = name ?? string.Empty;
        ProjectName = string.IsNullOrWhiteSpace(projectPath) ? string.Empty : Path.GetFileName(Path.TrimEndingDirectorySeparator(projectPath));
        _rename = rename;
    }

    public string? Id { get; }
    public string ProjectName { get; }
    public bool HasProject => ProjectName.Length != 0;
    public bool CanRename => _rename is not null;
    public string Title => string.IsNullOrWhiteSpace(CurrentName) ? FuFuCode.Core.SessionTitles.NewSession : CurrentName;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Title))]
    private string _currentName;
    [ObservableProperty] private string _renameDraft = string.Empty;
    [ObservableProperty] private bool _isRenaming;

    [RelayCommand]
    private void BeginRename()
    {
        if (!CanRename) return;
        RenameDraft = CurrentName;
        IsRenaming = true;
    }

    [RelayCommand] private void CancelRename() => IsRenaming = false;

    [RelayCommand]
    private async Task SaveNameAsync()
    {
        if (_rename is null || string.IsNullOrWhiteSpace(RenameDraft)) return;
        IsRenaming = false;
        await _rename(RenameDraft.Trim());
    }
}
