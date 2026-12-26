using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Controls;
using NtfyDesktop.Services;

namespace NtfyDesktop.Views;

/// <summary>
/// Shows dialogs one at a time. XAML throws when a second <see cref="ContentDialog"/>
/// opens while one is up, which a keyboard shortcut or a double click could cause.
/// </summary>
public static class Dialogs
{
    private static bool _open;

    public static async Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
    {
        dialog.XamlRoot ??= App.Window.Content?.XamlRoot;
        if (_open || dialog.XamlRoot is null)
        {
            return ContentDialogResult.None;
        }
        _open = true;
        try
        {
            return await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            Log.Error($"Showing {dialog.GetType().Name} failed", ex);
            return ContentDialogResult.None;
        }
        finally
        {
            _open = false;
        }
    }
}
