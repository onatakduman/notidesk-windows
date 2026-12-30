using System;
using System.Linq;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using NtfyDesktop.Models;
using NtfyDesktop.Services;
using NtfyDesktop.ViewModels;
using VirtualKey = Windows.System.VirtualKey;

namespace NtfyDesktop.Views;

/// <summary>
/// The main pane: top app bar of topic actions, the chronological notification
/// feed for the selected topic (rich cards), and a quick-publish compose bar at
/// the bottom. Mirrors the ntfy web app's content area.
/// </summary>
public sealed partial class TopicView : UserControl
{
    /// <summary>How close to the newest message (in pixels) still counts as being there.</summary>
    private const double NewestEndSlack = 80;

    private ScrollViewer? _feedScroller;
    private bool _listening;

    /// <summary>The message a queued scroll will show, until the list has settled there.</summary>
    private NtfyMessage? _scrollTarget;

    public MainViewModel ViewModel => App.Main;

    /// <summary>The user wants to publish to the selected topic (empty state button).</summary>
    public event EventHandler? PublishRequested;

    /// <summary>The user dropped or chose a file to publish; the argument is its path.</summary>
    public event EventHandler<string>? PublishFileRequested;

    /// <summary>The "…" button was clicked; the argument is the element to show the menu at.</summary>
    public event EventHandler<FrameworkElement>? TopicMenuRequested;

