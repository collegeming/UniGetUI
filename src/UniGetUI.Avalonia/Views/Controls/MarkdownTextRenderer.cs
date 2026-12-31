using Avalonia.Controls.Documents;
using Avalonia.Media;
using UniGetUI.Core.Tools;

namespace UniGetUI.Avalonia.Views.Controls;

/// <summary>
/// Renders <see cref="MarkdownParser"/> blocks into a <see cref="LinkTextBlock"/> so release notes
/// become styled, selectable text with working links instead of raw Markdown source.
/// </summary>
internal static class MarkdownTextRenderer
{
    private const int MaxRenderedCharacters = 120_000;
    private static readonly FontFamily Monospace = new("Consolas,Cascadia Mono,Menlo,monospace");

    public static void Append(
        LinkTextBlock text,
        string? markdown,
        IBrush linkBrush,
        Action<string> openUrl,
        IBrush? mutedBrush = null)
    {
        var blocks = MarkdownParser.Parse(markdown);
        if (blocks.Count == 0)
            return;

        int rendered = 0;
        for (int i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            if (rendered > MaxRenderedCharacters)
            {
                text.StartLine();
                text.AddRun(new Run("…") { Foreground = mutedBrush });
                text.StartLine();
                return;
            }

            var previous = i > 0 ? blocks[i - 1] : null;
            bool tightList = block.Kind == MarkdownBlockKind.ListItem
                && previous is { Kind: MarkdownBlockKind.ListItem }
                && previous.QuoteDepth == block.QuoteDepth;
            bool tightTable = block.Kind == MarkdownBlockKind.TableRow
                && previous is { Kind: MarkdownBlockKind.TableRow };
            if (i > 0 && !tightList && !tightTable)
            {
                text.StartLine();
                text.AddLineBreak();
            }

            if (block.QuoteDepth > 0)
            {
                text.AddRun(new Run(string.Concat(Enumerable.Repeat("│ ", Math.Min(block.QuoteDepth, 4))))
                {
                    Foreground = mutedBrush,
                });
            }

            switch (block.Kind)
            {
                case MarkdownBlockKind.Heading:
                    Count(block.Inlines, ref rendered);
                    AddInlines(
                        text,
                        block.Inlines,
                        linkBrush,
                        openUrl,
                        baseWeight: FontWeight.Bold,
                        baseSize: HeadingSize(block.Level));
                    break;

                case MarkdownBlockKind.Paragraph:
                    Count(block.Inlines, ref rendered);
                    AddInlines(text, block.Inlines, linkBrush, openUrl);
                    break;

                case MarkdownBlockKind.ListItem:
                    text.AddRun(new Run(new string(' ', Math.Min(block.Level, 6) * 2) + block.Marker)
                    {
                        Foreground = mutedBrush,
                    });
                    Count(block.Inlines, ref rendered);
                    AddInlines(text, block.Inlines, linkBrush, openUrl);
                    break;

                case MarkdownBlockKind.CodeBlock:
                    string code = block.Inlines.Count > 0 ? block.Inlines[0].Text : "";
                    string[] lines = code.Split('\n');
                    for (int line = 0; line < lines.Length; line++)
                    {
                        if (line > 0)
                            text.AddLineBreak();
                        rendered += lines[line].Length;
                        if (lines[line].Length > 0)
                        {
                            text.AddRun(new Run("  " + lines[line])
                            {
                                FontFamily = Monospace,
                                Foreground = mutedBrush,
                            });
                        }
                    }
                    break;

                case MarkdownBlockKind.Rule:
                    text.AddRun(new Run("────────────────────") { Foreground = mutedBrush });
                    break;

                case MarkdownBlockKind.TableRow:
                    AddTableRow(text, block, linkBrush, openUrl, mutedBrush, ref rendered);
                    break;
            }
            text.StartLine();
        }
    }

    private static void AddTableRow(
        LinkTextBlock text,
        MarkdownBlock block,
        IBrush linkBrush,
        Action<string> openUrl,
        IBrush? mutedBrush,
        ref int rendered)
    {
        if (block.Cells is null)
            return;
        for (int column = 0; column < block.Cells.Count; column++)
        {
            if (column > 0)
                text.AddRun(new Run("  │  ") { Foreground = mutedBrush });
            Count(block.Cells[column], ref rendered);
            AddInlines(
                text,
                block.Cells[column],
                linkBrush,
                openUrl,
                baseWeight: block.HeaderRow ? FontWeight.SemiBold : null,
                baseBold: block.HeaderRow);
        }
    }

    private static void AddInlines(
        LinkTextBlock text,
        IReadOnlyList<MarkdownInline> inlines,
        IBrush linkBrush,
        Action<string> openUrl,
        FontWeight? baseWeight = null,
        double? baseSize = null,
        bool baseBold = false)
    {
        foreach (var inline in inlines)
        {
            bool bold = inline.Bold || baseBold;
            bool italic = inline.Italic;
            FontWeight? weight = bold ? FontWeight.Bold : baseWeight;
            string[] parts = inline.Text.Split('\n');
            for (int partIndex = 0; partIndex < parts.Length; partIndex++)
            {
                if (partIndex > 0)
                    text.AddLineBreak();
                string part = parts[partIndex];
                if (part.Length == 0)
                    continue;
                if (inline.Url is { } url)
                {
                    text.AddLink(
                        part,
                        url,
                        () => openUrl(url),
                        linkBrush,
                        weight,
                        baseSize,
                        fontStyle: italic ? FontStyle.Italic : null);
                    continue;
                }
                var run = new Run(part);
                if (weight is { } fontWeight)
                    run.FontWeight = fontWeight;
                if (baseSize is { } fontSize)
                    run.FontSize = fontSize;
                if (italic)
                    run.FontStyle = FontStyle.Italic;
                if (inline.Code)
                    run.FontFamily = Monospace;
                if (inline.Strikethrough)
                    run.TextDecorations = TextDecorations.Strikethrough;
                text.AddRun(run);
            }
        }
    }

    private static double HeadingSize(int level) => level switch
    {
        1 => 20,
        2 => 17,
        3 => 15,
        4 => 14.5,
        5 => 13.5,
        _ => 13,
    };

    private static void Count(IReadOnlyList<MarkdownInline> inlines, ref int rendered)
    {
        foreach (var inline in inlines)
            rendered += inline.Text.Length;
    }
}
