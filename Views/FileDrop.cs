using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NtfyDesktop.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace NtfyDesktop.Views;

/// <summary>Getting one file to publish: dropped on the window, or chosen in a dialog.</summary>
public static class FileDrop
{
    /// <summary>Shows that files can be dropped here; anything else keeps its normal behaviour.</summary>
    public static void Accept(DragEventArgs e, string caption)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = caption;
        e.Handled = true;
    }

    /// <summary>
    /// The path of the dropped file, or null after telling the user why it can't be sent.
    /// ntfy takes one attachment per message, and no folders.
    /// </summary>
    public static async Task<string?> PathAsync(DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return null;
        }
        e.Handled = true;
        var deferral = e.GetDeferral();
        string? problem = null;
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            if (items.Count == 1 && items[0] is StorageFile { Path.Length: > 0 } file)
            {
                return file.Path;
            }
            problem = Loc.S(items.Count > 1 ? "Drop_OnlyOne" : "Drop_NotAFile");
        }
        catch (Exception ex)
        {
            Log.Error("Reading the dropped file failed", ex);
            problem = Loc.S("Drop_NotAFile");
        }
        finally
        {
            // Explorer (or whatever the file came from) waits for this.
            deferral.Complete();
        }

        _ = Dialogs.ShowAsync(new ContentDialog
        {
            Title = Loc.S("SendDlg_PublishNotification/Title"),
            Content = problem,
            CloseButtonText = Loc.S("Common_Close"),
        });
        return null;
    }

    /// <summary>Lets the user choose a file; null if they cancelled.</summary>
    public static async Task<string?> PickAsync()
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add("*");
            // Pickers need the owning window's HWND in WinUI 3.
            WinRT.Interop.InitializeWithWindow.Initialize(picker, App.WindowHandle);
            return (await picker.PickSingleFileAsync())?.Path;
        }
        catch (Exception ex)
        {
            Log.Error("Choosing a file failed", ex);
            return null;
        }
    }
}
