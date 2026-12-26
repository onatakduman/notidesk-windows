using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;
using NtfyDesktop.Services;

namespace NtfyDesktop.Models;

/// <summary>
/// A message object as delivered by the ntfy streaming JSON endpoint
/// (<c>&lt;server&gt;/&lt;topic&gt;/json</c>), one JSON object per line.
/// See https://docs.ntfy.sh/subscribe/api/#json-message-format.
/// </summary>
/// <remarks>
/// Whoever publishes to a topic controls every value here, so the display helpers
/// must never throw: they are evaluated by <c>x:Bind</c> while the list is laid out.
/// </remarks>
public sealed class NtfyMessage : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    // The setters accept null ("topic": null in the JSON) and store an empty string.
    [JsonPropertyName("id")]
    [AllowNull]
    public string Id { get => _id; set => _id = value ?? string.Empty; }

    private string _id = string.Empty;

    /// <summary>Message timestamp, unix seconds.</summary>
    [JsonPropertyName("time")]
    public long Time { get; set; }

    /// <summary>"message" | "keepalive" | "open" | "poll_request".</summary>
    [JsonPropertyName("event")]
    [AllowNull]
    public string Event { get => _event; set => _event = value ?? string.Empty; }

    private string _event = string.Empty;

    [JsonPropertyName("topic")]
    [AllowNull]
    public string Topic { get => _topic; set => _topic = value ?? string.Empty; }

    private string _topic = string.Empty;

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    /// <summary>1=min, 2=low, 3=default, 4=high, 5=max.</summary>
    [JsonPropertyName("priority")]
    public int Priority { get; set; } = 3;

    [JsonPropertyName("tags")]
    public List<string>? Tags
    {
        get => _tags;
        set => _tags = value?.Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
    }

    private List<string>? _tags;

    [JsonPropertyName("click")]
    public string? Click { get; set; }

    /// <summary>Icon URL shown alongside the message.</summary>
    [JsonPropertyName("icon")]
    public string? Icon { get; set; }

    /// <summary>"text/markdown" when the message body should be rendered as Markdown.</summary>
    [JsonPropertyName("content_type")]
    public string? ContentType { get; set; }

    [JsonPropertyName("attachment")]
    public NtfyAttachment? Attachment { get; set; }

    [JsonPropertyName("actions")]
    public List<NtfyAction>? Actions
    {
        get => _actions;
        set => _actions = value?.Where(a => a is not null).ToList();
    }

    private List<NtfyAction>? _actions;

    /// <summary>
    /// Server this message arrived from. Not part of the ntfy payload; set
    /// locally so history can be displayed and filtered per server/topic.
    /// </summary>
    [JsonPropertyName("serverUrl")]
    [AllowNull]
    public string ServerUrl { get => _serverUrl; set => _serverUrl = value ?? string.Empty; }

    private string _serverUrl = string.Empty;

    /// <summary>
    /// True when this message was published by this client (runtime only). Such
    /// messages are kept in history but raise no toast and no unread badge.
    /// </summary>
    [JsonIgnore]
    public bool IsOwn { get; set; }

    /// <summary>
    /// The day label shown above this card, or empty when the card above is from the
    /// same day. Set by the feed (runtime only).
    /// </summary>
    [JsonIgnore]
    [AllowNull]
    public string DayHeader
    {
        get => _dayHeader;
        set
        {
            var text = value ?? string.Empty;
            if (_dayHeader != text)
            {
                _dayHeader = text;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DayHeader)));
            }
        }
    }

    private string _dayHeader = string.Empty;

    // --- Display helpers (computed, not serialized round-trip-critical) ---

    /// <summary>What screen readers announce for the list item.</summary>
    public override string ToString() =>
        string.IsNullOrWhiteSpace(DisplayBody) ? DisplayTitle : $"{DisplayTitle}. {DisplayBody}";

    [JsonIgnore]
    public DateTimeOffset Timestamp => FromUnix(Time);

    /// <summary>The time for today's messages, short date and time otherwise.</summary>
    [JsonIgnore]
    public string TimeDisplay =>
        Format(Timestamp, Timestamp.Date == DateTime.Today ? "t" : "g");

    /// <summary>The full date and time (tooltip).</summary>
    [JsonIgnore]
    public string FullTimeDisplay => Format(Timestamp, "F");

    /// <summary>"Today", "Yesterday" or the long date of <paramref name="day"/>.</summary>
    public static string DayLabel(DateTimeOffset day)
    {
        var date = day.ToLocalTime().Date;
        var today = DateTime.Today;
        if (date == today)
        {
            return Loc.S("Msg_Today");
        }
        return date == today.AddDays(-1) ? Loc.S("Msg_Yesterday") : Format(day.ToLocalTime(), "D");
    }

    /// <summary>Unix seconds as local time; values no calendar can hold are clamped.</summary>
    private static DateTimeOffset FromUnix(long seconds) =>
        DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(seconds, 0, MaxUnixSeconds)).ToLocalTime();

    // 9999-12-29: leaves room for any time zone below DateTimeOffset.MaxValue.
    private const long MaxUnixSeconds = 253_402_041_600;

    private static string Format(DateTimeOffset time, string format)
    {
        try
        {
            return time.ToString(format, CultureInfo.CurrentCulture);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            // Some cultures' calendars only cover a limited range of years.
            return time.ToString(format, CultureInfo.InvariantCulture);
        }
    }

    [JsonIgnore]
    public bool HasTitle => !string.IsNullOrWhiteSpace(Title);

    [JsonIgnore]
    public string DisplayTitle => HasTitle ? Title! : Topic;

    /// <summary>The card's title line: emoji tags, then the title (either may be missing).</summary>
    [JsonIgnore]
    public string TitleLine => (GetEmojiPrefix() + (HasTitle ? Title : string.Empty)).Trim();

    [JsonIgnore]
    public string DisplayBody => Message ?? string.Empty;

    [JsonIgnore]
    public string PriorityLabel => Loc.S(Priority switch
    {
        1 => "Msg_PriorityMin",
        2 => "Msg_PriorityLow",
        4 => "Msg_PriorityHigh",
        5 => "Msg_PriorityMax",
        _ => "Msg_PriorityDefault",
    });

    /// <summary>True for priorities that warrant emphasis in the UI / urgent toasts.</summary>
    [JsonIgnore]
    public bool IsHighPriority => Priority >= 4;

    /// <summary>Tags rendered with emoji shortcodes converted to glyphs, others as "#tag".</summary>
    [JsonIgnore]
    public string TagsDisplay =>
        Tags is null ? string.Empty : string.Join(' ', Tags.Select(t => EmojiShortcodes.Find(t) ?? $"#{t}"));

    [JsonIgnore]
    public bool HasTags => Tags is { Count: > 0 };

    /// <summary>Tags that aren't emoji shortcodes (the emoji ones go before the title).</summary>
    [JsonIgnore]
    public List<string> TextTags =>
        Tags is null ? new List<string>() : Tags.Where(t => EmojiShortcodes.Find(t) is null).ToList();

    [JsonIgnore]
    public bool HasTextTags => Tags?.Any(t => EmojiShortcodes.Find(t) is null) == true;

    [JsonIgnore]
    public bool HasClick => ClickUri is not null;

    /// <summary>The click target, or null if absent or not safe to open (see <see cref="UrlLauncher"/>).</summary>
    [JsonIgnore]
    public Uri? ClickUri => UrlLauncher.ToSafeUri(Click);

    /// <summary>The full click URL (tooltip, "Copy link").</summary>
    [JsonIgnore]
    public string ClickUrl => ClickUri?.AbsoluteUri ?? string.Empty;

    /// <summary>Short text for the click link: the host name, or the address of a mail link.</summary>
    [JsonIgnore]
    public string ClickLabel
    {
        get
        {
            if (ClickUri is not { } uri)
            {
                return string.Empty;
            }
            if (uri.Scheme == Uri.UriSchemeMailto)
            {
                return string.IsNullOrEmpty(uri.UserInfo) ? uri.AbsoluteUri : $"{uri.UserInfo}@{uri.Host}";
            }
            return string.IsNullOrEmpty(uri.Host) ? uri.AbsoluteUri : uri.Host;
        }
    }

    /// <summary>True when the body should be rendered as Markdown.</summary>
    [JsonIgnore]
    public bool IsMarkdown =>
        ContentType is not null && ContentType.Contains("markdown", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool HasAttachment => !string.IsNullOrWhiteSpace(Attachment?.Url);

    /// <summary>The attachment's address; only http(s), never files or network shares.</summary>
    [JsonIgnore]
    public Uri? AttachmentUri => ToWebUri(Attachment?.Url);

    /// <summary>True when the attachment is an image we can preview inline.</summary>
    [JsonIgnore]
    public bool HasImageAttachment => AttachmentKind == AttachmentKind.Image && AttachmentUri is not null;

    /// <summary>True when there is an attachment that is not an inline-previewable image.</summary>
    [JsonIgnore]
    public bool HasNonImageAttachment => HasAttachment && !HasImageAttachment;

    /// <summary>The attachment's file name: as sent, else from its URL.</summary>
    [JsonIgnore]
    public string AttachmentLabel
    {
        get
        {
            if (Attachment is null)
            {
                return string.Empty;
            }
            if (!string.IsNullOrWhiteSpace(Attachment.Name))
            {
                return Attachment.Name.Trim();
            }
            var fromUrl = Uri.UnescapeDataString(AttachmentUri?.AbsolutePath ?? string.Empty).TrimEnd('/');
            fromUrl = fromUrl[(fromUrl.LastIndexOf('/') + 1)..];
            return string.IsNullOrWhiteSpace(fromUrl) ? Loc.S("Msg_Attachment") : fromUrl;
        }
    }

    /// <summary>The attachment's general kind, from its MIME type or file extension.</summary>
    [JsonIgnore]
    public AttachmentKind AttachmentKind
    {
        get
        {
            var type = Attachment?.Type?.Trim().ToLowerInvariant() ?? string.Empty;
            var name = Attachment?.Name?.Trim() ?? string.Empty;
            var path = AttachmentUri?.AbsolutePath ?? string.Empty;
            bool Ext(params string[] extensions) => extensions.Any(e =>
                name.EndsWith(e, StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(e, StringComparison.OrdinalIgnoreCase));

            if (type.StartsWith("image/", StringComparison.Ordinal) ||
                Ext(".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp"))
            {
                return AttachmentKind.Image;
            }
            if (type.StartsWith("video/", StringComparison.Ordinal) || Ext(".mp4", ".mov", ".m4v", ".webm", ".mkv"))
            {
                return AttachmentKind.Video;
            }
            if (type.StartsWith("audio/", StringComparison.Ordinal) ||
                Ext(".mp3", ".m4a", ".wav", ".aac", ".ogg", ".flac"))
            {
                return AttachmentKind.Audio;
            }
            if (type == "application/pdf" || Ext(".pdf"))
            {
                return AttachmentKind.Pdf;
            }
            if (type.Contains("zip", StringComparison.Ordinal) || type.Contains("compressed", StringComparison.Ordinal) ||
                Ext(".zip", ".gz", ".tar", ".7z", ".rar"))
            {
                return AttachmentKind.Archive;
            }
            if (type.StartsWith("text/", StringComparison.Ordinal) ||
                Ext(".txt", ".log", ".csv", ".json", ".md", ".xml", ".yaml", ".yml"))
            {
                return AttachmentKind.Text;
            }
            return AttachmentKind.File;
        }
    }

    /// <summary>"1.2 MB" style size, or null if the server reported none.</summary>
    [JsonIgnore]
    public string? AttachmentSizeDisplay
    {
        get
        {
            if (Attachment?.Size is not > 0)
            {
                return null;
            }
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double value = Attachment.Size.Value;
            var unit = 0;
            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }
            return value.ToString(unit == 0 ? "0" : "0.#", CultureInfo.CurrentCulture) + " " + units[unit];
        }
    }

    /// <summary>True when the server has already deleted the attached file.</summary>
    [JsonIgnore]
    public bool AttachmentExpired =>
        Attachment?.Expires is > 0 and var expires && expires < DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>When the server deletes the attached file, or null if unknown.</summary>
    [JsonIgnore]
    public string? AttachmentExpiryDisplay =>
        Attachment?.Expires is > 0 and var expires ? Format(FromUnix(expires), "g") : null;

    [JsonIgnore]
    public Uri? IconUri => ToWebUri(Icon);

    [JsonIgnore]
    public bool HasIcon => IconUri is not null;

    [JsonIgnore]
    public bool HasActions => Actions is { Count: > 0 };

    /// <summary>The actions this app can run (others, like Android's "broadcast", are hidden).</summary>
    [JsonIgnore]
    public List<NtfyAction> VisibleActions =>
        Actions is null ? new List<NtfyAction>() : Actions.Where(a => a.IsSupported).ToList();

    [JsonIgnore]
    public bool HasVisibleActions => Actions?.Any(a => a.IsSupported) == true;

    private static Uri? ToWebUri(string? url) =>
        UrlLauncher.ToSafeUri(url) is { } uri && UrlLauncher.IsWeb(uri) ? uri : null;

    /// <summary>
    /// Returns the leading emoji glyphs for any tags that are emoji shortcodes,
    /// to prefix a notification title the way the ntfy clients do.
    /// </summary>
    public string GetEmojiPrefix()
    {
        var glyphs = Tags is null ? string.Empty : string.Concat(Tags.Select(EmojiShortcodes.Find));
        return glyphs.Length == 0 ? string.Empty : glyphs + " ";
    }
}

