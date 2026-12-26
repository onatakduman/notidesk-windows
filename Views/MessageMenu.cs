using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using NtfyDesktop.Models;
using NtfyDesktop.Services;
using Windows.ApplicationModel.DataTransfer;

namespace NtfyDesktop.Views;

/// <summary>
/// The right-click menu of a message card. Its items are built when it opens, from the
/// message the card shows at that moment (list containers are recycled).
/// </summary>
public static class MessageMenu
{
    /// <summary>
    /// Gives <paramref name="element"/> the message menu. The body needs its own: text
    /// with selection enabled would otherwise show Windows' text menu instead.
    /// </summary>
    public static void Attach(FrameworkElement element)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(new MenuFlyoutItem { Text = Loc.S("Msg_CopyMessage") }); // replaced in Opening
        menu.Opening += Menu_Opening;
        element.ContextFlyout = menu;
    }

    private static void Menu_Opening(object? sender, object e)
    {
        try
        {
            if (sender is MenuFlyout menu && menu.Target is { DataContext: NtfyMessage message } target)
            {
                Fill(menu, message, (target as RichTextBlock)?.SelectedText);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Opening the message menu failed", ex);
        }
    }

    private static void Fill(MenuFlyout menu, NtfyMessage message, string? selection)
    {
        menu.Items.Clear();

        if (!string.IsNullOrEmpty(selection))
        {
            Add(menu, "Msg_CopySelection", "\uE8C8", () => Copy(selection));
        }
        Add(menu, "Msg_CopyMessage", "\uE8C8", () => Copy(message.DisplayBody));
        if (message.HasTitle)
        {
            Add(menu, "Msg_CopyTitle", null, () => Copy(message.Title));
        }
        if (message.HasClick)
        {
            Add(menu, "Msg_OpenLink", "\uE8A7", () => UrlLauncher.Open(message.Click));
            Add(menu, "Msg_CopyLink", null, () => Copy(message.ClickUrl));
        }
        if (message.AttachmentUri is { } attachment && !message.AttachmentExpired)
        {
            Add(menu, "Msg_OpenAttachment", "\uE723", () => UrlLauncher.Open(attachment.AbsoluteUri));
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        Add(menu, "Msg_Delete", "\uE74D", () => Delete(message));
    }

    private static void Add(MenuFlyout menu, string textKey, string? glyph, Action action)
    {
        var item = new MenuFlyoutItem { Text = Loc.S(textKey) };
        if (glyph is not null)
        {
            item.Icon = new FontIcon { Glyph = glyph };
        }
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }

    /// <summary>
    /// Deletes a message from its own menu or button once the click has been handled:
    /// removing the card while its flyout is still closing takes the flyout's target away.
    /// </summary>
    public static void Delete(NtfyMessage message) =>
        App.DispatcherQueue?.Post(() => App.Subscriptions.DeleteMessage(message));

    public static void Copy(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }
        try
        {
            var data = new DataPackage();
            data.SetText(text);
            Clipboard.SetContent(data);
            // Keep the text available after Notidesk exits.
            Clipboard.Flush();
        }
        catch (Exception ex)
        {
            // Another program can hold the clipboard open.
            Log.Error("Copying to the clipboard failed", ex);
        }
    }
}
