using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;

namespace FuFuCode.App.Views;

/// <summary>Owned windows are separate resource scopes: inherit the owner's resources, font and theme variant.</summary>
internal static class SkinDialog
{
    /// <summary>将主窗口的资源、字体与主题同步给所属弹窗（含非模态 <c>Show(owner)</c>）。</summary>
    internal static void ApplyOwnerTheme(Window dialog, Window owner)
    {
        foreach (var resource in owner.Resources) dialog.Resources[resource.Key] = resource.Value;
        dialog.FontFamily = owner.FontFamily;
        dialog.RequestedThemeVariant = owner.RequestedThemeVariant;
        if (!dialog.IsSet(Window.BackgroundProperty))
            dialog.Bind(Window.BackgroundProperty, new DynamicResourceExtension("AppDialogBackground"));
    }

    internal static async Task<T> ShowAsync<T>(Window dialog, Window owner)
    {
        ApplyOwnerTheme(dialog, owner);
        return await dialog.ShowDialog<T>(owner);
    }

    internal static async Task ShowAsync(Window dialog, Window owner) => await ShowAsync<object?>(dialog, owner);
}
