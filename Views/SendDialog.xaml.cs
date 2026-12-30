using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NtfyDesktop.ViewModels;

namespace NtfyDesktop.Views;

/// <summary>"Publish notification" dialog with full ntfy feature coverage.</summary>
public sealed partial class SendDialog : ContentDialog
{
    public SendDialogViewModel ViewModel { get; }

    public SendDialog(string? server, string? topic, string? filePath = null)
    {
        ViewModel = new SendDialogViewModel(server, topic) { LocalFilePath = filePath ?? string.Empty };
        InitializeComponent();
        // The form was wider than the smallest window.
        FormPanel.Width = System.Math.Clamp((App.Window.Content?.XamlRoot?.Size.Width ?? 800) - 80, 400, 680);
        // "Cancel" while a file is on its way stops the upload.
        Closed += (_, _) => ViewModel.CancelPublish();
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
        await PublishAndCloseAsync();
    }

    /// <summary>
    /// The dialog stays usable while it sends (no deferral, which would also block "Cancel"
    /// during a long upload) and closes itself once the message is out.
    /// </summary>
    private async void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        await PublishAndCloseAsync();
    }

    private async System.Threading.Tasks.Task PublishAndCloseAsync()
    {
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

    private async void BrowseFile_Click(object sender, RoutedEventArgs e)
    {
        if (await FileDrop.PickAsync() is { } path)
        {
            ViewModel.LocalFilePath = path;
        }
    }

    private void Form_DragOver(object sender, DragEventArgs e) =>
        FileDrop.Accept(e, Services.Loc.S("Drop_Attach"));

    private async void Form_Drop(object sender, DragEventArgs e)
    {
        if (await FileDrop.PathAsync(e) is { } path)
        {
            ViewModel.LocalFilePath = path;
        }
    }

    private void ClearFile_Click(object sender, RoutedEventArgs e) => ViewModel.ClearLocalFile();
}
