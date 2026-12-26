using System;
using System.Text.RegularExpressions;
using NtfyDesktop.Models;

namespace NtfyDesktop.Services;

/// <summary>A message's body as plain text, for toasts and the tray menu.</summary>
public static class PlainText
{
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(200);

    private static readonly (Regex Pattern, string Replacement)[] Markdown =
    {
        (new(@"^\s{0,3}(```|~~~).*$\n?", RegexOptions.Multiline, Limit), ""),
        (new(@"^\s{0,3}#{1,6}[ \t]+", RegexOptions.Multiline, Limit), ""),
        (new(@"^\s{0,3}>[ \t]?", RegexOptions.Multiline, Limit), ""),
        (new(@"!?\[([^\]\n]*)\]\([^)\n]*\)", RegexOptions.None, Limit), "$1"),
        (new(@"(\*\*|__|~~)(?=\S)([^\n]+?)(?<=\S)\1", RegexOptions.None, Limit), "$2"),
        (new(@"(?<![\w*])\*(?=\S)([^*\n]+?)(?<=\S)\*(?![\w*])", RegexOptions.None, Limit), "$1"),
        (new(@"`([^`\n]+)`", RegexOptions.None, Limit), "$1"),
    };

    public static string Body(NtfyMessage message)
    {
        var body = message.DisplayBody ?? string.Empty;
        if (!message.IsMarkdown || body.Length > 20_000)
        {
            return body;
        }
        try
        {
            foreach (var (pattern, replacement) in Markdown)
            {
                body = pattern.Replace(body, replacement);
            }
            return body.Trim();
        }
        catch (RegexMatchTimeoutException)
        {
            return message.DisplayBody ?? string.Empty;
        }
    }

    /// <summary>
    /// Text that is safe to put in a toast. Toasts are XML with a 5 KB limit: a control
    /// character (e.g. terminal colours in a log) or a long message lost the whole toast.
    /// </summary>
    public static string ForToast(string? text, int max)
    {
        var clean = new System.Text.StringBuilder();
        foreach (var rune in (text ?? string.Empty).EnumerateRunes())
        {
            // Broken surrogates come out as U+FFFD.
            if (rune.Value is '\n' or '\t' or >= 0x20 && rune.Value is not (0xFFFE or 0xFFFF))
            {
                if (clean.Length + rune.Utf16SequenceLength >= max)
                {
                    clean.Append('…');
                    break;
                }
                clean.Append(rune.ToString());
            }
        }
        return clean.ToString();
    }

    /// <summary>The text on one line, shortened to <paramref name="max"/> characters.</summary>
    public static string OneLine(string text, int max)
    {
        text = text.ReplaceLineEndings(" ").Trim();
        if (text.Length <= max)
        {
            return text;
        }
        var end = char.IsHighSurrogate(text[max - 2]) ? max - 2 : max - 1;
        return text[..end].TrimEnd() + "…";
    }
}
