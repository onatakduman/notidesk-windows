using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.System.Power;
using NtfyDesktop.Models;
using Windows.Networking.Connectivity;

namespace NtfyDesktop.Services;

/// <summary>
/// Owns all subscription streaming connections and the shared message history.
/// Each subscription runs a background loop that streams the ntfy
/// newline-delimited JSON endpoint, reconnecting with exponential backoff on
/// failure and resuming from the last received message ID so nothing published
/// while the app was closed, asleep or offline is missed. New messages are added to
/// <see cref="Messages"/> (on the UI thread) and surfaced via
/// <see cref="MessageReceived"/>.
/// </summary>
public sealed class SubscriptionManager
{
    /// <summary>
    /// ntfy sends a keepalive every 45 s by default. If nothing at all arrives for this
    /// long the connection is presumed dead and is re-established. Without this, a
    /// socket left half-open by sleep/resume or a network switch keeps the topic
    /// "Connected" forever while no messages arrive.
    /// </summary>
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(120);

    /// <summary>Longest a message is held back while waiting for our own publish response.</summary>
    private static readonly TimeSpan OwnMessageHoldTimeout = TimeSpan.FromSeconds(10);

    private const int MaxRememberedOwnIds = 500;

    private readonly PersistenceService _persistence;
    private readonly DispatcherQueue _dispatcher;

