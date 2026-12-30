using System;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NtfyDesktop.Models;
using NtfyDesktop.Services;

namespace NtfyDesktop.Views;

/// <summary>
/// Everything you can do with one topic. The sidebar's "…" button and right-click and
/// the feed's toolbar all show this menu, so they offer the same commands.
/// </summary>
public static class TopicMenu
{
    public static MenuFlyout Create(Subscription sub)
    {
        var menu = new MenuFlyout();

        void Add(string text, string glyph, Action action)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
            item.Click += (_, _) =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    Log.Error("Topic menu command failed", ex);
                }
            };
            menu.Items.Add(item);
        }

        Add(Loc.S("TopicMenuEdit/Text"), "\uE70F", () => _ = Dialogs.ShowAsync(new SubscribeDialog(sub)));
        Add(Loc.S(sub.IsMuted ? "Mute_Unmute" : "Mute_Mute"), sub.IsMuted ? "\uE767" : "\uE74F",
            () => _ = App.Subscriptions.SetMutedAsync(sub, !sub.IsMuted));
        menu.Items.Add(new MenuFlyoutSeparator());
        Add(Loc.S("MainWindow_SendTestNotification/Text"), "\uE724", () => SendTest(sub));
        Add(Loc.S("TopicMenuConnectAgent/Text"), "\uE756", () => _ = Dialogs.ShowAsync(new AgentDialog(sub)));
        Add(Loc.S("TopicMenu_CopyUrl"), "\uE8C8", () => MessageMenu.Copy(TopicUrl(sub)));
        Add(Loc.S("TopicMenu_OpenInBrowser"), "\uE774", () => UrlLauncher.Open(TopicUrl(sub)));
        menu.Items.Add(new MenuFlyoutSeparator());
        Add(Loc.S("MainWindow_ClearAllNotifications/Text"), "\uE74D",
            () => ConfirmClear(
                App.Subscriptions.Messages.Count(m => m.Topic == sub.Topic && ServerCredential.SameServer(m.ServerUrl, sub.ServerUrl)),
                () => App.Subscriptions.ClearMessagesForTopic(sub.ServerUrl, sub.Topic)));
        Add(Loc.S("MainWindow_Unsubscribe/Text"), "\uE711", () => ConfirmUnsubscribe(sub));
        return menu;
    }

    public static void ShowAt(Subscription sub, FrameworkElement target, Windows.Foundation.Point? position = null)
    {
        var menu = Create(sub);
        if (position is { } point)
        {
            menu.ShowAt(target, point);
        }
        else
        {
            menu.ShowAt(target);
        }
    }

    private static string TopicUrl(Subscription sub) =>
        $"{sub.ServerUrl.Trim().TrimEnd('/')}/{Uri.EscapeDataString(sub.Topic)}";

    private static async void SendTest(Subscription sub)
    {
        try
        {
            // notifySelf: the whole point of a test is to see the toast, so it is not
            // filtered out like other messages published from this app.
            var (ok, error) = await App.Subscriptions.PublishQuickAsync(
                sub.ServerUrl, sub.Topic,
                Loc.S("TestNotification_Message"),
                title: Loc.S("TestNotification_Title"), priority: 3, tags: "white_check_mark", notifySelf: true);
            if (!ok)
            {
                await Dialogs.ShowAsync(new ContentDialog
                {
                    Title = Loc.S("MainWindow_SendTestNotification/Text"),
                    Content = Loc.F("Send_Failed", error),
                    CloseButtonText = Loc.S("Common_Close"),
                });
            }
        }
        catch (Exception ex)
        {
            Log.Error("Sending the test failed", ex);
        }
    }

    /// <summary>Asks before messages are deleted: there is no way to get them back.</summary>
    public static async void ConfirmClear(int count, Action clear)
    {
        if (count == 0)
        {
            return;
        }
        try
        {
            var confirm = new ContentDialog
            {
                Title = Loc.S("Clear_Title"),
                Content = count == 1 ? Loc.S("Clear_ConfirmOne") : Loc.F("Clear_Confirm", count),
                PrimaryButtonText = Loc.S("Clear_Button"),
                CloseButtonText = Loc.S("Common_Cancel"),
                DefaultButton = ContentDialogButton.Close,
            };
            if (await Dialogs.ShowAsync(confirm) == ContentDialogResult.Primary)
            {
                clear();
            }
        }
        catch (Exception ex)
        {
            Log.Error("Clearing messages failed", ex);
        }
    }

    /// <summary>Asks first: unsubscribing also removes the topic's messages.</summary>
    public static async void ConfirmUnsubscribe(Subscription sub)
    {
        try
        {
            var confirm = new ContentDialog
            {
                Title = Loc.S("Unsubscribe_Title"),
                Content = Loc.F("Unsubscribe_Confirm", sub.DisplayLabel),
                PrimaryButtonText = Loc.S("Unsubscribe_Title"),
                CloseButtonText = Loc.S("Common_Cancel"),
                DefaultButton = ContentDialogButton.Close,
            };
            if (await Dialogs.ShowAsync(confirm) == ContentDialogResult.Primary)
            {
                App.Subscriptions.ClearMessagesForTopic(sub.ServerUrl, sub.Topic);
                await App.Subscriptions.RemoveSubscriptionAsync(sub);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Unsubscribing failed", ex);
        }
    }
}
