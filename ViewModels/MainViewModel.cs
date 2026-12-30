using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NtfyDesktop.Models;
using NtfyDesktop.Services;

namespace NtfyDesktop.ViewModels;

/// <summary>
/// Central shell view model. Mirrors the ntfy web app: a sidebar of topics
/// ("All notifications" + each subscription) and a main pane showing the
/// selected topic's notifications. Owns the sidebar entries, the current
/// filtered message list, per-topic unread counts, and the toolbar state.
/// </summary>
public partial class MainViewModel : ObservableObject
{
    private readonly SubscriptionManager _manager;

    public MainViewModel()
    {
        _manager = App.Subscriptions;

        _manager.Subscriptions.CollectionChanged += OnSubscriptionsChanged;
        _manager.Messages.CollectionChanged += OnMessagesChanged;
        _manager.MessageReceived += OnMessageReceived;

        RebuildEntries();
        SelectedEntry = Entries.Count > 0 ? Entries[0] : null;
    }

    /// <summary>Sidebar entries: index 0 is "All notifications", then one per subscription.</summary>
    public ObservableCollection<NavEntry> Entries { get; } = new();

    /// <summary>Messages shown in the main pane (filtered to the selected entry, newest first).</summary>
    public BulkObservableCollection<NtfyMessage> CurrentMessages { get; } = new();

