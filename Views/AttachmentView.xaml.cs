using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using NtfyDesktop.Models;
using NtfyDesktop.Services;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;

namespace NtfyDesktop.Views;

/// <summary>
/// A message's attachment: a preview for images, else (or when the preview fails or the
/// file has expired) a card with its name, size, expiry and Open / Save buttons.
/// Follows the DataContext, so a recycled list container shows its new message.
/// </summary>
public sealed partial class AttachmentView : UserControl
{
    private const long MaxPreviewBytes = 15 * 1024 * 1024;
    private const double MaxPreviewWidth = 420;
    private const double MaxPreviewHeight = 320;

    /// <summary>Messages whose attachment is being saved (UI thread only).</summary>
    private static readonly HashSet<NtfyMessage> Saving = new();

    private NtfyMessage? _message;
    private CancellationTokenSource? _previewCancel;

    public AttachmentView()
    {
        InitializeComponent();
        DataContextChanged += (_, args) => Show(args.NewValue);
        Loaded += (_, _) => Show(DataContext);
    }

    private void Show(object? context)
    {
        // Null while the container is being recycled: wait for the next message.
        if (context is NtfyMessage message && !ReferenceEquals(message, _message))
        {
            _message = message;
            Update();
        }
    }

    private void Update()
    {
        try
        {
            _previewCancel?.Cancel();
            _previewCancel = null;
            PreviewImage.Source = null;
            PreviewRing.IsActive = false;
            PreviewButton.Visibility = Visibility.Collapsed;
            FileCard.Visibility = Visibility.Collapsed;
            ShowError(null);

            if (_message is not { HasAttachment: true } message)
            {
                return;
            }
            if (message is { HasImageAttachment: true, AttachmentExpired: false, AttachmentUri: { } uri })
            {
                ShowPreview(message, uri);
            }
            else
            {
                ShowCard(message);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Showing an attachment failed", ex);
        }
    }

    // --- Image preview ---

    private async void ShowPreview(NtfyMessage message, Uri uri)
    {
        var cancel = new CancellationTokenSource();
        _previewCancel = cancel;
        try
        {
            PreviewArea.MinWidth = 120;
            PreviewArea.MinHeight = 80;
            PreviewImage.MaxWidth = MaxPreviewWidth;
            PreviewImage.MaxHeight = MaxPreviewHeight;
            PreviewRing.IsActive = true;
            PreviewButton.Visibility = Visibility.Visible;

            var bitmap = new BitmapImage();
            bitmap.ImageOpened += (_, _) =>
            {
                if (!cancel.IsCancellationRequested)
                {
                    PreviewLoaded(bitmap);
                }
            };
            bitmap.ImageFailed += (_, _) =>
            {
                if (!cancel.IsCancellationRequested)
                {
                    PreviewFailed(message);
                }
            };
            // Connected before it loads, so Windows decodes it at the size shown.
            PreviewImage.Source = bitmap;

            var auth = App.Subscriptions.GetImageAuthorization(message.ServerUrl, message.Topic, uri);
            if (auth is null)
            {
                bitmap.UriSource = uri;
                return;
            }

            var bytes = await ImageLoader.DownloadAsync(uri, auth, MaxPreviewBytes, cancel.Token);
            if (cancel.IsCancellationRequested)
            {
                return;
            }
            if (bytes is null)
            {
                PreviewFailed(message);
                return;
            }
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            await bitmap.SetSourceAsync(stream);
            if (!cancel.IsCancellationRequested)
            {
                PreviewLoaded(bitmap);
            }
        }
        catch (Exception ex)
        {
            AttachmentDownloader.LogFailure("Loading an image preview failed", ex);
            if (!cancel.IsCancellationRequested)
            {
                PreviewFailed(message);
            }
        }
    }

    private void PreviewLoaded(BitmapImage bitmap)
    {
        PreviewRing.IsActive = false;
        PreviewArea.MinWidth = 0;
        PreviewArea.MinHeight = 0;
        // Never enlarge past the image's own size: small images stay sharp.
        if (bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0)
        {
            PreviewImage.MaxWidth = Math.Min(MaxPreviewWidth, bitmap.PixelWidth);
            PreviewImage.MaxHeight = Math.Min(MaxPreviewHeight, bitmap.PixelHeight);
        }
    }

    private void PreviewFailed(NtfyMessage message)
    {
        try
        {
            PreviewRing.IsActive = false;
            PreviewButton.Visibility = Visibility.Collapsed;
            PreviewImage.Source = null;
            ShowCard(message);
        }
        catch (Exception ex)
        {
            Log.Error("Showing the attachment card failed", ex);
        }
    }

    // --- File card ---

    private void ShowCard(NtfyMessage message)
    {
        var uri = message.AttachmentUri;
        var expired = message.AttachmentExpired;

        KindIcon.Glyph = message.AttachmentKind switch
        {
            AttachmentKind.Image => "\uEB9F",
            AttachmentKind.Video => "\uE714",
            AttachmentKind.Audio => "\uE8D6",
            AttachmentKind.Pdf => "\uEA90",
            AttachmentKind.Archive => "\uF012",
            AttachmentKind.Text => "\uE8A5",
            _ => "\uE7C3",
        };
        NameText.Text = message.AttachmentLabel;
        ToolTipService.SetToolTip(NameText, message.AttachmentLabel);

        var details = new List<string>();
        if (message.AttachmentSizeDisplay is { } size)
        {
            details.Add(size);
        }
        if (!expired && message.AttachmentExpiryDisplay is { } expiry)
        {
            details.Add(Loc.F("Msg_AvailableUntil", expiry));
        }
        if (details.Count == 0 && !expired && uri is not null)
        {
            details.Add(uri.Host);
        }
        DetailsText.Text = string.Join(" · ", details);
        DetailsText.Visibility = XamlHelpers.BoolToVisibility(details.Count > 0);
        ExpiredText.Visibility = XamlHelpers.BoolToVisibility(expired);

        FileButtons.Visibility = XamlHelpers.BoolToVisibility(uri is not null && !expired);
        FileCard.Visibility = Visibility.Visible;
        UpdateSaving();
    }

    private void UpdateSaving()
    {
        var saving = _message is not null && Saving.Contains(_message);
        SaveButton.IsEnabled = !saving;
        SaveRing.IsActive = saving;
        SaveRing.Visibility = XamlHelpers.BoolToVisibility(saving);
    }

    private void ShowError(string? text)
    {
        ErrorText.Text = text ?? string.Empty;
        ErrorText.Visibility = XamlHelpers.StringToVisibility(text);
    }

    private void Open_Click(object sender, RoutedEventArgs e) =>
        UrlLauncher.Open(_message?.AttachmentUri?.AbsoluteUri);

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_message is not { AttachmentUri: { } uri } message || !Saving.Add(message))
        {
            return;
        }
        string? error = null;
        try
        {
            ShowError(null);
            UpdateSaving();
            var path = await PickPathAsync(message.AttachmentLabel);
            if (path is not null)
            {
                // Credentials only go to the message's own server.
                var auth = App.Subscriptions.GetImageAuthorization(message.ServerUrl, message.Topic, uri);
                await AttachmentDownloader.SaveAsync(uri, auth, path);
            }
        }
        catch (Exception ex)
        {
            AttachmentDownloader.LogFailure("Saving an attachment failed", ex);
            error = Loc.F("Msg_SaveFailed", ex.Message);
        }

