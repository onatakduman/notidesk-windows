using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using NtfyDesktop.Services;
using Windows.UI;

namespace NtfyDesktop.Views;

/// <summary><c>x:Bind</c> functions for the message feed. None of them may throw.</summary>
public static class FeedHelpers
{
    /// <summary>The badge is shown for every priority but the default.</summary>
    public static Visibility PriorityVisibility(int priority) =>
        Show(priority is 1 or 2 or 4 or 5);

    /// <summary>High and max priority also colour the card's border.</summary>
    public static Visibility PriorityBorderVisibility(int priority) => Show(priority is 4 or 5);

    public static Brush PriorityBrush(int priority) => new SolidColorBrush(PriorityColor(priority, 255));

    public static Brush PriorityBorderBrush(int priority) => new SolidColorBrush(PriorityColor(priority, 170));

    public static Brush PriorityTint(int priority) => new SolidColorBrush(PriorityColor(priority, 40));

    // Down arrow, exclamation mark, warning triangle (Segoe Fluent / MDL2).
    public static string PriorityGlyph(int priority) => priority switch
    {
        1 or 2 => "\uE74B",
        5 => "\uE7BA",
        _ => "\uE8C9",
    };

    public static string PriorityTooltip(string label) => Loc.F("Msg_PriorityTooltip", label);

    private static Color PriorityColor(int priority, byte alpha) => priority switch
    {
        5 => Color.FromArgb(alpha, 0xE5, 0x63, 0x4D),
        4 => Color.FromArgb(alpha, 0xE5, 0x9A, 0x3F),
        _ => Color.FromArgb(alpha, 0x80, 0x80, 0x80),
    };

    /// <summary>The message's icon, or null when it can't be loaded.</summary>
    public static BitmapImage? Icon(string serverUrl, string topic, Uri? uri)
    {
        try
        {
            return UrlLauncher.IsWeb(uri) ? XamlHelpers.MessageImage(serverUrl, topic, uri) : null;
        }
        catch (Exception ex)
        {
            // Some addresses .NET accepts are not valid for Windows' own Uri type.
            Log.Error("Loading a message icon failed", ex);
            return null;
        }
    }

    public static Visibility EmptyAllVisibility(bool showEmpty, bool isAllSelected) => Show(showEmpty && isAllSelected);

    public static Visibility EmptyTopicVisibility(bool showEmpty, bool isAllSelected) => Show(showEmpty && !isAllSelected);

    private static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
}
