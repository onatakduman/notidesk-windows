using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NtfyDesktop.Models;
using NtfyDesktop.Services;
using Windows.UI;

namespace NtfyDesktop.Views;

/// <summary>
/// A message's body on its card: selectable text, rendered in code. Follows the
/// DataContext, so a recycled list container shows its new message.
/// </summary>
public sealed partial class MessageBody : UserControl
{
    private readonly RichTextBlock _text;
    private NtfyMessage? _message;

    public MessageBody()
    {
        _text = new RichTextBlock
        {
            IsTextSelectionEnabled = true,
            TextWrapping = TextWrapping.Wrap,
        };
        MessageMenu.Attach(_text);
        Content = _text;

        DataContextChanged += (_, args) => Show(args.NewValue);
        Loaded += (_, _) => Show(DataContext);
        ActualThemeChanged += (_, _) => Render();
    }

    private void Show(object? context)
    {
        // Null while the container is being recycled: keep the text until the next message.
        if (context is NtfyMessage message && !ReferenceEquals(message, _message))
        {
            _message = message;
            Render();
        }
    }

    private void Render()
    {
        try
        {
            if (_message is null)
            {
                return;
            }
            Visibility = string.IsNullOrWhiteSpace(_message.DisplayBody) ? Visibility.Collapsed : Visibility.Visible;
            MarkdownRenderer.Render(_text, _message.DisplayBody, _message.IsMarkdown,
                _message.IsMarkdown ? SecondaryBrush() : null);
        }
        catch (Exception ex)
        {
            Log.Error("Updating a message body failed", ex);
        }
    }

    /// <summary>TextFillColorSecondary of the current theme; null (text colour) in high contrast.</summary>
    private Brush? SecondaryBrush() =>
        IsHighContrast() ? null :
        new SolidColorBrush(ActualTheme == ElementTheme.Dark
            ? Color.FromArgb(0xC5, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x9E, 0x00, 0x00, 0x00));

    private static bool IsHighContrast()
    {
        try
        {
            return new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