        try
        {
            Saving.Remove(message);
            UpdateSaving();
            if (error is null)
            {
                return;
            }
            if (ReferenceEquals(message, _message))
            {
                ShowError(error);
            }
            else
            {
                // The list has reused this card for another message meanwhile.
                App.Notifications.ShowInfo(message.AttachmentLabel, error);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Reporting a failed save failed", ex);
        }
    }

    private static async Task<string?> PickPathAsync(string name)
    {
        var fileName = SafeFileName(name);
        var extension = Path.GetExtension(fileName);
        // The picker rejects unusual extensions; "." means "any".
        if (extension.Length is < 2 or > 12 || !extension.Skip(1).All(char.IsAsciiLetterOrDigit))
        {
            extension = ".";
        }

        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.Downloads,
            SuggestedFileName = fileName,
        };
        picker.FileTypeChoices.Add(Loc.S("Msg_SaveFileType"), new List<string> { extension });
        // Pickers need the owning window's HWND in WinUI 3.
        WinRT.Interop.InitializeWithWindow.Initialize(picker, App.WindowHandle);
        var file = await picker.PickSaveFileAsync();
        return string.IsNullOrEmpty(file?.Path) ? null : file.Path;
    }

    /// <summary>The publisher chose this name: keep it to a plain, reasonably short file name.</summary>
    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(name
            .Select(c => invalid.Contains(c) || char.IsControl(c) || char.IsSurrogate(c) ||
                // Invisible direction marks can disguise the real extension.
                char.GetUnicodeCategory(c) == UnicodeCategory.Format ? '_' : c)
            .ToArray()).Trim(' ', '.');
        if (safe.Length > 100)
        {
            var extension = Path.GetExtension(safe);
            safe = extension.Length <= 12 ? safe[..(100 - extension.Length)] + extension : safe[..100];
        }
        return safe.Length == 0 ? "attachment" : safe;
    }
}