    [ObservableProperty]
    public partial NavEntry? SelectedEntry { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyTopic))]
    [NotifyPropertyChangedFor(nameof(ShowNoResults))]
    public partial bool HasMessages { get; set; }

    /// <summary>Filters the feed: every word must appear in the title, body, tags or topic name.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearching))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyTopic))]
    [NotifyPropertyChangedFor(nameof(ShowNoResults))]
    [NotifyPropertyChangedFor(nameof(NoResultsText))]
    public partial string SearchText { get; set; } = string.Empty;

    public bool IsSearching => !string.IsNullOrWhiteSpace(SearchText);

    /// <summary>The "no notifications yet" state: subscribed, nothing to show, not searching.</summary>
    public bool ShowEmptyTopic => HasSubscriptions && !HasMessages && !IsSearching;

    /// <summary>A search that matched nothing.</summary>
    public bool ShowNoResults => HasSubscriptions && !HasMessages && IsSearching;

    public string NoResultsText => Loc.F("Search_NoMatch", SearchText.Trim());

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _searchTimer;

    partial void OnSearchTextChanged(string value)
    {
        // Not on every key: with a long history each search takes a moment.
        _searchTimer ??= App.DispatcherQueue.CreateTimer();
        _searchTimer.Stop();
        if (value.Length == 0)
        {
            RebuildCurrentMessages(scrollToNewest: true);
            return;
        }
        _searchTimer.Interval = TimeSpan.FromMilliseconds(150);
        _searchTimer.IsRepeating = false;
        _searchTimer.Tick -= OnSearchTimer;
        _searchTimer.Tick += OnSearchTimer;
        _searchTimer.Start();
    }

    private void OnSearchTimer(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) =>
        RebuildCurrentMessages(scrollToNewest: true);

    /// <summary>When true, the content area shows Settings instead of the topic feed.</summary>
    [ObservableProperty]
    public partial bool ShowSettings { get; set; }

    public bool ShowContent => !ShowSettings;

    partial void OnShowSettingsChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowContent));
        MarkVisibleTopicRead();
    }

    public bool HasSubscriptions => _manager.Subscriptions.Count > 0;

    public bool IsAllSelected => SelectedEntry?.IsAll ?? true;

    public Subscription? SelectedSubscription => SelectedEntry?.Subscription;

    public string SelectedTitle => SelectedEntry?.Title ?? Loc.S("All_Title");

    public string SelectedSubtitle
    {
        get
        {
            if (SelectedEntry is null || SelectedEntry.IsAll)
            {
                var n = _manager.Subscriptions.Count;
                return n == 1 ? Loc.S("Main_OneTopic") : Loc.F("Main_TopicCount", n);
            }
            return SelectedEntry.StatusSubtitle;
        }
    }

    /// <summary>True when a real topic (not "All") is selected, enabling topic-specific actions.</summary>
    public bool CanActOnTopic => SelectedSubscription is not null;

    public bool SelectedIsMuted => SelectedSubscription?.IsMuted ?? false;

    /// <summary>The example publish command shown on the empty-topic state.</summary>
    public string ExampleCommand
    {
        get
        {
            var sub = SelectedSubscription;
            if (sub is null)
            {
                return "curl -d \"Hello world\" ntfy.sh/mytopic";
            }
            // curl assumes http:// without a scheme, which only ntfy.sh is known to accept.
            var server = ServerCredential.SameServer(sub.ServerUrl, "https://ntfy.sh")
                ? "ntfy.sh"
                : sub.ServerUrl.Trim().TrimEnd('/');
            return $"curl -d \"Backup successful 🎉\" {server}/{sub.Topic}";
        }
    }

    private NavEntry? _lastRealEntry;

    partial void OnSelectedEntryChanged(NavEntry? value)
    {
        // The "Subscribed topics" header is not selectable — bounce the selection
        // back to the last real entry. With a TwoWay SelectedItem binding this also
        // resets the NavigationView's highlight off the header.
        if (value is { IsHeader: true })
        {
            SelectedEntry = _lastRealEntry;
            return;
        }

        if (_lastRealEntry is not null)
        {
            _lastRealEntry.PropertyChanged -= OnSelectedEntryPropertyChanged;
        }
        SwitchDraft(_lastRealEntry?.Subscription, value?.Subscription);
        _lastRealEntry = value;
        if (value is not null)
        {
            value.PropertyChanged += OnSelectedEntryPropertyChanged;
            value.UnreadCount = 0;
            ShowSettings = false; // selecting a topic leaves the Settings pane
        }
        UpdateUnreadIndicator();
        MarkVisibleTopicRead();
        RebuildCurrentMessages(scrollToNewest: true);
        OnPropertyChanged(nameof(IsAllSelected));
        OnPropertyChanged(nameof(CanMarkAllRead));
        OnPropertyChanged(nameof(SelectedSubscription));
        OnPropertyChanged(nameof(SelectedTitle));
        OnPropertyChanged(nameof(SelectedSubtitle));
        OnPropertyChanged(nameof(CanActOnTopic));
        OnPropertyChanged(nameof(SelectedIsMuted));
        OnPropertyChanged(nameof(ExampleCommand));
        WindowTitleChanged?.Invoke(WindowTitle);
    }

    private void OnSelectedEntryPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(NavEntry.StatusSubtitle):
                OnPropertyChanged(nameof(SelectedSubtitle));
                break;
            case nameof(NavEntry.IsMuted):
                RefreshToolbar();
                break;
            case nameof(NavEntry.Title):
                OnPropertyChanged(nameof(SelectedTitle));
                OnPropertyChanged(nameof(ExampleCommand));
                WindowTitleChanged?.Invoke(WindowTitle);
                break;
        }
    }

    /// <summary>Selects a topic in the sidebar, if still subscribed (toast click, tray menu).</summary>
    public void OpenTopic(string? serverUrl, string? topic)
    {
        var entry = Entries.FirstOrDefault(en =>
            en.Subscription is { } sub && sub.Topic == topic && ServerCredential.SameServer(sub.ServerUrl, serverUrl));
        if (entry is not null)
        {
            SearchText = string.Empty; // a leftover filter could hide the message
            SelectedEntry = entry;
            ShowSettings = false;
        }
    }

    /// <summary>Window title: the selected topic, or the app name for "All".</summary>
    public string WindowTitle =>
        SelectedSubscription is { } sub ? $"{sub.DisplayLabel} — Notidesk" : "Notidesk";

    /// <summary>Raised when <see cref="WindowTitle"/> should be re-applied to the window.</summary>
    public event System.Action<string>? WindowTitleChanged;

    private void OnSubscriptionsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Update the sidebar entries incrementally. Clearing the whole collection
        // while the NavigationView has a bound SelectedItem crashes the control, so
        // we add/remove individual entries and only fully rebuild as a last resort.
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add when e.NewItems is not null:
                EnsureHeader();
                NavEntry? added = null;
                foreach (Subscription sub in e.NewItems)
                {
                    added = new NavEntry(sub);
                    Entries.Add(added);
                }
                if (added is not null)
                {
                    // Defer selecting the new topic until the NavigationView has
                    // realized its container. Setting the bound SelectedItem to a
                    // just-added item synchronously (mid collection-change) faults
                    // the control. Low priority lets layout settle first.
                    var toSelect = added;
                    App.DispatcherQueue?.Post(
                        () =>
                        {
                            if (Entries.Contains(toSelect))
                            {
                                SelectedEntry = toSelect;
                            }
                        },
                        Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);
                }
                break;

            case NotifyCollectionChangedAction.Remove when e.OldItems is not null:
                foreach (Subscription sub in e.OldItems)
                {
                    var entry = Entries.FirstOrDefault(en => en.Subscription == sub);
                    if (entry is null)
                    {
                        continue;
                    }
                    var wasSelected = SelectedEntry == entry;
                    // Never let the NavigationView's selected item be the one we remove.
                    if (wasSelected)
                    {
                        SelectedEntry = Entries.Count > 0 ? Entries[0] : null;
                    }
                    Entries.Remove(entry);
                }
                RemoveHeaderIfEmpty();
                break;

            default:
                var keep = SelectedSubscription;
                SelectedEntry = Entries.Count > 0 ? Entries[0] : null;
                RebuildEntries();
                SelectedEntry = (keep is not null
                    ? Entries.FirstOrDefault(en => en.Subscription == keep)
                    : null) ?? (Entries.Count > 0 ? Entries[0] : null);
                break;
        }

        OnPropertyChanged(nameof(HasSubscriptions));
        OnPropertyChanged(nameof(ShowEmptyTopic));
        OnPropertyChanged(nameof(ShowNoResults));
        OnPropertyChanged(nameof(SelectedSubtitle));
        UpdateUnreadIndicator();
    }

    /// <summary>Inserts the "Subscribed topics" header after "All" if it isn't present.</summary>
    private void EnsureHeader()
    {
        if (!Entries.Any(en => en.IsHeader))
        {
            Entries.Insert(Entries.Count > 0 ? 1 : 0, NavEntry.CreateHeader(Loc.S("Sidebar_SubscribedTopics")));
        }
    }

    /// <summary>Removes the section header when no topic entries remain.</summary>
    private void RemoveHeaderIfEmpty()
    {
        if (!Entries.Any(en => en.IsTopic))
        {
            var header = Entries.FirstOrDefault(en => en.IsHeader);
            if (header is not null)
            {
                Entries.Remove(header);
            }
        }
    }

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // One message added or removed (the usual case) changes only that row. Rebuilding
        // the feed each time redrew every visible card and lost the scroll position.
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add when e.NewItems is [NtfyMessage added]:
                if (FeedFilter()(added))
                {
                    // Usually the newest; topics catching up can bring older ones.
                    var newestFirst = App.Settings.NewestFirst;
                    var newer = 0;
                    while (newer < CurrentMessages.Count &&
                        CurrentMessages[newestFirst ? newer : CurrentMessages.Count - 1 - newer].Time > added.Time)
                    {
                        newer++;
                    }
                    CurrentMessages.Insert(newestFirst ? newer : CurrentMessages.Count - newer, added);
                    OnFeedChanged();
                    if (newer == 0)
                    {
                        MessageArrived?.Invoke(added);
                    }
                }
                break;

            case NotifyCollectionChangedAction.Remove when e.OldItems is [NtfyMessage removed]:
                if (CurrentMessages.Remove(removed))
                {
                    OnFeedChanged();
                }
                DropUnreadOfRemoved();
                break;

            default:
                RebuildCurrentMessages();
                DropUnreadOfRemoved();
                break;
        }
    }

    /// <summary>A topic can't have more unread messages than messages (they were deleted).</summary>
    private void DropUnreadOfRemoved()
    {
        foreach (var entry in Entries.Where(en => en.IsTopic && en.HasUnread))
        {
            var sub = entry.Subscription!;
            var left = _manager.Messages.Count(m =>
                m.Topic == sub.Topic && ServerCredential.SameServer(m.ServerUrl, sub.ServerUrl));
            entry.UnreadCount = Math.Min(entry.UnreadCount, left);
        }
        UpdateUnreadIndicator();
    }

    /// <summary>"Mark all as read" in "All notifications".</summary>
    public void MarkAllRead()
    {
        foreach (var entry in Entries.Where(en => en.IsTopic && en.HasUnread))
        {
            entry.UnreadCount = 0;
            _ = App.Notifications.RemoveTopicAsync(entry.Subscription!.ServerUrl, entry.Subscription.Topic);
        }
        UpdateUnreadIndicator();
    }

    /// <summary>Shows "Mark all as read": the feed of every topic, with something unread.</summary>
    public bool CanMarkAllRead => IsAllSelected && _totalUnread > 0;

    /// <summary>
    /// A new message was added to the visible feed. The view follows it if the user is at
    /// the newest end of the list, and otherwise leaves the scroll position alone.
    /// </summary>
    public event System.Action<NtfyMessage>? MessageArrived;

    /// <summary>
    /// Asks the feed to bring this message (the newest one shown) into view: the top
    /// item when newest-first, the bottom one when oldest-first.
    /// </summary>
    public event System.Action<NtfyMessage>? ScrollToNewestRequested;

    /// <summary>Re-orders the feed after the "Message order" setting changed.</summary>
    public void ApplyMessageOrder() => RebuildCurrentMessages(scrollToNewest: true);

    private void OnMessageReceived(NtfyMessage message)
    {
        // Unread unless that topic is on screen right now, like the Mac app. Messages we
        // published ourselves are never "unread".
        if (message.IsOwn)
        {
            return;
        }
        foreach (var entry in Entries)
        {
            if (entry.Subscription is { } sub &&
                sub.Topic == message.Topic &&
                ServerCredential.SameServer(sub.ServerUrl, message.ServerUrl) &&
                !(entry == SelectedEntry && FeedOnScreen))
            {
                entry.UnreadCount++;
            }
        }
        UpdateUnreadIndicator();
    }

    private bool _windowShown = true;
    private bool _windowActive;
    private int _totalUnread;
    private DateTime _headersDay = DateTime.Today;

    /// <summary>The user is looking at the feed: the window is visible and in front.</summary>
    private bool FeedOnScreen => _windowShown && _windowActive && !ShowSettings;

    /// <summary>Raised with the number of unread messages (tray dot and taskbar badge).</summary>
    public event System.Action<int>? UnreadTotalChanged;

    /// <summary>Called by the window when it is shown, hidden, activated or deactivated.</summary>
    public void SetWindowState(bool shown, bool active)
    {
        _windowShown = shown;
        _windowActive = active;
        MarkVisibleTopicRead();

        if (shown && _headersDay != DateTime.Today)
        {
            UpdateDayHeaders(); // "Today" became "Yesterday"
        }
    }

    /// <summary>Clears the badge and the toasts of the topic on screen.</summary>
    private void MarkVisibleTopicRead()
    {
        if (!FeedOnScreen || SelectedEntry is not { IsTopic: true, Subscription: { } sub } entry)
        {
            return;
        }
        entry.UnreadCount = 0;
        UpdateUnreadIndicator();
        _ = App.Notifications.RemoveTopicAsync(sub.ServerUrl, sub.Topic);
    }

    private void UpdateUnreadIndicator()
    {
        var total = Entries.Where(en => en.IsTopic).Sum(en => en.UnreadCount);
        if (Entries.FirstOrDefault(en => en.IsAll) is { } all)
        {
            all.UnreadCount = total;
        }
        if (total != _totalUnread)
        {
            _totalUnread = total;
            OnPropertyChanged(nameof(CanMarkAllRead));
            UnreadTotalChanged?.Invoke(total);
        }
    }

    private void RebuildEntries()
    {
        // The "All notifications" entry at index 0 is persistent and never removed.
        // Clearing the collection that backs NavigationView.MenuItemsSource — especially
        // while its selected item is in it — crashes the control, so we keep index 0 and
        // only reconcile the topic rows after it (removing from the end, never Clear()).
        if (Entries.Count == 0)
        {
            Entries.Add(new NavEntry(null)); // "All notifications"
        }
        while (Entries.Count > 1)
        {
            Entries.RemoveAt(Entries.Count - 1);
        }
        if (_manager.Subscriptions.Count > 0)
        {
            Entries.Add(NavEntry.CreateHeader(Loc.S("Sidebar_SubscribedTopics")));
            foreach (var sub in _manager.Subscriptions)
            {
                Entries.Add(new NavEntry(sub));
            }
        }
    }

    /// <summary>Whether a message belongs in the feed now: selected topic and search.</summary>
    private Func<NtfyMessage, bool> FeedFilter()
    {
        var sub = SelectedSubscription;
        var terms = MessageSearch.Terms(SearchText);
        return m =>
            (sub is null || (m.Topic == sub.Topic && ServerCredential.SameServer(m.ServerUrl, sub.ServerUrl))) &&
            (terms.Length == 0 || MessageSearch.Matches(m, terms, LabelFor(m)));
    }

    private void RebuildCurrentMessages(bool scrollToNewest = false)
    {
        // manager.Messages is newest-first. Show it that way by default, like ntfy's
        // web and Android apps, or oldest on top (chat style) if the user chose that
        // in Settings › Message order.
        var feed = _manager.Messages.Where(FeedFilter());
        var newestFirst = App.Settings.NewestFirst;
        CurrentMessages.ReplaceAll(newestFirst ? feed : feed.Reverse());
        OnFeedChanged();

        if (scrollToNewest && CurrentMessages.Count > 0)
        {
            ScrollToNewestRequested?.Invoke(newestFirst ? CurrentMessages[0] : CurrentMessages[^1]);
        }
    }

    private void OnFeedChanged()
    {
        UpdateDayHeaders();
        HasMessages = CurrentMessages.Count > 0;
    }

    /// <summary>Puts "Today", "Yesterday" or a date above the first message of each day.</summary>
    private void UpdateDayHeaders()
    {
        _headersDay = DateTime.Today;
        DateTime? previous = null;
        foreach (var message in CurrentMessages)
        {
            var time = message.Timestamp;
            message.DayHeader = time.Date == previous ? string.Empty : NtfyMessage.DayLabel(time);
            previous = time.Date;
        }
    }

    /// <summary>The display name the user gave the message's topic, if any.</summary>
    private string? LabelFor(NtfyMessage m) =>
        _manager.Subscriptions.FirstOrDefault(s =>
            s.Topic == m.Topic && ServerCredential.SameServer(s.ServerUrl, m.ServerUrl))?.Label;

    /// <summary>Rebuilds the feed in place (e.g. after a topic's name or look changed).</summary>
    public void RefreshFeed() => RebuildCurrentMessages();

    // --- Quick compose bar (bottom of the topic feed) ---

    private sealed record Draft(string Text, string Title, string Tags, int Priority);

    private readonly System.Collections.Generic.Dictionary<string, Draft> _drafts = new();

    /// <summary>
    /// Every topic has its own unsent message. One text for all of them sent what was typed
    /// for one topic to another.
    /// </summary>
    private void SwitchDraft(Subscription? from, Subscription? to)
    {
        if (from == to)
        {
            return;
        }
        if (from is not null)
        {
            _drafts[from.Id] = new Draft(ComposeText, ComposeTitle, ComposeTags, ComposePriorityIndex);
        }
        var draft = to is not null && _drafts.Remove(to.Id, out var saved)
            ? saved
            : new Draft(string.Empty, string.Empty, string.Empty, 2);
        ComposeText = draft.Text;
        ComposeTitle = draft.Title;
        ComposeTags = draft.Tags;
        ComposePriorityIndex = draft.Priority;
        ComposeError = null;
    }

    [ObservableProperty]
    public partial string ComposeText { get; set; } = string.Empty;

    /// <summary>Why the last message couldn't be sent, or null.</summary>
    [ObservableProperty]
    public partial string? ComposeError { get; set; }

    /// <summary>True while a message is being sent.</summary>
    [ObservableProperty]
    public partial bool IsComposing { get; set; }

    [ObservableProperty]
    public partial bool ComposeExpanded { get; set; }

    [ObservableProperty]
    public partial string ComposeTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ComposeTags { get; set; } = string.Empty;

    /// <summary>0..4 maps to priority 1..5 (2 = default).</summary>
    [ObservableProperty]
    public partial int ComposePriorityIndex { get; set; } = 2;

    [RelayCommand]
    private async Task SendCompose()
    {
        if (SelectedSubscription is not { } sub || string.IsNullOrWhiteSpace(ComposeText))
        {
            return;
        }

        var text = ComposeText;
        ComposeError = null;
        IsComposing = true;
        var title = string.IsNullOrWhiteSpace(ComposeTitle) ? null : ComposeTitle.Trim();
        var tags = string.IsNullOrWhiteSpace(ComposeTags) ? null : ComposeTags.Trim();
        var priority = ComposePriorityIndex;
        ComposeText = string.Empty;

        try
        {
            var (ok, error) = await _manager.PublishQuickAsync(
                sub.ServerUrl, sub.Topic, text, title, priority + 1, tags);
            if (SelectedSubscription != sub)
            {
                // Another topic is open by now: keep the message where it belongs.
                if (!ok && (!_drafts.TryGetValue(sub.Id, out var draft) || draft.Text.Length == 0))
                {
                    _drafts[sub.Id] = new Draft(text, title ?? string.Empty, tags ?? string.Empty, priority);
                }
            }
            else if (!ok)
            {
                ComposeError = Loc.F("Send_Failed", error);
                if (string.IsNullOrEmpty(ComposeText))
                {
                    ComposeText = text; // nothing typed meanwhile: give the message back
                }
            }
            else
            {
                // The next message shouldn't go out with this one's title or as "Max".
                ComposeTitle = string.Empty;
                ComposeTags = string.Empty;
                ComposePriorityIndex = 2;
            }
        }
        finally
        {
            IsComposing = false;
        }
    }

    /// <summary>Re-raises toolbar-dependent properties (e.g. after a mute toggle).</summary>
    public void RefreshToolbar()
    {
        OnPropertyChanged(nameof(SelectedIsMuted));
        OnPropertyChanged(nameof(CanActOnTopic));
    }

    /// <summary>
    /// Removes the messages shown: what the search found, the selected topic's, or all.
    /// </summary>
    public void ClearCurrent()
    {
        if (IsSearching)
        {
            _manager.DeleteMessages(CurrentMessages.ToList());
        }
        else if (SelectedSubscription is { } sub)
        {
            _manager.ClearMessagesForTopic(sub.ServerUrl, sub.Topic);
        }
        else
        {
            _manager.ClearHistory();
        }
    }
}