/// <summary>What an attachment is, for its icon and whether it gets a preview.</summary>
public enum AttachmentKind
{
    File,
    Image,
    Video,
    Audio,
    Pdf,
    Archive,
    Text,
}

/// <summary>A file attached to a message (uploaded to ntfy or linked by URL).</summary>
public sealed class NtfyAttachment
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("size")]
    public long? Size { get; set; }

    /// <summary>Unix seconds after which the server deletes the file.</summary>
    [JsonPropertyName("expires")]
    public long? Expires { get; set; }
}

/// <summary>An action button attached to a message (view/http/copy/broadcast).</summary>
public sealed class NtfyAction
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("action")]
    public string? Action { get; set; }

    [JsonPropertyName("label")]
    public string? Label { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    /// <summary>HTTP method for "http" actions.</summary>
    [JsonPropertyName("method")]
    public string? Method { get; set; }

    [JsonPropertyName("body")]
    public string? Body { get; set; }

    [JsonPropertyName("clear")]
    public bool Clear { get; set; }

    /// <summary>Text placed on the clipboard by "copy" actions.</summary>
    [JsonPropertyName("value")]
    public string? Value { get; set; }

    /// <summary>Request headers for "http" actions (e.g. Authorization).</summary>
    [JsonPropertyName("headers")]
    public Dictionary<string, string>? Headers { get; set; }

    private string Kind => Action?.Trim().ToLowerInvariant() ?? string.Empty;

    /// <summary>True for the action types this app runs (see <see cref="ActionRunner"/>).</summary>
    [JsonIgnore]
    public bool IsSupported => Kind is "view" or "http" or "copy";

    [JsonIgnore]
    public string DisplayLabel => string.IsNullOrWhiteSpace(Label) ? Loc.S("Action_Open") : Label.Trim();

    /// <summary>What the button does: the URL it opens or calls, or the text it copies.</summary>
    [JsonIgnore]
    public string Tooltip => Kind switch
    {
        "copy" => string.IsNullOrEmpty(Value) ? DisplayLabel : Value,
        "http" => $"{(string.IsNullOrWhiteSpace(Method) ? "POST" : Method.Trim().ToUpperInvariant())} {Url}",
        _ => string.IsNullOrWhiteSpace(Url) ? DisplayLabel : Url,
    };
}
