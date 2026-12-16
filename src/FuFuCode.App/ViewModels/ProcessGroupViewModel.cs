using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;

namespace FuFuCode.App.ViewModels;

/// <summary>
/// 回合结束后把一段连续的过程块（思考块与工具组）收拢成单行可展开摘要。
/// 折叠时 <see cref="VisibleItems"/> 为空，不常驻内部思考/工具卡片的视觉树；
/// 点击展开后按原始顺序还原每个思考块与工具组（各自仍保持折叠，按需查看）。
/// </summary>
public sealed class ProcessGroupViewModel : ObservableObject
{
    private readonly List<object> _items = new();
    private bool _isExpanded;
    private int _thinkingCount;
    private int _toolCount;
    private int _failureCount;
    private string _summaryText = string.Empty;

    public ProcessGroupViewModel(string groupId)
    {
        GroupId = groupId;
    }

    public string GroupId { get; }

    public IReadOnlyList<object> Items => _items;

    /// <summary>折叠时为空；展开时按原序投影内部思考块与工具组。</summary>
    public ObservableCollection<object> VisibleItems { get; } = new();

    public int ThinkingCount
    {
        get => _thinkingCount;
        private set => SetProperty(ref _thinkingCount, value);
    }

    public int ToolCount
    {
        get => _toolCount;
        private set => SetProperty(ref _toolCount, value);
    }

    public int FailureCount
    {
        get => _failureCount;
        private set
        {
            if (SetProperty(ref _failureCount, value))
                OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => _failureCount > 0;

    public string SummaryText
    {
        get => _summaryText;
        private set => SetProperty(ref _summaryText, value);
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (!SetProperty(ref _isExpanded, value)) return;
            SyncVisibleItems();
        }
    }

    public void ToggleExpanded() => IsExpanded = !IsExpanded;

    public void Collapse() => IsExpanded = false;

    internal void UpdateItems(IReadOnlyList<object> items)
    {
        var changed = _items.Count != items.Count || !_items.SequenceEqual(items);
        if (changed)
        {
            _items.Clear();
            _items.AddRange(items);
            if (_isExpanded) SyncVisibleItems();
            OnPropertyChanged(nameof(Items));
        }

        var thinking = 0;
        var tools = 0;
        var failures = 0;
        foreach (var item in _items)
        {
            switch (item)
            {
                case ThinkingBlockViewModel:
                    thinking++;
                    break;
                case ToolGroupViewModel group:
                    tools += group.Count;
                    failures += group.FailureCount;
                    break;
            }
        }

        ThinkingCount = thinking;
        ToolCount = tools;
        FailureCount = failures;
        SummaryText = BuildSummary(thinking, tools, failures);
    }

    private void SyncVisibleItems()
    {
        VisibleItems.Clear();
        if (!_isExpanded) return;
        foreach (var item in _items) VisibleItems.Add(item);
    }

    private static string BuildSummary(int thinking, int tools, int failures)
    {
        var parts = new List<string>(3);
        if (thinking > 0 && tools > 0)
        {
            parts.Add($"{thinking} 次思考");
            parts.Add($"{tools} 个工具");
        }
        else if (thinking > 0)
        {
            parts.Add(thinking == 1 ? "思考过程" : $"思考过程 · {thinking} 段");
        }
        else if (tools > 0)
        {
            parts.Add($"{tools} 个工具");
        }
        else
        {
            parts.Add("思考与工具过程");
        }

        if (failures > 0) parts.Add($"{failures} 个失败");
        return string.Join(" · ", parts);
    }
}