    public TopicView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (!_listening)
            {
                _listening = true;
                ViewModel.ScrollToNewestRequested += ScrollToNewest;
                ViewModel.MessageArrived += FollowNewest;
            }
            if (ViewModel.CurrentMessages.Count > 0)
            {
                ScrollToNewest(App.Settings.NewestFirst
                    ? ViewModel.CurrentMessages[0]
                    : ViewModel.CurrentMessages[^1]);
            }
        };
        Unloaded += (_, _) =>
        {
            _listening = false;
            ViewModel.ScrollToNewestRequested -= ScrollToNewest;
            ViewModel.MessageArrived -= FollowNewest;
        };
    }

    // --- Scrolling ---

    /// <summary>Keeps the newest message in view (top or bottom, per Settings › Message order).</summary>
    private void ScrollToNewest(NtfyMessage message)
    {
        _scrollTarget = message;
        // Let the list realize the rebuilt items first.
        DispatcherQueue.Post(
            () =>
            {
                if (!ReferenceEquals(_scrollTarget, message))
                {
                    return; // a newer message arrived meanwhile and has its own scroll
                }
                if (ViewModel.CurrentMessages.Contains(message))
                {
                    MessagesList.ScrollIntoView(message);
                }
                DispatcherQueue.Post(
                    () =>
                    {
                        if (ReferenceEquals(_scrollTarget, message))
                        {
                            _scrollTarget = null;
                        }
                    },
                    DispatcherQueuePriority.Low);
            },
            DispatcherQueuePriority.Low);
    }

    /// <summary>Follows a new message, unless the user has scrolled away to read older ones.</summary>
    private void FollowNewest(NtfyMessage message)
    {
        // Read now: the row is in the collection, but the list hasn't been laid out again,
        // so the offsets still describe what the user was looking at. In a burst of messages
        // the list may be between two scrolls; it was at the newest end when they began.
        if (_scrollTarget is not null || IsAtNewestEnd())
        {
            ScrollToNewest(message);
        }
    }

    private bool IsAtNewestEnd()
    {
        _feedScroller ??= FindScrollViewer(MessagesList);
        if (_feedScroller is not { } scroller)
        {
            return true; // not shown yet
        }
        return App.Settings.NewestFirst
            ? scroller.VerticalOffset <= NewestEndSlack
            : scroller.ScrollableHeight - scroller.VerticalOffset <= NewestEndSlack;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollViewer found)
            {
                return found;
            }
            if (FindScrollViewer(child) is { } nested)
            {
                return nested;
            }
        }
        return null;
    }

    // --- Top app bar actions ---

    private async void Mute_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (ViewModel.SelectedSubscription is { } sub)
            {
                await App.Subscriptions.SetMutedAsync(sub, !sub.IsMuted);
                ViewModel.RefreshToolbar();
            }
        }
        catch (Exception ex)
        {
            Log.Error("Muting a topic failed", ex);
        }
    }

    private void Clear_Click(object sender, RoutedEventArgs e) =>
        TopicMenu.ConfirmClear(ViewModel.CurrentMessages.Count, ViewModel.ClearCurrent);

    private void MarkAllRead_Click(object sender, RoutedEventArgs e) => ViewModel.MarkAllRead();

    /// <summary>Ctrl+F.</summary>
    public void FocusSearch() => SearchInput.Focus(FocusState.Keyboard);

    // --- Files: drag and drop, and the paperclip ---

    private void Feed_DragOver(object sender, DragEventArgs e) =>
        FileDrop.Accept(e, ViewModel.SelectedSubscription is { } sub
            ? Loc.F("Drop_SendTo", sub.DisplayLabel)
            : Loc.S("Drop_Send"));

    private async void Feed_Drop(object sender, DragEventArgs e)
    {
        if (await FileDrop.PathAsync(e) is { } path)
        {
            PublishFileRequested?.Invoke(this, path);
        }
    }

    private async void Attach_Click(object sender, RoutedEventArgs e)
    {
        if (await FileDrop.PickAsync() is { } path)
        {
            PublishFileRequested?.Invoke(this, path);
        }
    }

    private void TopicMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement button)
        {
            TopicMenuRequested?.Invoke(this, button);
        }
    }

    // --- Empty states ---

    private async void SubscribeEmpty_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await Dialogs.ShowAsync(new SubscribeDialog());
        }
        catch (Exception ex)
        {
            Log.Error("Opening the subscribe dialog failed", ex);
        }
    }

    private void EmptyPublish_Click(object sender, RoutedEventArgs e) =>
        PublishRequested?.Invoke(this, EventArgs.Empty);

    private void CopyExample_Click(object sender, RoutedEventArgs e) =>
        MessageMenu.Copy(ViewModel.ExampleCommand);

    // --- Message card interactions ---

    /// <summary>Gives a new card its right-click menu (once: containers are reused).</summary>
    private void Card_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { ContextFlyout: null } card)
        {
            MessageMenu.Attach(card);
        }
    }

    private void ClickLink_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: NtfyMessage message })
        {
            UrlLauncher.Open(message.Click);
        }
    }

    private async void Action_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: NtfyAction action })
        {
            return;
        }

        try
        {
            // The button's DataContext is the action; find the message that owns it
            // (needed for "clear", which removes the message's toast).
            var message = App.Subscriptions.Messages.FirstOrDefault(m => m.Actions?.Contains(action) == true);
            await ActionRunner.RunAsync(message, action);
        }
        catch (Exception ex)
        {
            Log.Error("Running a message action failed", ex);
        }
    }

    private void CopyMessage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: NtfyMessage message })
        {
            MessageMenu.Copy(message.DisplayBody);
        }
    }

    private void DeleteMessage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: NtfyMessage message })
        {
            MessageMenu.Delete(message);
        }
    }

    // --- Compose bar ---

    private void Send_Click(object sender, RoutedEventArgs e) => Send();

    /// <summary>
    /// Enter sends, Shift+Enter starts a new line. Handled in the preview event because a
    /// multi-line box takes Enter for itself before KeyDown is raised.
    /// </summary>
    private void ComposeBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
        {
            return;
        }
        var shift = (Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(VirtualKey.Shift) &
            Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        if (!shift)
        {
            e.Handled = true;
            Send();
        }
    }

    private void Send()
    {
        if (!ViewModel.IsComposing && ViewModel.SendComposeCommand.CanExecute(null))
        {
            ViewModel.SendComposeCommand.Execute(null);
        }
    }

    private void ComposeError_Closed(InfoBar sender, InfoBarClosedEventArgs args) =>
        ViewModel.ComposeError = null;
}
