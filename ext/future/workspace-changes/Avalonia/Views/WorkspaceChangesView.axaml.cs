using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using FuFuCode.App.ViewModels;

namespace FuFuCode.App.Views;

public partial class WorkspaceChangesView : UserControl
{
    public event Action<string>? OpenFileRequested;

    private WorkspaceChangesViewModel? _wordWrapSource;

    public WorkspaceChangesView()
    {
        InitializeComponent();
        ActualThemeVariantChanged += (_, _) => PushTheme();
        DataContextChanged += (_, _) => { PushTheme(); HookWordWrap(); };
        ChangesContent.SizeChanged += (_, _) => ApplyChangeLayout(ChangesContent.Bounds.Width);
        DiffScroll.SizeChanged += (_, _) =>
        {
            var width = DiffScroll.Viewport.Width;
            if (width <= 0) return;
            DiffRowsHost.MinWidth = width;
            if (DataContext is WorkspaceChangesViewModel vm)
                vm.DiffRowWidth = width;
        };
    }

    private void HookWordWrap()
    {
        if (_wordWrapSource is not null) _wordWrapSource.PropertyChanged -= OnWordWrapChanged;
        _wordWrapSource = DataContext as WorkspaceChangesViewModel;
        if (_wordWrapSource is not null)
        {
            _wordWrapSource.PropertyChanged += OnWordWrapChanged;
            ApplyWordWrap(_wordWrapSource.IsWordWrapEnabled);
        }
    }

    private void OnWordWrapChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(WorkspaceChangesViewModel.IsWordWrapEnabled) &&
            sender is WorkspaceChangesViewModel vm)
            ApplyWordWrap(vm.IsWordWrapEnabled);
    }

    private void ApplyWordWrap(bool wrap) =>
        DiffScroll.HorizontalScrollBarVisibility = wrap
            ? Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
            : Avalonia.Controls.Primitives.ScrollBarVisibility.Auto;

    private void PushTheme()
    {
        if (DataContext is WorkspaceChangesViewModel vm)
            vm.SetDarkTheme(ActualThemeVariant != Avalonia.Styling.ThemeVariant.Light);
    }

    private void ApplyChangeLayout(double width)
    {
        const double wideBreakpoint = 620;
        const double listWidth = 224;
        var wide = width >= wideBreakpoint;
        if (DataContext is WorkspaceChangesViewModel model && !model.WordWrapUserOverride)
            model.IsWordWrapEnabled = !wide;
        ChangeBody.ColumnDefinitions[0].Width = wide ? new GridLength(listWidth) : new GridLength(1, GridUnitType.Star);
        ChangeBody.ColumnDefinitions[1].Width = new GridLength(wide ? 1 : 0);
        ChangeBody.ColumnDefinitions[2].Width = wide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(ChangeDiffPane, wide ? 2 : 0);
        Grid.SetColumnSpan(ChangeDiffPane, wide ? 1 : 3);
        if (DataContext is WorkspaceChangesViewModel vm) vm.IsChangePaneWide = wide;
    }

    private void CloseDiff_Click(object? sender, RoutedEventArgs args)
    {
        if (DataContext is WorkspaceChangesViewModel vm) vm.SelectedChange = null;
    }

    private void ToggleGroup_Click(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: WorkspaceChangeGroupRowViewModel row })
            row.Group.IsExpanded = !row.Group.IsExpanded;
    }

    private void ExpandGap_Click(object? sender, RoutedEventArgs args)
    {
        if (DataContext is WorkspaceChangesViewModel { DiffModel: { } model } vm &&
            sender is Button { DataContext: DiffRowViewModel row })
            vm.ExpandGap(model, row);
    }

    private void ChangeDiffMenu_Click(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not WorkspaceChangesViewModel vm) return;
        var menu = new ContextMenu();
        menu.Items.Add(Item(vm.WordWrapText, vm.ToggleWordWrap));
        menu.Items.Add(Item("复制差异文本", () => _ = vm.CopyDiffTextAsync()));
        menu.Items.Add(Item("复制文件路径", () => _ = vm.CopyChangePathCommand.ExecuteAsync(null)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("打开当前文件", () => OpenSelectedChange_Click(sender, args)));
        menu.Open(sender as Control ?? this);

        static MenuItem Item(string header, Action action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action();
            return item;
        }
    }

    private void OpenSelectedChange_Click(object? sender, RoutedEventArgs args)
    {
        if (DataContext is WorkspaceChangesViewModel { SelectedChange: { } file })
            OpenFileRequested?.Invoke(file.FullPath);
    }
}
