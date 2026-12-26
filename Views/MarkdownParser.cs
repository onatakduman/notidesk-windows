using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace NtfyDesktop.Views;

[Flags]
public enum SpanStyle
{
    None = 0,
    Bold = 1,
    Italic = 2,
    Code = 4,
    Strike = 8,
}

/// <summary>A run of text with one style. <c>Link</c> is the raw, unchecked target.</summary>
public readonly record struct MarkdownSpan(string Text, SpanStyle Style, string? Link);

public enum MarkdownBlockKind
{
    Paragraph,
    Heading,
    ListItem,
    Quote,
    Code,
    Rule,
}

/// <summary>
/// One block. <c>Level</c> is the heading level or the list indent; <c>Marker</c> is
/// the bullet, number or check box of a list item.
/// </summary>
public sealed record MarkdownBlock(MarkdownBlockKind Kind, string Text, int Level = 0, string Marker = "");

/// <summary>
/// Splits a message body into blocks and styled runs: what ntfy's Markdown messages use
/// (headings, bullet, numbered and task lists, quotes, code, rules, images as links and
/// inline styles). Tables and HTML stay plain text. No UI types, so it can run anywhere.
/// </summary>
/// <remarks>
/// Message content is untrusted. There are no regular expressions here; the only
/// look-ahead (searching for a closing marker) is paid from a budget, after which the
/// rest of the text is taken literally.
/// </remarks>
public static class MarkdownParser
{
    private const int MaxBlocks = 400;
    private const int MaxDepth = 6;
    private const string Escapable = "\\`*_{}[]()#+-.!~>|<\"'";

    // --- Blocks ---