    private readonly HttpClient _streamClient = new() { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>
    /// Title, tags, file name and so on travel in headers. ntfy reads them as UTF-8, but
    /// .NET refuses anything but ASCII unless told otherwise, so a title with "ş" or an
    /// emoji failed to send.
    /// </summary>
    private readonly HttpClient _publishClient = new(new SocketsHttpHandler
    {
        RequestHeaderEncodingSelector = (_, _) => Encoding.UTF8,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(30),
    })
    {
        // Per request, see PublishAsync: a large file may take longer than any fixed limit.
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private static readonly TimeSpan PublishTimeout = TimeSpan.FromSeconds(100);

    private readonly Dictionary<string, CancellationTokenSource> _running = new();
    private readonly HashSet<string> _seenMessageIds = new();
    private readonly object _saveGate = new();

    // Own-message filter state (see RaiseOrHold / EndOwnPublish), guarded by _ownGate.
    private readonly object _ownGate = new();
    private readonly HashSet<string> _ownMessageIds = new();
    private readonly Dictionary<string, int> _publishesInFlight = new();
    private readonly List<NtfyMessage> _heldMessages = new();

    private static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan MaxSaveDelay = TimeSpan.FromSeconds(10);
    private CancellationTokenSource? _saveDebounce;
    private DateTime? _unsavedSince;
    private CancellationTokenSource? _reconnectDebounce;
    private readonly object _reconnectGate = new();
    private bool _monitoringConnectivity;
    private int _maxHistory = 1000;

    public SubscriptionManager(PersistenceService persistence, DispatcherQueue dispatcher)
    {
        _persistence = persistence;
        _dispatcher = dispatcher;
    }

    /// <summary>Persisted subscriptions (also the binding source for the UI).</summary>
    public ObservableCollection<Subscription> Subscriptions { get; } = new();

    /// <summary>Message history, newest first.</summary>
    public BulkObservableCollection<NtfyMessage> Messages { get; } = new();

    /// <summary>
    /// Raised on the UI thread for each new "message" event. Messages this client
    /// published itself arrive with <see cref="NtfyMessage.IsOwn"/> set.
    /// </summary>
    public event Action<NtfyMessage>? MessageReceived;

    /// <summary>Loads persisted state and starts streaming all active subscriptions.</summary>
    public void Initialize(int maxHistory)
    {
        _maxHistory = Math.Max(50, maxHistory);

        foreach (var sub in _persistence.LoadSubscriptions())
        {
            Subscriptions.Add(sub);
        }

        // Newest first; older versions could save them mixed up.
        var history = _persistence.LoadMessages().OrderByDescending(m => m.Time).ToList();
        Messages.ReplaceAll(history);
        foreach (var msg in history)
        {
            if (!string.IsNullOrEmpty(msg.Id))
            {
                _seenMessageIds.Add(msg.Id);
            }
        }

        // Subscriptions saved by older versions have no resume marker yet: start from
        // the newest message already in history (Messages is newest-first).
        foreach (var sub in Subscriptions)
        {
            var newest = Messages.FirstOrDefault(m =>
                m.Topic == sub.Topic &&
                ServerCredential.SameServer(m.ServerUrl, sub.ServerUrl) &&
                !string.IsNullOrEmpty(m.Id));
            if (sub.LastMessageId is null && newest is not null)
            {
                sub.LastMessageId = newest.Id;
            }
            if (sub.LastMessageTime == 0 && newest is not null && newest.Id == sub.LastMessageId)
            {
                sub.LastMessageTime = newest.Time;
            }
        }

        StartAll();
        StartConnectivityMonitoring();
    }

    public void UpdateMaxHistory(int maxHistory)
    {
        _maxHistory = Math.Max(50, maxHistory);
        TrimHistory();
    }

    // --- Subscription lifecycle (call on the UI thread) ---

    public async Task AddSubscriptionAsync(Subscription sub)
    {
        Subscriptions.Add(sub);
        Start(sub);
        await SaveSubscriptionsAsync().ConfigureAwait(false);
    }

    public async Task RemoveSubscriptionAsync(Subscription sub)
    {
        Stop(sub);
        Subscriptions.Remove(sub);
        await SaveSubscriptionsAsync().ConfigureAwait(false);
    }

    /// <summary>Restarts streaming for a subscription whose config changed.</summary>
    public async Task ApplyEditAsync(Subscription sub)
    {
        // Restart before awaiting: after ConfigureAwait(false) we'd be on a thread-pool
        // thread, and _running is only touched on the UI thread.
        Stop(sub);
        Start(sub);
        await SaveSubscriptionsAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// A saved account's sign-in changed: topics that were added with it carry a copy, which
    /// would go on using the old password. UI thread.
    /// </summary>
    public async Task UpdateSignInAsync(ServerCredential before, ServerCredential after)
    {
        var changed = Subscriptions.Where(s =>
            ServerCredential.SameServer(s.ServerUrl, before.ServerUrl) &&
            s.AuthMode == before.AuthMode &&
            (before.AuthMode == AuthMode.Token ? s.Token == before.Token : s.Username == before.Username)).ToList();
        foreach (var sub in changed)
        {
            if (ServerCredential.SameServer(before.ServerUrl, after.ServerUrl))
            {
                sub.AuthMode = after.AuthMode;
                sub.Token = after.Token;
                sub.Username = after.Username;
                sub.Password = after.Password;
            }
        }
        // Every topic of these servers: one without its own sign-in uses the account's.
        foreach (var sub in Subscriptions.ToList())
        {
            if (ServerCredential.SameServer(sub.ServerUrl, after.ServerUrl) ||
                ServerCredential.SameServer(sub.ServerUrl, before.ServerUrl))
            {
                Stop(sub);
                Start(sub);
            }
        }
        await SaveSubscriptionsAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Toggles per-topic mute. Muted topics still stream and record history;
    /// only the Windows toast is suppressed, so streaming is left running.
    /// </summary>
    public async Task SetMutedAsync(Subscription sub, bool muted)
    {
        sub.IsMuted = muted;
        await SaveSubscriptionsAsync().ConfigureAwait(false);
    }

    public Task SaveSubscriptionsAsync() =>
        _persistence.SaveSubscriptionsAsync(Subscriptions.ToArray());

    public void StartAll()
    {
        foreach (var sub in Subscriptions)
        {
            Start(sub);
        }
    }

    public void StopAll()
    {
        foreach (var cts in _running.Values)
        {
            cts.Cancel();
        }
        _running.Clear();
    }

    /// <summary>
    /// Drops every running connection and opens a fresh one, resuming from each
    /// subscription's last message ID. UI thread. Messages a dropped loop had read but
    /// not yet recorded are fetched again by the new loop's <c>since=</c> request.
    /// </summary>
    public void ReconnectAll()
    {
        foreach (var sub in Subscriptions.ToList())
        {
            if (_running.ContainsKey(sub.Id))
            {
                Stop(sub);
                Start(sub);
            }
        }
    }

    // --- Sleep/resume and network changes ---
    //
    // After the PC wakes or the network changes, the old TCP connection is usually dead
    // but nothing tells the socket: it would sit "Connected" until the idle watchdog
    // fires (up to IdleTimeout), and a loop that was backing off after failures while
    // offline would wait up to 30 s more. Reconnect right away instead.

    private void StartConnectivityMonitoring()
    {
        if (_monitoringConnectivity)
        {
            return;
        }
        _monitoringConnectivity = true;

        try
        {
            PowerManager.SystemSuspendStatusChanged += OnSystemSuspendStatusChanged;
        }
        catch (Exception ex)
        {
            Log.Error("Suspend/resume monitoring unavailable", ex);
        }

        try
        {
            NetworkInformation.NetworkStatusChanged += OnNetworkStatusChanged;
        }
        catch (Exception ex)
        {
            Log.Error("Network change monitoring unavailable", ex);
        }
    }

    private void OnSystemSuspendStatusChanged(object? sender, object e)
    {
        try
        {
            var status = PowerManager.SystemSuspendStatus;
            if (status is SystemSuspendStatus.AutoResume or SystemSuspendStatus.ManualResume)
            {
                // Give the network adapter a moment to come back.
                RequestReconnect(TimeSpan.FromSeconds(3));
            }
        }
        catch (Exception ex)
        {
            Log.Error("Suspend status check failed", ex);
        }
    }

    private void OnNetworkStatusChanged(object sender)
    {
        try
        {
            // Raised for every adapter change (VPN, Wi-Fi roam, virtual switches...),
            // often several times in a row. Reconnect only once internet is reachable;
            // while offline the loops fail and back off, and the change that brings the
            // connection back triggers the reconnect.
            var level = NetworkInformation.GetInternetConnectionProfile()?.GetNetworkConnectivityLevel();
            if (level == NetworkConnectivityLevel.InternetAccess)
            {
                RequestReconnect(TimeSpan.FromSeconds(2));
            }
        }
        catch (Exception ex)
        {
            Log.Error("Network status check failed", ex);
        }
    }

    /// <summary>Coalesces bursts of power/network events into one reconnect. Any thread.</summary>
    private void RequestReconnect(TimeSpan delay)
    {
        CancellationToken token;
        lock (_reconnectGate)
        {
            _reconnectDebounce?.Cancel();
            _reconnectDebounce = new CancellationTokenSource();
            token = _reconnectDebounce.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return; // superseded by a newer event
            }
            _dispatcher.Post(ReconnectAll);
        });
    }

    private void Start(Subscription sub)
    {
        if (string.IsNullOrWhiteSpace(sub.Topic) || _running.ContainsKey(sub.Id))
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _running[sub.Id] = cts;
        var sinceId = sub.LastMessageId;
        _ = Task.Run(() => StreamLoopAsync(sub, sinceId, cts.Token));
    }

    private void Stop(Subscription sub)
    {
        if (_running.TryGetValue(sub.Id, out var cts))
        {
            cts.Cancel();
            _running.Remove(sub.Id);
        }
        SetStatus(sub, ConnectionStatus.Disconnected, null);
    }

    // --- Streaming ---

    private async Task StreamLoopAsync(Subscription sub, string? sinceId, CancellationToken token)
    {
        var attempt = 0;
        string? lastFailure = null;

        while (!token.IsCancellationRequested)
        {
            SetStatus(sub, ConnectionStatus.Connecting, null, token);
            var opened = false;
            ServerRefusedException? refused = null;
            try
            {
                await StreamOnceAsync(
                    sub,
                    sinceId,
                    id => sinceId = id,
                    () => opened = true,
                    token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                refused = ex as ServerRefusedException;
                SetStatus(sub, ConnectionStatus.Error, ex.Message, token);
                // Once per kind of failure: an unreachable server retries every 30 s.
                if (ex.Message != lastFailure)
                {
                    lastFailure = ex.Message;
                    Log.Info($"A topic's connection failed: {ex.GetType().Name}: {ex.Message}");
                }
            }

            if (token.IsCancellationRequested)
            {
                break;
            }

            // A connection that was established resets the backoff (so a long-lived
            // stream that drops reconnects promptly); repeated failures back off
            // exponentially, capped at 30 s, or at 5 minutes when the server said no: a
            // wrong password or "too many requests" isn't fixed by asking every 30 s, and
            // the requests themselves keep the limit used up.
            var slow = refused?.RetrySlowly == true;
            attempt = opened ? 1 : Math.Min(attempt + 1, slow ? 9 : 6);
            var delaySeconds = Math.Min(slow ? 300 : 30, (int)Math.Pow(2, attempt));
            if (refused?.RetryAfter is { TotalSeconds: > 0 } wait)
            {
                delaySeconds = Math.Max(delaySeconds, (int)Math.Min(600, wait.TotalSeconds));
            }
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        // No final status update here: Stop() already set "Disconnected", and a
        // replacement loop may be running for the same subscription by now.
    }

    private async Task StreamOnceAsync(
        Subscription sub,
        string? sinceId,
        Action<string> recordMessageId,
        Action onOpen,
        CancellationToken token)
    {
        var baseUrl = sub.ServerUrl.TrimEnd('/');
        var url = $"{baseUrl}/{Uri.EscapeDataString(sub.Topic)}/json";
        if (!string.IsNullOrEmpty(sinceId))
        {
            // Resume after the last message we have. Unlike a timestamp this can't
            // skip a message published in the same second, and on startup it fetches
            // whatever was published while the app wasn't running.
            url += $"?since={Uri.EscapeDataString(sinceId)}";
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        var auth = sub.BuildAuthorizationHeader() ?? ResolveCredentialHeader(sub.ServerUrl);
        if (auth is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", auth);
        }

        // Cancelled by Stop() (token) or by the idle watchdog (re-armed on every line).
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        idle.CancelAfter(IdleTimeout);

        try
        {
            using var response = await _streamClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw await ServerRefusedException.FromAsync(response, idle.Token).ConfigureAwait(false);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var openedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            while (true)
            {
                var line = await reader.ReadLineAsync(idle.Token).ConfigureAwait(false);
                if (line is null)
                {
                    // Stream closed by server.
                    break;
                }

                // Any traffic, keepalives included, proves the connection is alive.
                idle.CancelAfter(IdleTimeout);

                if (line.Length == 0)
                {
                    continue;
                }

                NtfyMessage? msg;
                try
                {
                    msg = JsonSerializer.Deserialize<NtfyMessage>(line);
                }
                catch (JsonException)
                {
                    continue;
                }
                if (msg is null)
                {
                    continue;
                }

                switch (msg.Event)
                {
                    case "open":
                        onOpen();
                        SetStatus(sub, ConnectionStatus.Connected, null, token);
                        openedAt = msg.Time > 0 ? msg.Time : openedAt;
                        if (string.IsNullOrEmpty(sinceId))
                        {
                            // Nothing received yet: resume from this moment (since= also takes
                            // a unix time). Without a marker, whatever was published while the
                            // app was closed or offline was never fetched for a quiet topic.
                            sinceId = openedAt.ToString(CultureInfo.InvariantCulture);
                            recordMessageId(sinceId);
                            RememberStart(sub, sinceId, token);
                        }
                        break;
                    case "keepalive":
                        break;
                    case "message":
                        if (!string.IsNullOrEmpty(msg.Id))
                        {
                            recordMessageId(msg.Id);
                        }
                        msg.ServerUrl = sub.ServerUrl;
                        HandleMessage(sub, msg, openedAt, token);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && idle.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"No data from the server for {IdleTimeout.TotalSeconds:0} seconds; reconnecting.");
        }
    }

    /// <summary>Saves where a topic without any message yet resumes from.</summary>
    private void RememberStart(Subscription sub, string marker, CancellationToken token)
    {
        _dispatcher.Post(() =>
        {
            if (!token.IsCancellationRequested && string.IsNullOrEmpty(sub.LastMessageId))
            {
                sub.LastMessageId = marker;
                DebouncedSaveMessages();
            }
        });
    }

    private void HandleMessage(Subscription sub, NtfyMessage msg, long openedAt, CancellationToken token)
    {
        _dispatcher.Post(() =>
        {
            // The subscription was stopped (removed/edited) after this line was read.
            if (token.IsCancellationRequested)
            {
                return;
            }

            if (!string.IsNullOrEmpty(msg.Id))
            {
                if (_seenMessageIds.Contains(msg.Id))
                {
                    return; // duplicate (e.g. redelivered after reconnect)
                }

                // When the since= marker is no longer in the server's cache, ntfy
                // answers with every message it still has. Those older than the newest
                // one we already received were seen here before; if they're not in
                // history any more the user deleted or cleared them (or they were
                // trimmed), so don't bring them back or toast them again. Only for what
                // the server replays: a scheduled message is delivered up to some seconds
                // after its time, when a newer message may already be here.
                if (msg.Time > 0 && msg.Time < sub.LastMessageTime && msg.Time < openedAt - 60)
                {
                    return;
                }

                _seenMessageIds.Add(msg.Id);
                sub.LastMessageId = msg.Id;
                sub.LastMessageTime = Math.Max(sub.LastMessageTime, msg.Time);
            }

            // Newest first, by time: topics catching up side by side used to end up mixed
            // (today, yesterday, today...).
            var index = 0;
            while (index < Messages.Count && Messages[index].Time > msg.Time)
            {
                index++;
            }
            Messages.Insert(index, msg);
            TrimHistory();
            DebouncedSaveMessages();
            RaiseOrHold(msg);
        });
    }

    private void TrimHistory()
    {
        var excess = Messages.Count - _maxHistory;
        if (excess == 1)
        {
            var last = Messages[^1];
            Messages.RemoveAt(Messages.Count - 1);
            Forget(last);
        }
        else if (excess > 1)
        {
            // The limit was lowered in Settings.
            var index = 0;
            Messages.RemoveWhere(_ => index++ >= _maxHistory).ForEach(Forget);
            DebouncedSaveMessages();
        }
    }

    private void Forget(NtfyMessage message)
    {
        if (!string.IsNullOrEmpty(message.Id))
        {
            _seenMessageIds.Remove(message.Id);
        }
    }

    // --- Own-message filter ---
    //
    // ntfy delivers every published message to all subscribers of the topic,
    // including this client, so publishing from the app used to pop a toast for
    // your own message. Messages we publish are now recorded in history but marked
    // IsOwn (no toast, no unread badge). The stream copy can arrive before or after
    // the publish response that tells us its ID, so a message arriving while a
    // publish to the same topic is still in flight is held briefly until the
    // response is in (or OwnMessageHoldTimeout passes).

    private static string TopicKey(string serverUrl, string topic) =>
        $"{serverUrl.Trim().TrimEnd('/').ToLowerInvariant()}|{topic.Trim()}";

    /// <summary>Decides whether a new message is ours; raises it now or holds it. UI thread.</summary>
    private void RaiseOrHold(NtfyMessage msg)
    {
        lock (_ownGate)
        {
            if (!string.IsNullOrEmpty(msg.Id) && _ownMessageIds.Remove(msg.Id))
            {
                msg.IsOwn = true;
            }
            else if (_publishesInFlight.ContainsKey(TopicKey(msg.ServerUrl, msg.Topic)))
            {
                _heldMessages.Add(msg);
                _ = ReleaseHeldLaterAsync(msg);
                return;
            }
        }

        MessageReceived?.Invoke(msg);
    }

    private async Task ReleaseHeldLaterAsync(NtfyMessage msg)
    {
        await Task.Delay(OwnMessageHoldTimeout).ConfigureAwait(false);

        bool release;
        lock (_ownGate)
        {
            release = _heldMessages.Remove(msg);
        }
        if (release)
        {
            _dispatcher.Post(() => MessageReceived?.Invoke(msg));
        }
    }

    private string BeginOwnPublish(string serverUrl, string topic)
    {
        var key = TopicKey(serverUrl, topic);
        lock (_ownGate)
        {
            _publishesInFlight[key] = _publishesInFlight.GetValueOrDefault(key) + 1;
        }
        return key;
    }

    /// <summary>
    /// Marks a publish as finished. <paramref name="messageId"/> is the ID from the
    /// publish response (null if the publish failed or the response was unreadable).
    /// </summary>
    private void EndOwnPublish(string key, string? messageId)
    {
        var release = new List<NtfyMessage>();
        lock (_ownGate)
        {
            if (_publishesInFlight.TryGetValue(key, out var count))
            {
                if (count <= 1)
                {
                    _publishesInFlight.Remove(key);
                }
                else
                {
                    _publishesInFlight[key] = count - 1;
                }
            }

            if (!string.IsNullOrEmpty(messageId))
            {
                var own = _heldMessages.FirstOrDefault(m => m.Id == messageId);
                if (own is not null)
                {
                    // Our copy arrived before the response.
                    own.IsOwn = true;
                    _heldMessages.Remove(own);
                    release.Add(own);
                }
                else
                {
                    // Not here yet (or scheduled with a delay): recognise it on arrival.
                    if (_ownMessageIds.Count >= MaxRememberedOwnIds)
                    {
                        _ownMessageIds.Clear();
                    }
                    _ownMessageIds.Add(messageId);
                }
            }

            if (!_publishesInFlight.ContainsKey(key))
            {
                // Nothing of ours is pending on this topic: anything still held is
                // someone else's message.
                foreach (var m in _heldMessages.Where(m => TopicKey(m.ServerUrl, m.Topic) == key).ToList())
                {
                    _heldMessages.Remove(m);
                    release.Add(m);
                }
            }
        }

        if (release.Count > 0)
        {
            _dispatcher.Post(() =>
            {
                foreach (var m in release)
                {
                    MessageReceived?.Invoke(m);
                }
            });
        }
    }

    // --- History ---

    /// <summary>Removes only the messages belonging to a specific server+topic, and their toasts.</summary>
    public void ClearMessagesForTopic(string serverUrl, string topic)
    {
        Messages
            .RemoveWhere(m => m.Topic == topic && ServerCredential.SameServer(m.ServerUrl, serverUrl))
            .ForEach(Forget);
        DebouncedSaveMessages();
        _ = App.Notifications.RemoveTopicAsync(serverUrl, topic);
    }

    /// <summary>Removes a single message from history, and its toast.</summary>
    public void DeleteMessage(NtfyMessage message)
    {
        if (Messages.Remove(message))
        {
            Forget(message);
            DebouncedSaveMessages();
            _ = App.Notifications.RemoveAsync(message);
        }
    }

    /// <summary>Removes these messages from history (what a search shows), and their toasts.</summary>
    public void DeleteMessages(IEnumerable<NtfyMessage> messages)
    {
        var doomed = new HashSet<NtfyMessage>(messages, ReferenceEqualityComparer.Instance);
        var removed = Messages.RemoveWhere(doomed.Contains);
        removed.ForEach(Forget);
        DebouncedSaveMessages();
        // Windows keeps at most 20 toasts of an app.
        foreach (var message in removed.Take(20))
        {
            _ = App.Notifications.RemoveAsync(message);
        }
    }

    public void ClearHistory()
    {
        Messages.Clear();
        _seenMessageIds.Clear();
        DebouncedSaveMessages();
        _ = App.Notifications.RemoveAllAsync();
    }

    /// <summary>
    /// Schedules a history write 1.5s after the last change. Must be called on the UI
    /// thread; the latest pending call
    /// wins, so writes coalesce during a burst, but no change waits longer than
    /// <see cref="MaxSaveDelay"/> (a topic with steady traffic was never saved).
    /// Subscriptions are saved too, since each one carries the ID of its newest message
    /// (the reconnect marker). Both are read when the write starts: a copy taken here could
    /// bring back a topic the user removed in the meantime.
    /// </summary>
    private void DebouncedSaveMessages()
    {
        lock (_saveGate)
        {
            _saveDebounce?.Cancel();
            _saveDebounce = new CancellationTokenSource();
            var token = _saveDebounce.Token;
            _unsavedSince ??= DateTime.UtcNow;
            var left = MaxSaveDelay - (DateTime.UtcNow - _unsavedSince.Value);
            var delay = left < SaveDelay ? left : SaveDelay;
            _ = Task.Run(async () =>
            {
                try
                {
                    if (delay > TimeSpan.Zero)
                    {
                        await Task.Delay(delay, token).ConfigureAwait(false);
                    }
                    _dispatcher.Post(() =>
                    {
                        if (!token.IsCancellationRequested)
                        {
                            _ = FlushMessagesAsync();
                        }
                    });
                }
                catch (OperationCanceledException)
                {
                    // Superseded by a newer save request.
                }
            });
        }
    }

    /// <summary>
    /// Persists the current history and subscriptions immediately (e.g. on shutdown). UI
    /// thread. Everything after the snapshot runs without the UI thread, so the shutdown
    /// code may block on it.
    /// </summary>
    public async Task FlushMessagesAsync()
    {
        var messages = Messages.ToArray();
        var subscriptions = Subscriptions.ToArray();
        lock (_saveGate)
        {
            _saveDebounce?.Cancel();
            _saveDebounce = null;
            _unsavedSince = null;
        }
        await _persistence.SaveMessagesAsync(messages).ConfigureAwait(false);
        await _persistence.SaveSubscriptionsAsync(subscriptions).ConfigureAwait(false);
    }

    /// <summary>
    /// Updates a subscription's status on the UI thread. Updates from a stream loop
    /// that has since been stopped (<paramref name="token"/> cancelled) are dropped,
    /// so they can't overwrite the status of the loop that replaced it.
    /// </summary>
    private void SetStatus(Subscription sub, ConnectionStatus status, string? error, CancellationToken token = default)
    {
        _dispatcher.Post(() =>
        {
            if (token.IsCancellationRequested)
            {
                return;
            }
            sub.Status = status;
            sub.LastError = error;
        });
    }

    // --- Publishing ---

    /// <summary>
    /// Publishes a message with the full set of ntfy options. When a local file
    /// is attached the request is a PUT with the file as the body; otherwise it
    /// is a POST with the message text as the body. Returns (success, error). A file is
    /// read while it is sent and may take as long as it needs; <paramref name="cancel"/> stops it.
    /// </summary>
    public async Task<(bool Success, string? Error)> PublishAsync(PublishOptions o, CancellationToken cancel = default)
    {
        // A message scheduled for later is a reminder to oneself: it should notify.
        var ownKey = o.NotifySelf || !string.IsNullOrWhiteSpace(o.Delay)
            ? null
            : BeginOwnPublish(o.ServerUrl, o.Topic);
        string? publishedId = null;
        try
        {
            var baseUrl = o.ServerUrl.TrimEnd('/');
            var url = $"{baseUrl}/{Uri.EscapeDataString(o.Topic)}";

            var uploadingFile = !string.IsNullOrWhiteSpace(o.LocalFilePath);
            if (uploadingFile && !File.Exists(o.LocalFilePath))
            {
                // Moved or deleted since it was chosen: don't send the message without it.
                return (false, Loc.F("Send_ErrorFileMissing", Path.GetFileName(o.LocalFilePath!)));
            }

            using var request = new HttpRequestMessage(
                uploadingFile ? HttpMethod.Put : HttpMethod.Post, url);

            if (uploadingFile)
            {
                request.Content = new StreamContent(new FileStream(
                    o.LocalFilePath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 81920, useAsync: true));
                // Lets the server refuse a file that is too large before it is sent. HTTP/2
                // also delivers a refusal that comes during the upload.
                request.Headers.ExpectContinue = true;
                request.Version = System.Net.HttpVersion.Version20;
                request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
                var fname = string.IsNullOrWhiteSpace(o.Filename) ? Path.GetFileName(o.LocalFilePath!) : o.Filename;
                request.Headers.TryAddWithoutValidation("Filename", Lines(fname).Replace('\n', ' '));
                // When the body is a file, the message text travels in a header.
                if (!string.IsNullOrWhiteSpace(o.Message))
                {
                    // A header can't hold a line break; ntfy turns "\\n" back into one.
                    request.Headers.TryAddWithoutValidation("Message", Lines(o.Message).Replace("\n", "\\n"));
                }
            }
            else
            {
                request.Content = new StringContent(Lines(o.Message), Encoding.UTF8);
                if (o.Markdown)
                {
                    // text/markdown is the most reliable markdown signal.
                    request.Content.Headers.ContentType =
                        new System.Net.Http.Headers.MediaTypeHeaderValue("text/markdown");
                }
            }

            void Header(string name, string? value)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    request.Headers.TryAddWithoutValidation(name, Lines(value).Replace('\n', ' ').Trim());
                }
            }

            Header("Title", o.Title);
            if (o.Priority is >= 1 and <= 5 && o.Priority != 3)
            {
                request.Headers.TryAddWithoutValidation("Priority", o.Priority.ToString());
            }
            Header("Tags", o.Tags);
            if (o.Markdown)
            {
                request.Headers.TryAddWithoutValidation("Markdown", "yes");
            }
            Header("Click", o.Click);
            Header("Attach", o.AttachUrl);
            if (!uploadingFile)
            {
                Header("Filename", o.Filename);
            }
            Header("Email", o.Email);
            Header("Delay", o.Delay);
            Header("Icon", o.Icon);
            Header("Actions", o.Actions);

            var auth = BuildAuthHeader(o.AuthMode, o.Token, o.Username, o.Password)
                ?? ResolveCredentialHeader(o.ServerUrl);
            if (auth is not null)
            {
                request.Headers.TryAddWithoutValidation("Authorization", auth);
            }

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            if (!uploadingFile)
            {
                limit.CancelAfter(PublishTimeout);
            }
            using var response = await _publishClient.SendAsync(request, limit.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                publishedId = await ReadMessageIdAsync(response).ConfigureAwait(false);
                // ntfy always answers with the message. Anything else is a web page: an
                // http:// address redirected to https turns the POST into a plain GET.
                return publishedId is null ? (false, Loc.S("Send_NotConfirmed")) : (true, null);
            }

            var refused = await ServerRefusedException.FromAsync(response, limit.Token).ConfigureAwait(false);
            return (false, refused.Message);
        }
        catch (OperationCanceledException)
        {
            return (false, Loc.S(cancel.IsCancellationRequested ? "Http_Canceled" : "Http_Timeout"));
        }
        catch (HttpRequestException ex) when (ex.InnerException is IOException && !string.IsNullOrWhiteSpace(o.LocalFilePath))
        {
            // Over HTTP/1.1 a server that refuses the size just hangs up.
            Log.Error("An upload was interrupted", ex);
            return (false, Loc.S("Send_UploadInterrupted"));
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
        finally
        {
            if (ownKey is not null)
            {
                EndOwnPublish(ownKey, publishedId);
            }
        }
    }

    /// <summary>XAML text boxes separate lines with a lone CR; ntfy and other clients expect LF.</summary>
    private static string Lines(string? text) =>
        (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');

    /// <summary>The publish response is the message JSON; returns its ID, or null.</summary>
    private static async Task<string?> ReadMessageIdAsync(HttpResponseMessage response)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            var id = JsonSerializer.Deserialize<NtfyMessage>(body)?.Id;
            return string.IsNullOrEmpty(id) ? null : id;
        }
        catch (Exception ex)
        {
            Log.Info($"The publish response was not a message: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>
    /// Convenience publish that resolves auth from a matching subscription (and
    /// otherwise saved credentials). Used by the quick compose bar and the
    /// "Send test notification" menu item (which sets <paramref name="notifySelf"/>).
    /// </summary>
    public Task<(bool Success, string? Error)> PublishQuickAsync(
        string serverUrl,
        string topic,
        string message,
        string? title = null,
        int priority = 3,
        string? tags = null,
        bool notifySelf = false)
    {
        var match = Subscriptions.FirstOrDefault(s =>
            ServerCredential.SameServer(s.ServerUrl, serverUrl) && s.Topic == topic);
        return PublishAsync(new PublishOptions
        {
            ServerUrl = serverUrl,
            Topic = topic,
            Message = message,
            Title = title,
            Priority = priority,
            Tags = tags,
            NotifySelf = notifySelf,
            AuthMode = match?.AuthMode ?? AuthMode.None,
            Token = match?.Token,
            Username = match?.Username,
            Password = match?.Password,
        });
    }

    /// <summary>
    /// Authorization header for loading an image (attachment or icon) of
    /// <paramref name="serverUrl"/>/<paramref name="topic"/>, or null. Credentials are only
    /// sent to the server the message came from: anyone who can publish to a topic
    /// chooses these URLs, and an image hosted elsewhere must never receive them. UI thread.
    /// </summary>
    public string? GetImageAuthorization(string serverUrl, string topic, Uri url)
    {
        if (!IsOnServer(url, serverUrl))
        {
            return null;
        }
        var sub = Subscriptions.FirstOrDefault(s =>
            s.Topic == topic && ServerCredential.SameServer(s.ServerUrl, serverUrl));
        return sub?.BuildAuthorizationHeader() ?? ResolveCredentialHeader(serverUrl);
    }

    /// <summary>True when <paramref name="url"/> has the server's scheme, host, port and base path.</summary>
    internal static bool IsOnServer(Uri url, string serverUrl)
    {
        if (!url.IsAbsoluteUri ||
            !Uri.TryCreate(serverUrl?.Trim(), UriKind.Absolute, out var server) ||
            !string.Equals(url.Scheme, server.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(url.Host, server.Host, StringComparison.OrdinalIgnoreCase) ||
            url.Port != server.Port)
        {
            return false;
        }
        // A server hosted under a path (https://example.com/ntfy) owns only that path.
        var basePath = server.AbsolutePath.TrimEnd('/') + "/";
        return url.AbsolutePath.StartsWith(basePath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The Authorization header used for <paramref name="serverUrl"/>/<paramref name="topic"/>:
    /// the topic's own sign-in if subscribed, else a saved account for the server, else null.
    /// </summary>
    public string? AuthorizationFor(string serverUrl, string? topic)
    {
        var sub = Subscriptions.FirstOrDefault(s =>
            s.Topic == topic && ServerCredential.SameServer(s.ServerUrl, serverUrl));
        return sub?.BuildAuthorizationHeader() ?? ResolveCredentialHeader(serverUrl);
    }

    /// <summary>
    /// Looks up a saved Settings credential matching the server and returns its
    /// Authorization header, or null if none applies. Used as a fallback when a
    /// subscription/publish has no auth of its own.
    /// </summary>
    private static string? ResolveCredentialHeader(string serverUrl)
    {
        var creds = App.Settings?.Credentials;
        if (creds is null)
        {
            return null;
        }
        foreach (var c in creds)
        {
            if (ServerCredential.SameServer(c.ServerUrl, serverUrl))
            {
                var header = c.BuildAuthorizationHeader();
                if (header is not null)
                {
                    return header;
                }
            }
        }
        return null;
    }

    private static string? BuildAuthHeader(AuthMode mode, string? token, string? user, string? pass)
    {
        switch (mode)
        {
            case AuthMode.Token when !string.IsNullOrWhiteSpace(token):
                return $"Bearer {token!.Trim()}";
            case AuthMode.UsernamePassword when !string.IsNullOrWhiteSpace(user):
                var raw = $"{user}:{pass}";
                return "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
            default:
                return null;
        }
    }
}
