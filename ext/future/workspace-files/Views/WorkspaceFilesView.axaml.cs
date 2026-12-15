using System;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using FuFuCode.App.ViewModels;

namespace FuFuCode.App.Views;

public partial class WorkspaceFilesView : UserControl
{
    public WorkspaceFilesView() => InitializeComponent();

    private async void OnDownloadDiagram(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not WorkspaceFilesViewModel model) return;
        if (TopLevel.GetTopLevel(FilesContent)?.StorageProvider is not { } storage) return;

        try
        {
            var suggested = Path.GetFileNameWithoutExtension(model.PreviewFileName) + ".png";
            var target = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存图表",
                SuggestedFileName = suggested,
                DefaultExtension = "png",
                FileTypeChoices = [new FilePickerFileType("PNG 图片") { Patterns = ["*.png"] }],
            });
            if (target is null) return;

            var diagram = model.PreviewHost.Content as Control;
            var size = diagram?.Bounds.Size ?? default;
            if (diagram is null || size.Width < 1 || size.Height < 1) return;

            const double scale = 2;
            var pixelSize = new PixelSize(
                Math.Max(1, (int)Math.Ceiling(size.Width * scale)),
                Math.Max(1, (int)Math.Ceiling(size.Height * scale)));
            using var bitmap = new RenderTargetBitmap(pixelSize, new Vector(96 * scale, 96 * scale));
            bitmap.Render(diagram);
            await using var stream = await target.OpenWriteAsync();
            bitmap.Save(stream, PngBitmapEncoderOptions.Default);
        }
        catch (Exception error)
        {
            model.PreviewFileDetail = "导出失败：" + error.Message;
        }
    }

    private async void FileRow_Click(object? sender, RoutedEventArgs args)
    {
        if (sender is not Control { DataContext: WorkspacePanelFileItemViewModel file } ||
            DataContext is not WorkspaceFilesViewModel vm) return;
        vm.SelectedFile = file;
        if (file.IsDirectory) await vm.ToggleDirectoryAsync(file);
        else vm.OpenFilePreview(file.FullPath);
    }

    private async void FilesList_KeyDown(object? sender, KeyEventArgs args)
    {
        if (DataContext is not WorkspaceFilesViewModel { SelectedFile: { } file } vm) return;
        if (args.Key is Key.Enter || (args.Key == Key.Right && file.IsDirectory && !file.IsExpanded) ||
            (args.Key == Key.Left && file.IsDirectory && file.IsExpanded))
        {
            args.Handled = true;
            if (file.IsDirectory) await vm.ToggleDirectoryAsync(file);
            else vm.OpenFilePreview(file.FullPath);
        }
    }

    private void PreviewFindBox_TextChanged(object? sender, TextChangedEventArgs args)
    {
        if (DataContext is WorkspaceFilesViewModel vm && sender is TextBox box)
            vm.SetFindQuery(box.Text);
    }

    private async void OpenPreviewInSystem_Click(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not WorkspaceFilesViewModel vm || string.IsNullOrWhiteSpace(vm.PreviewFilePath)) return;
        try
        {
            var top = TopLevel.GetTopLevel(FilesContent);
            if (top?.Launcher is { } launcher &&
                await top.StorageProvider.TryGetFileFromPathAsync(vm.PreviewFilePath) is { } item)
            {
                if (!await launcher.LaunchFileAsync(item)) vm.PreviewFileDetail = "系统未能打开此文件。";
            }
            else vm.PreviewFileDetail = "无法定位文件或外部应用。";
        }
        catch (Exception error) { vm.PreviewFileDetail = "系统打开失败：" + error.Message; }
    }
}
