using System;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using NtfyDesktop.Services;

namespace NtfyDesktop.Views;

/// <summary>
/// Shows a message body in a RichTextBlock: Markdown (see <see cref="MarkdownParser"/>)
/// or plain text, with web addresses clickable in both. One RichTextBlock per message,
/// so the user can select across paragraphs. Never throws.
/// </summary>
public static class MarkdownRenderer
{
    /// <summary>Longer bodies are cut on the card ("Copy message" still copies everything).</summary>
    private const int MaxLength = 20_000;

    /// <param name="secondary">Brush for list markers, quotes and rules; null keeps the text colour.</param>
    public static void Render(RichTextBlock target, string? body, bool markdown, Brush? secondary)
    {
        try
        {
            target.Blocks.Clear();
            var text = MarkdownParser.Clean(body, MaxLength);
            if (markdown)
            {
                foreach (var block in MarkdownParser.ParseBlocks(text))
                {
                    target.Blocks.Add(ToParagraph(block, first: target.Blocks.Count == 0, secondary));
                }
            }
            else
            {
                var paragraph = new Paragraph();
                AddInline(paragraph, text, markdown: false);
                target.Blocks.Add(paragraph);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Rendering a message body failed", ex);
            RenderAsIs(target, body);
        }
    }

    private static void RenderAsIs(RichTextBlock target, string? body)
    {
        try
        {
            target.Blocks.Clear();
            var paragraph = new Paragraph();
            paragraph.Inlines.Add(new Run { Text = body ?? string.Empty });
            target.Blocks.Add(paragraph);
        }
        catch (Exception ex)
        {
            Log.Error("Showing a message body as plain text failed", ex);
        }
    }

    private static Paragraph ToParagraph(MarkdownBlock block, bool first, Brush? secondary)
    {
        var paragraph = new Paragraph();
        double left = 0;
        double top = 8;

        switch (block.Kind)
        {
            case MarkdownBlockKind.Heading:
                paragraph.FontSize = block.Level switch { 1 => 20, 2 => 17, _ => 15 };
                paragraph.FontWeight = FontWeights.SemiBold;
                AddInline(paragraph, block.Text, markdown: true);
                break;

            case MarkdownBlockKind.ListItem:
                top = 3;
                left = 4 + block.Level * 18;
                paragraph.Inlines.Add(Colored(new Run { Text = block.Marker + "  " }, secondary));
                AddInline(paragraph, block.Text, markdown: true);
                break;

            case MarkdownBlockKind.Quote:
                left = 14;
                Colored(paragraph, secondary);
                AddInline(paragraph, block.Text, markdown: true);
                break;

            case MarkdownBlockKind.Code:
                left = 14;
                paragraph.FontFamily = new FontFamily(CodeFont);
                paragraph.FontSize = 13;
                AddText(paragraph, block.Text, _ => { });
                break;

            case MarkdownBlockKind.Rule:
                paragraph.Inlines.Add(Colored(new Run { Text = new string('─', 24) }, secondary));
                break;

            default:
                AddInline(paragraph, block.Text, markdown: true);
                break;
        }

        paragraph.Margin = new Thickness(left, first ? 0 : top, 0, 0);
        return paragraph;
    }

    private const string CodeFont = "Consolas";

    private static T Colored<T>(T element, Brush? brush)
        where T : TextElement
    {
        if (brush is not null)
        {
            element.Foreground = brush;
        }
        return element;
    }

    private static void AddInline(Paragraph paragraph, string text, bool markdown)
    {
        foreach (var span in MarkdownParser.ParseInline(text, markdown))
        {
            // Only web and mail links are clickable; anything else stays text.
            if (span.Link is not null && UrlLauncher.ToSafeUri(span.Link) is { } uri)
            {
                var url = uri.AbsoluteUri;
                var link = new Hyperlink();
                link.Click += (_, _) => UrlLauncher.Open(url);
                AddText(link.Inlines, span.Text, run => ApplyStyle(run, span.Style));
                paragraph.Inlines.Add(link);
            }
            else
            {
                AddText(paragraph, span.Text, run => ApplyStyle(run, span.Style));
            }
        }
    }

    private static void ApplyStyle(Run run, SpanStyle style)
    {
        if (style.HasFlag(SpanStyle.Bold))
        {
            run.FontWeight = FontWeights.SemiBold;
        }
        if (style.HasFlag(SpanStyle.Italic))
        {
            run.FontStyle = Windows.UI.Text.FontStyle.Italic;
        }
        if (style.HasFlag(SpanStyle.Strike))
        {
            run.TextDecorations = Windows.UI.Text.TextDecorations.Strikethrough;
        }
        if (style.HasFlag(SpanStyle.Code))
        {
            run.FontFamily = new FontFamily(CodeFont);
        }
    }

    private static void AddText(Paragraph paragraph, string text, Action<Run> style) =>
        AddText(paragraph.Inlines, text, style);

    private static void AddText(InlineCollection target, string text, Action<Run> style)
    {
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0)
            {
                target.Add(new LineBreak());
            }
            if (lines[i].Length > 0)
            {
                var run = new Run { Text = lines[i] };
                style(run);
                target.Add(run);
            }
        }
    }
}
