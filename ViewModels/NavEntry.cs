using System;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Xaml.Media;
using NtfyDesktop.Models;
using NtfyDesktop.Services;
using Windows.UI;

namespace NtfyDesktop.ViewModels;

/// <summary>
/// A single entry in the sidebar topic list. Either the special "All
/// notifications" entry (<see cref="IsAll"/>) or a wrapper around a
/// <see cref="Subscription"/>, exposing the bits the sidebar template needs and
/// forwarding the subscription's change notifications.
/// </summary>
public enum NavEntryKind
{
    All,
    Header,
    Topic,
}

public partial class NavEntry : ObservableObject
{
    public NavEntry(Subscription? subscription)
    {
        Subscription = subscription;
        Kind = subscription is null ? NavEntryKind.All : NavEntryKind.Topic;
        if (subscription is not null)
        {
            subscription.PropertyChanged += OnSubscriptionPropertyChanged;
        }
    }

    private NavEntry(string headerText)
    {
        Kind = NavEntryKind.Header;
        _headerText = headerText;
    }

    /// <summary>A non-selectable section header row (e.g. "Subscribed topics").</summary>
    public static NavEntry CreateHeader(string text) => new(text);

    private readonly string? _headerText;

    public NavEntryKind Kind { get; }

    /// <summary>The wrapped subscription, or null for the "All notifications"/header entries.</summary>
    public Subscription? Subscription { get; }

    public bool IsAll => Kind == NavEntryKind.All;

    public bool IsHeader => Kind == NavEntryKind.Header;

    public bool IsTopic => Kind == NavEntryKind.Topic;

    /// <summary>What a screen reader says for the row: name, unread messages, connection.</summary>
    public override string ToString()
    {
        if (IsHeader)
        {
            return HeaderText;
        }
        var text = HasUnread ? Title + ", " + Loc.F("Sidebar_Unread", UnreadCount) : Title;
        return IsTopic ? text + ", " + StatusText : text;
    }

    public string HeaderText => _headerText ?? string.Empty;

    [ObservableProperty]
    public partial int UnreadCount { get; set; }

    public bool HasUnread => UnreadCount > 0;

    public string Title => Subscription?.DisplayLabel ?? Loc.S("All_Title");

    public string Subtitle
    {
        get
        {
            if (Subscription is null)
            {
                return Loc.S("All_Subtitle");
            }
            if (Uri.TryCreate(Subscription.ServerUrl, UriKind.Absolute, out var uri))
            {
                return uri.Host;
            }
            return Subscription.ServerUrl;
        }
    }

    /// <summary>First letter of the topic's name, for the avatar when it has no icon.</summary>
    public string AvatarLetter => TopicLook.Letter(Subscription?.DisplayLabel);

    /// <summary>The avatar's icon glyph: the topic's chosen icon, or empty for its letter.</summary>
    public string AvatarGlyph =>
        Subscription is null ? "\uE8BD" : TopicLook.GlyphFor(Subscription.Symbol) ?? string.Empty;

    public bool ShowAvatarGlyph => AvatarGlyph.Length > 0;

    /// <summary>The topic's colour: chosen, or derived from the topic name (ntfy-style).</summary>
    public Brush AvatarBrush => TopicLook.BrushFor(Subscription);

    public bool IsMuted => Subscription?.IsMuted ?? false;

    /// <summary>Context-menu label that flips with mute state.</summary>
    public string MuteLabel => Loc.S(IsMuted ? "Mute_Unmute" : "Mute_Mute");

    /// <summary>Topics with unread messages stand out in bold.</summary>
    public Windows.UI.Text.FontWeight TitleWeight =>
        HasUnread ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;

    /// <summary>Tooltip of the connection dot, with the reason when it fails.</summary>
    public string StatusText => Status switch
    {
        ConnectionStatus.Connected => Loc.S("Status_Connected"),
        ConnectionStatus.Connecting => Loc.S("Status_Connecting"),
        ConnectionStatus.Error when !string.IsNullOrWhiteSpace(Subscription?.LastError) =>
            Loc.F("Status_ErrorDetail", Subscription!.LastError),
        ConnectionStatus.Error => Loc.S("Status_Error"),
        _ => Loc.S("Status_Disconnected"),
    };

    /// <summary>The line under the topic's name above the feed: its server, or what's wrong.</summary>
    public string StatusSubtitle => Status switch
    {
        ConnectionStatus.Connecting => Loc.F("Status_ConnectingTo", Subtitle),
        ConnectionStatus.Error => Loc.F("Status_CannotReach", Subtitle),
        ConnectionStatus.Disconnected => Loc.S("Status_Disconnected"),
        _ => IsMuted ? Loc.F("Status_Muted", Subtitle) : Subtitle,
    };

    public ConnectionStatus Status => Subscription?.Status ?? ConnectionStatus.Connected;

    public bool ShowStatusDot => Subscription is not null;

    public Brush StatusBrush => Status switch
    {
        ConnectionStatus.Connected => new SolidColorBrush(ColorFromHex("#33A474")),
        ConnectionStatus.Connecting => new SolidColorBrush(ColorFromHex("#E59A3F")),
        ConnectionStatus.Error => new SolidColorBrush(ColorFromHex("#E5634D")),
        _ => new SolidColorBrush(Colors.Gray),
    };

    private void OnSubscriptionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(Subscription.IsMuted):
                OnPropertyChanged(nameof(IsMuted));
                OnPropertyChanged(nameof(MuteLabel));
                OnPropertyChanged(nameof(StatusSubtitle));
                break;
            case nameof(Subscription.Status):
                OnPropertyChanged(nameof(Status));
                OnPropertyChanged(nameof(StatusBrush));
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(StatusSubtitle));
                break;
            case nameof(Subscription.LastError):
                OnPropertyChanged(nameof(StatusText));
                break;
            case nameof(Subscription.Topic):
            case nameof(Subscription.Label):
            case nameof(Subscription.DisplayLabel):
            case nameof(Subscription.Symbol):
            case nameof(Subscription.ColorHex):
                OnPropertyChanged(nameof(Title));
                OnPropertyChanged(nameof(AvatarLetter));
                OnPropertyChanged(nameof(AvatarGlyph));
                OnPropertyChanged(nameof(ShowAvatarGlyph));
                OnPropertyChanged(nameof(AvatarBrush));
                break;
            case nameof(Subscription.ServerUrl):
                OnPropertyChanged(nameof(Subtitle));
                OnPropertyChanged(nameof(StatusSubtitle));
                break;
        }
    }

    partial void OnUnreadCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasUnread));
        OnPropertyChanged(nameof(TitleWeight));
    }

    private static Color ColorFromHex(string hex)
    {
        hex = hex.TrimStart('#');
        var r = Convert.ToByte(hex.Substring(0, 2), 16);
        var g = Convert.ToByte(hex.Substring(2, 2), 16);
        var b = Convert.ToByte(hex.Substring(4, 2), 16);
        return Color.FromArgb(255, r, g, b);
    }
}