    public static List<MarkdownBlock> ParseBlocks(string text)
    {
        var blocks = new List<MarkdownBlock>();
        var paragraph = new List<string>();
        var quote = new List<string>();
        List<string>? code = null;
        var fence = "```";

        void Flush()
        {
            if (paragraph.Count > 0)
            {
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Paragraph, string.Join('\n', paragraph)));
                paragraph.Clear();
            }
            if (quote.Count > 0)
            {
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Quote, string.Join('\n', quote)));
                quote.Clear();
            }
        }

        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();

            if (code is not null)
            {
                if (trimmed.StartsWith(fence, StringComparison.Ordinal) && trimmed.Trim(fence[0]).Length == 0)
                {
                    blocks.Add(new MarkdownBlock(MarkdownBlockKind.Code, string.Join('\n', code)));
                    code = null;
                }
                else
                {
                    code.Add(line);
                }
                continue;
            }

            if (blocks.Count >= MaxBlocks)
            {
                // Far more blocks than any real message: keep the rest as one paragraph.
                paragraph.Add(line);
                continue;
            }

            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                // "```code```" on one line is inline code, not a fence.
                var run = CountRun(trimmed, 0);
                if (trimmed.IndexOf(trimmed[0], run) < 0)
                {
                    Flush();
                    fence = trimmed[..run];
                    code = new List<string>();
                    continue;
                }
            }

            if (trimmed.Length == 0)
            {
                Flush();
                continue;
            }

            if (trimmed[0] == '>')
            {
                if (paragraph.Count > 0)
                {
                    Flush();
                }
                quote.Add(trimmed.TrimStart('>', ' '));
                continue;
            }
            if (quote.Count > 0)
            {
                Flush();
            }

            if (ParseLine(trimmed, Indent(line)) is { } block)
            {
                Flush();
                blocks.Add(block);
            }
            else
            {
                paragraph.Add(trimmed);
            }
        }

        if (code is not null)
        {
            blocks.Add(new MarkdownBlock(MarkdownBlockKind.Code, string.Join('\n', code))); // unclosed fence
        }
        Flush();
        return blocks;
    }

    /// <summary>A heading, rule or list item, or null for paragraph text.</summary>
    private static MarkdownBlock? ParseLine(string line, int indent)
    {
        var first = line[0];

        if (first == '#')
        {
            var level = CountRun(line, 0);
            return level <= 6 && level < line.Length && char.IsWhiteSpace(line[level])
                ? new MarkdownBlock(MarkdownBlockKind.Heading, line[level..].Trim().TrimEnd('#').TrimEnd(), level)
                : null;
        }

        if ((first is '-' or '*' or '_') &&
            line.All(c => c == first || c is ' ' or '\t') &&
            line.Count(c => c == first) >= 3)
        {
            return new MarkdownBlock(MarkdownBlockKind.Rule, string.Empty);
        }

        if ((first is '-' or '*' or '+') && line.Length > 1 && char.IsWhiteSpace(line[1]))
        {
            var item = line[2..].TrimStart();
            var marker = "•";
            if (item.Length >= 4 && item[0] == '[' && item[2] == ']' && item[3] == ' ' &&
                (item[1] is ' ' or 'x' or 'X'))
            {
                marker = item[1] == ' ' ? "☐" : "☑";
                item = item[4..].TrimStart();
            }
            return new MarkdownBlock(MarkdownBlockKind.ListItem, item, indent, marker);
        }

        var digits = 0;
        while (digits < line.Length && char.IsAsciiDigit(line[digits]))
        {
            digits++;
        }
        if ((digits is > 0 and <= 9) && digits + 1 < line.Length &&
            (line[digits] is '.' or ')') && char.IsWhiteSpace(line[digits + 1]))
        {
            return new MarkdownBlock(
                MarkdownBlockKind.ListItem, line[(digits + 2)..].TrimStart(), indent, line[..digits] + ".");
        }
        return null;
    }

    /// <summary>List nesting level: two spaces (or a tab) each, at most 6.</summary>
    private static int Indent(string line)
    {
        var width = 0;
        foreach (var c in line)
        {
            if (c == '\t')
            {
                width += 2;
            }
            else if (c == ' ')
            {
                width++;
            }
            else
            {
                break;
            }
        }
        return Math.Min(width / 2, 6);
    }

    private static int CountRun(string text, int start)
    {
        var end = start;
        while (end < text.Length && text[end] == text[start])
        {
            end++;
        }
        return end - start;
    }

    // --- Inline ---

    /// <summary>
    /// Styled runs of a block's text; with <paramref name="markdown"/> off, the plain text
    /// with only its bare web addresses turned into links.
    /// </summary>
    public static List<MarkdownSpan> ParseInline(string text, bool markdown)
    {
        var parser = new InlineParser(markdown);
        parser.Parse(text, SpanStyle.None, null, 0);
        return parser.Spans;
    }

    private sealed class InlineParser
    {
        private readonly bool _markdown;

        /// <summary>Characters the searches for closing markers may still look at.</summary>
        private int _budget = 400_000;

        public InlineParser(bool markdown) => _markdown = markdown;

        public List<MarkdownSpan> Spans { get; } = new();

        public void Parse(string text, SpanStyle style, string? link, int depth)
        {
            var literal = new StringBuilder();

            void Flush()
            {
                if (literal.Length > 0)
                {
                    Spans.Add(new MarkdownSpan(literal.ToString(), style, link));
                    literal.Clear();
                }
            }

            var i = 0;
            while (i < text.Length)
            {
                var c = text[i];

                if (link is null && (c is 'h' or 'H' or 'w' or 'W') && !IsWordBefore(text, i))
                {
                    var length = BareUrlLength(text, i);
                    if (length > 0)
                    {
                        Flush();
                        var address = text.Substring(i, length);
                        Spans.Add(new MarkdownSpan(address, style, c is 'w' or 'W' ? "https://" + address : address));
                        i += length;
                        continue;
                    }
                }

                if (!_markdown || depth > MaxDepth)
                {
                    literal.Append(c);
                    i++;
                    continue;
                }

                if (c == '\\' && i + 1 < text.Length && Escapable.Contains(text[i + 1]))
                {
                    literal.Append(text[i + 1]);
                    i += 2;
                    continue;
                }

                if (c == '`')
                {
                    var run = CountRun(text, i);
                    var close = FindRun(text, i + run, '`', run);
                    if (close >= 0)
                    {
                        Flush();
                        var code = text[(i + run)..close];
                        Spans.Add(new MarkdownSpan(
                            string.IsNullOrWhiteSpace(code) ? code : code.Trim(), style | SpanStyle.Code, link));
                        i = close + run;
                    }
                    else
                    {
                        literal.Append(c, run);
                        i += run;
                    }
                    continue;
                }

                var isImage = c == '!' && i + 1 < text.Length && text[i + 1] == '[';
                if ((c == '[' || isImage) && link is null &&
                    TryLink(text, isImage ? i + 1 : i, out var label, out var url, out var end))
                {
                    Flush();
                    if (isImage)
                    {
                        // Remote images in a body aren't loaded; link to them.
                        Spans.Add(new MarkdownSpan(
                            "🖼 " + (string.IsNullOrWhiteSpace(label) ? url : label.Trim()), style, url));
                    }
                    else
                    {
                        Parse(string.IsNullOrWhiteSpace(label) ? url : label, style, url, depth + 1);
                    }
                    i = end;
                    continue;
                }

                if (c == '<' && link is null)
                {
                    var close = Find(text, i + 1, '>');
                    var inner = close > 0 ? text[(i + 1)..close] : string.Empty;
                    var isMail = inner.Contains('@') && !inner.Contains(':') && !inner.Contains('/');
                    if (inner.Length > 0 && !inner.Any(char.IsWhiteSpace) &&
                        (isMail || inner.Contains("://") ||
                         inner.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)))
                    {
                        Flush();
                        Spans.Add(new MarkdownSpan(inner, style, isMail ? "mailto:" + inner : inner));
                        i = close + 1;
                        continue;
                    }
                }

                if (c is '*' or '_' or '~')
                {
                    var run = CountRun(text, i);
                    var opens = run <= 3 && i + run < text.Length && !char.IsWhiteSpace(text[i + run]) &&
                        (c != '_' || !IsWordBefore(text, i)) &&
                        (c != '~' || run == 2);
                    var close = opens ? FindCloser(text, i + run, c, run) : -1;
                    if (close >= 0)
                    {
                        Flush();
                        var added = c == '~' ? SpanStyle.Strike
                            : run == 1 ? SpanStyle.Italic
                            : run == 2 ? SpanStyle.Bold
                            : SpanStyle.Bold | SpanStyle.Italic;
                        Parse(text[(i + run)..close], style | added, link, depth + 1);
                        i = close + run;
                    }
                    else
                    {
                        literal.Append(c, run);
                        i += run;
                    }
                    continue;
                }

                literal.Append(c);
                i++;
            }
            Flush();
        }

        private int Find(string text, int from, char c)
        {
            if (_budget <= 0)
            {
                return -1;
            }
            var at = text.IndexOf(c, from);
            _budget -= (at < 0 ? text.Length : at) - from + 1;
            return at;
        }

        /// <summary>The next run of exactly <paramref name="length"/> times <paramref name="c"/>.</summary>
        private int FindRun(string text, int from, char c, int length)
        {
            var at = Find(text, from, c);
            while (at >= 0)
            {
                var run = CountRun(text, at);
                if (run == length)
                {
                    return at;
                }
                at = Find(text, at + run, c);
            }
            return -1;
        }

        /// <summary>Where the emphasis opened before <paramref name="from"/> closes, or -1.</summary>
        private int FindCloser(string text, int from, char c, int width)
        {
            var at = Find(text, from, c);
            while (at >= 0)
            {
                var run = CountRun(text, at);
                var after = at + run;
                var fits = width == 1 ? run is 1 or 3 : run >= width;
                if (fits && !char.IsWhiteSpace(text[at - 1]) && text[at - 1] != '\\' &&
                    (c != '_' || after >= text.Length || !char.IsLetterOrDigit(text[after])))
                {
                    // "**bold *both***": the inner marker closes first.
                    return after - width;
                }
                at = Find(text, after, c);
            }
            return -1;
        }

        /// <summary>Parses <c>[label](url "title")</c> starting at the bracket.</summary>
        private bool TryLink(string text, int start, out string label, out string url, out int end)
        {
            label = string.Empty;
            url = string.Empty;
            end = start;

            var close = FindClosing(text, start, '[', ']');
            if (close < 0 || close + 1 >= text.Length || text[close + 1] != '(')
            {
                return false;
            }
            var paren = FindClosing(text, close + 1, '(', ')');
            if (paren < 0)
            {
                return false;
            }

            label = text[(start + 1)..close];
            url = text[(close + 2)..paren].Trim();
            var space = url.IndexOfAny(new[] { ' ', '\t', '\n' });
            if (space > 0)
            {
                url = url[..space]; // drop the title
            }
            url = url.TrimStart('<').TrimEnd('>');
            end = paren + 1;
            return url.Length > 0;
        }

        private int FindClosing(string text, int start, char open, char close)
        {
            var nested = 0;
            for (var i = start; i < text.Length && _budget > 0; i++)
            {
                _budget--;
                if (text[i] == '\\')
                {
                    i++;
                }
                else if (text[i] == open)
                {
                    nested++;
                }
                else if (text[i] == close && --nested == 0)
                {
                    return i;
                }
            }
            return -1;
        }

        private static bool IsWordBefore(string text, int i) => i > 0 && char.IsLetterOrDigit(text[i - 1]);

        /// <summary>Length of the web address starting at <paramref name="start"/>, or 0.</summary>
        private static int BareUrlLength(string text, int start)
        {
            var rest = text.AsSpan(start);
            var prefix =
                rest.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? 8 :
                rest.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? 7 :
                rest.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? 4 : 0;
            if (prefix == 0)
            {
                return 0;
            }

            // Brackets belong to the address only when they are balanced:
            // "(see https://example.com/a_(b))" links "https://example.com/a_(b)".
            var length = prefix;
            var nested = 0;
            while (length < rest.Length)
            {
                var c = rest[length];
                if (char.IsWhiteSpace(c) || char.IsControl(c) ||
                    (c is '<' or '>' or '"' or '`' or '|' or '[' or ']' or '“' or '”'))
                {
                    break;
                }
                if (c == '(')
                {
                    nested++;
                }
                else if (c == ')' && --nested < 0)
                {
                    break;
                }
                length++;
            }
            while (length > prefix &&
                   (rest[length - 1] is '.' or ',' or ';' or ':' or '!' or '?' or '\'' or '*' or '_' or '~'))
            {
                length--;
            }
            return length > prefix ? length : 0;
        }
    }

    // --- Text clean-up ---

    /// <summary>
    /// Normalizes line breaks, drops control characters XAML can't show and cuts the text
    /// after <paramref name="maxLength"/> characters (never inside a surrogate pair).
    /// </summary>
    public static string Clean(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }
        var cut = text.Length > maxLength;
        if (cut)
        {
            text = text[..(char.IsHighSurrogate(text[maxLength - 1]) ? maxLength - 1 : maxLength)];
        }
        var sb = new StringBuilder(text.Length + 1);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\r')
            {
                if (i + 1 >= text.Length || text[i + 1] != '\n')
                {
                    sb.Append('\n');
                }
            }
            else if (c is '\n' or '\t' || !char.IsControl(c))
            {
                sb.Append(c);
            }
        }
        if (cut)
        {
            sb.Append('…');
        }
        return sb.ToString();
    }
}
