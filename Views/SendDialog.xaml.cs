using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NtfyDesktop.ViewModels;
using Windows.Storage.Pickers;

namespace NtfyDesktop.Views;

/// <summary>"Publish notification" dialog with full ntfy feature coverage.</summary>
public sealed partial class SendDialog : ContentDialog
{
    public SendDialogViewModel ViewModel { get; }

    public SendDialog(string? server, string? topic)
    {
        ViewModel = new SendDialogViewModel(server, topic);
        InitializeComponent();
        PrimaryButtonClick += OnPrimaryButtonClick;
        PreviewKeyDown += OnPreviewKeyDown;
    }

    /// <summary>Ctrl+Enter publishes, also from the multi-line message box.</summary>
    private async void OnPreviewKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (e.Key != Windows.System.VirtualKey.Enter || !ctrl)
        {
            return;
        }
        e.Handled = true;
        try
        {
            if (await ViewModel.PublishAsync())
            {
                Hide();
            }
        }
        catch (System.Exception ex)
        {
            Services.Log.Error("Publishing failed", ex);
        }
    }

    private async void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            args.Cancel = !await ViewModel.PublishAsync();
        }
        catch (System.Exception ex)
        {
            Services.Log.Error("Publishing failed", ex);
            args.Cancel = true;
        }
        finally
        {
            // Without this the dialog would stay open and dead.
            deferral.Complete();
        }
    }

    private async void BrowseFile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add("*");
            // Pickers need the owning window's HWND in WinUI 3.
            WinRT.Interop.InitializeWithWindow.Initialize(picker, App.WindowHandle);

            var file = await picker.PickSingleFileAsync();
            if (file is not null)
            {
                ViewModel.LocalFilePath = file.Path;
            }
        }
        catch (System.Exception ex)
        {
            Services.Log.Error("Choosing a file failed", ex);
        }
    }

    private void ClearFile_Click(object sender, RoutedEventArgs e) => ViewModel.ClearLocalFile();
}
