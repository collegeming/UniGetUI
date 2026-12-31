using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace UniGetUI.Core.Tools;

public enum MarkdownBlockKind
{
    Paragraph,
    Heading,
    ListItem,
    CodeBlock,
    Rule,
    TableRow,
}

/// <summary>One run of styled text inside a Markdown block. <see cref="Url"/> is only set for http(s) links.</summary>
public sealed record MarkdownInline(
    string Text,
    bool Bold = false,
    bool Italic = false,
    bool Code = false,
    bool Strikethrough = false,
    string? Url = null);

/// <summary>A block-level element produced from Markdown.</summary>
public sealed record MarkdownBlock(
    MarkdownBlockKind Kind,
    IReadOnlyList<MarkdownInline> Inlines,
    int Level = 0,
    string Marker = "",
    bool HeaderRow = false,
    int QuoteDepth = 0,
    IReadOnlyList<IReadOnlyList<MarkdownInline>>? Cells = null);

/// <summary>
/// Converts the GitHub-flavored Markdown used by GitHub Release notes into styled text blocks.
/// This is a deliberately small subset that covers what release notes commonly contain: headings,
/// paragraphs, emphasis, inline code and code blocks, lists, quotes, rules, simple tables, links and
/// HTML line breaks. Raw HTML is never emitted and links are limited to absolute http(s) URLs.
/// </summary>
public static partial class MarkdownParser
{
    public const int MaxInputLength = 200_000;
    private const int MaxInlineDepth = 8;

    [GeneratedRegex(@"^:?-+:?$")]
    private static partial Regex TableCellDelimiter();

    public static IReadOnlyList<MarkdownBlock> Parse(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return [];

        string source = markdown.Length > MaxInputLength ? markdown[..MaxInputLength] : markdown;
        source = source.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\t", "    ");
        source = StripHtmlComments(source);
        return ParseBlocks(source.Split('\n'));
    }

    private static List<MarkdownBlock> ParseBlocks(string[] lines)
    {
        var blocks = new List<MarkdownBlock>();
        int i = 0;
        while (i < lines.Length)
        {
            string raw = lines[i];
            string trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                i++;
                continue;
            }

            if (TryFence(trimmed, out char fenceChar, out int fenceLength))
            {
                i++;
                var code = new List<string>();
                while (i < lines.Length && !IsClosingFence(lines[i].Trim(), fenceChar, fenceLength))
                {
                    code.Add(lines[i]);
                    i++;
                }
                if (i < lines.Length)
                    i++;
                blocks.Add(new MarkdownBlock(
                    MarkdownBlockKind.CodeBlock,
                    [new MarkdownInline(string.Join("\n", code), Code: true)]));
                continue;
            }

            if (TryHeading(trimmed, out int headingLevel, out string headingText))
            {
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Heading, ParseInlines(headingText, 0), headingLevel));
                i++;
                continue;
            }

            if (i + 1 < lines.Length
                && lines[i + 1].Trim().Length > 0
                && lines[i + 1].TrimStart().StartsWith('>') is false
                && TrySetext(lines[i + 1].Trim(), out int setextLevel))
            {
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Heading, ParseInlines(trimmed, 0), setextLevel));
                i += 2;
                continue;
            }

            if (IsRule(trimmed))
            {
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Rule, []));
                i++;
                continue;
            }

            if (trimmed.StartsWith('>'))
            {
                var quoted = new List<string>();
                int depth = 0;
                while (i < lines.Length)
                {
                    string text = lines[i].TrimStart();
                    if (!text.StartsWith('>'))
                        break;
                    int level = 0;
                    while (text.Length > 0 && text[0] == '>')
                    {
                        level++;
                        text = text[1..];
                        if (text.StartsWith(' '))
                            text = text[1..];
                    }
                    if (depth == 0)
                        depth = level;
                    quoted.Add(text);
                    i++;
                }
                foreach (var inner in Parse(string.Join("\n", quoted)))
                    blocks.Add(inner with { QuoteDepth = inner.QuoteDepth + Math.Max(1, depth) });
                continue;
            }

            if (TryListItem(raw, out int indent, out string marker, out string content))
            {
                var itemLines = new List<string> { content };
                i++;
                while (i < lines.Length)
                {
                    string next = lines[i];
                    if (next.Trim().Length == 0)
                        break;
                    if (CountIndent(next) < indent + 2)
                        break;
                    string nextTrimmed = next.Trim();
                    if (TryListItem(next, out _, out _, out _)
                        || TryHeading(nextTrimmed, out _, out _)
                        || TryFence(nextTrimmed, out _, out _)
                        || IsRule(nextTrimmed))
                        break;
                    itemLines.Add(nextTrimmed);
                    i++;
                }

                string itemText = string.Join(" ", itemLines);
                if (marker is "-" or "*" or "+")
                {
                    if (itemText.StartsWith("[ ] ", StringComparison.Ordinal))
                    {
                        marker = "☐";
                        itemText = itemText[4..];
                    }
                    else if (itemText.StartsWith("[x] ", StringComparison.OrdinalIgnoreCase)
                             || itemText.StartsWith("[X] ", StringComparison.Ordinal))
                    {
                        marker = "☑";
                        itemText = itemText[4..];
                    }
                    else
                    {
                        marker = "•";
                    }
                }
                int listLevel = Math.Clamp(indent / 2, 0, 6);
                blocks.Add(new MarkdownBlock(
                    MarkdownBlockKind.ListItem,
                    ParseInlines(itemText, 0),
                    listLevel,
                    marker + " "));
                continue;
            }

            if (raw.Contains('|') && i + 1 < lines.Length && IsTableDelimiter(lines[i + 1]))
            {
                var header = SplitTableRow(raw);
                if (header.Count > 0)
                {
                    blocks.Add(new MarkdownBlock(
                        MarkdownBlockKind.TableRow,
                        [],
                        HeaderRow: true,
                        Cells: ParseCells(header)));
                    i += 2;
                    while (i < lines.Length)
                    {
                        string rowLine = lines[i];
                        if (rowLine.Trim().Length == 0 || !rowLine.Contains('|'))
                            break;
                        blocks.Add(new MarkdownBlock(
                            MarkdownBlockKind.TableRow,
                            [],
                            Cells: ParseCells(SplitTableRow(rowLine))));
                        i++;
                    }
                    continue;
                }
            }

            var paragraphLines = new List<string>();
            while (i < lines.Length)
            {
                string current = lines[i];
                if (current.Trim().Length == 0)
                    break;
                if (paragraphLines.Count > 0 && StartsBlock(lines, i))
                    break;
                // Keep trailing spaces: two of them mark a hard line break in Markdown.
                paragraphLines.Add(current);
                i++;
            }
            blocks.Add(new MarkdownBlock(
                MarkdownBlockKind.Paragraph,
                ParseInlines(JoinParagraphLines(paragraphLines), 0)));
        }
        return blocks;
    }

    private static bool StartsBlock(string[] lines, int index)
    {
        string trimmed = lines[index].Trim();
        if (TryFence(trimmed, out _, out _)
            || TryHeading(trimmed, out _, out _)
            || IsRule(trimmed)
            || trimmed.StartsWith('>'))
            return true;
        if (TryListItem(lines[index], out _, out _, out _))
            return true;
        return lines[index].Contains('|')
            && index + 1 < lines.Length
            && IsTableDelimiter(lines[index + 1]);
    }

    private static string JoinParagraphLines(List<string> lines)
    {
        var builder = new StringBuilder();
        bool hardBreak = false;
        foreach (string line in lines)
        {
            bool endsHard = line.EndsWith("  ", StringComparison.Ordinal) || line.EndsWith('\\');
            string piece = endsHard ? line.TrimEnd().TrimEnd('\\').TrimEnd() : line.Trim();
            if (piece.Length == 0)
            {
                hardBreak = true;
                continue;
            }
            if (builder.Length > 0)
                builder.Append(hardBreak ? '\n' : ' ');
            builder.Append(piece);
            hardBreak = endsHard;
        }
        return builder.ToString();
    }

    private static List<MarkdownInline> ParseInlines(string text, int depth)
    {
        var result = new List<MarkdownInline>();
        if (text.Length == 0)
            return result;
        if (depth > MaxInlineDepth)
        {
            result.Add(new MarkdownInline(WebUtility.HtmlDecode(text)));
            return result;
        }

        var plain = new StringBuilder();
        void FlushPlain()
        {
            if (plain.Length == 0)
                return;
            string value = WebUtility.HtmlDecode(plain.ToString());
            if (value.Length > 0)
                result.Add(new MarkdownInline(value));
            plain.Clear();
        }

        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '\\' && i + 1 < text.Length && IsEscapable(text[i + 1]))
            {
                plain.Append(text[i + 1]);
                i += 2;
                continue;
            }

            if (c == '`')
            {
                int ticks = CountRun(text, i, '`');
                int close = FindBacktickClose(text, i + ticks, ticks);
                if (close >= 0)
                {
                    FlushPlain();
                    string code = text[(i + ticks)..close].Replace('\n', ' ');
                    if (code.Length >= 2 && code[0] == ' ' && code[^1] == ' ' && code.Any(ch => ch != ' '))
                        code = code[1..^1];
                    if (code.Length > 0)
                        result.Add(new MarkdownInline(code, Code: true));
                    i = close + ticks;
                    continue;
                }
                plain.Append('`', ticks);
                i += ticks;
                continue;
            }

            if (c == '!' && i + 1 < text.Length && text[i + 1] == '['
                && TryReadLink(text, i + 1, out int imageEnd, out string alt, out string imageUrl))
            {
                if (!string.IsNullOrWhiteSpace(alt))
                {
                    FlushPlain();
                    string imageLabel = StripFormatting(alt);
                    result.Add(IsSafeUrl(imageUrl)
                        ? new MarkdownInline(imageLabel, Url: imageUrl)
                        : new MarkdownInline(imageLabel));
                }
                i = imageEnd;
                continue;
            }

            if (c == '[' && TryReadLink(text, i, out int linkEnd, out string label, out string url))
            {
                FlushPlain();
                var inner = ParseInlines(label, depth + 1);
                if (inner.Count == 0)
                    inner = [new MarkdownInline(StripFormatting(label))];
                bool safe = IsSafeUrl(url);
                foreach (var item in inner)
                    result.Add(safe ? item with { Url = url } : item);
                i = linkEnd;
                continue;
            }

            if (c == '<')
            {
                if (text.AsSpan(i).StartsWith("<!--", StringComparison.Ordinal))
                {
                    int commentEnd = text.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    if (commentEnd >= 0)
                    {
                        i = commentEnd + 3;
                        continue;
                    }
                }
                int end = text.IndexOf('>', i + 1);
                if (end > i + 1)
                {
                    string inside = text[(i + 1)..end].Trim();
                    if (IsAutoLink(inside))
                    {
                        FlushPlain();
                        result.Add(new MarkdownInline(inside, Url: inside));
                        i = end + 1;
                        continue;
                    }
                    if (IsHtmlTag(inside))
                    {
                        FlushPlain();
                        if (IsHtmlBreak(inside))
                            result.Add(new MarkdownInline("\n"));
                        i = end + 1;
                        continue;
                    }
                }
            }

            if (c is '*' or '_' or '~')
            {
                int run = CountRun(text, i, c);
                if (c == '~' && run >= 2)
                {
                    if (TryFindEmphasisClose(text, i + 2, "~~", out int close))
                    {
                        FlushPlain();
                        AppendStyled(result, ParseInlines(text[(i + 2)..close], depth + 1), strike: true);
                        i = close + 2;
                        continue;
                    }
                }
                else if (c is '*' or '_')
                {
                    if (run >= 3 && CanOpenEmphasis(text, i, 3, c)
                        && TryFindEmphasisClose(text, i + 3, new string(c, 3), out int close3))
                    {
                        FlushPlain();
                        AppendStyled(result, ParseInlines(text[(i + 3)..close3], depth + 1), bold: true, italic: true);
                        i = close3 + 3;
                        continue;
                    }
                    if (run >= 2 && CanOpenEmphasis(text, i, 2, c)
                        && TryFindEmphasisClose(text, i + 2, new string(c, 2), out int close2))
                    {
                        FlushPlain();
                        AppendStyled(result, ParseInlines(text[(i + 2)..close2], depth + 1), bold: true);
                        i = close2 + 2;
                        continue;
                    }
                    if (run >= 1 && CanOpenEmphasis(text, i, 1, c)
                        && TryFindEmphasisClose(text, i + 1, c.ToString(), out int close1))
                    {
                        FlushPlain();
                        AppendStyled(result, ParseInlines(text[(i + 1)..close1], depth + 1), italic: true);
                        i = close1 + 1;
                        continue;
                    }
                }
            }

            if ((c is 'h' or 'H' or 'w' or 'W')
                && IsBareUrlBoundary(text, i)
                && TryReadBareUrl(text, i, out int urlEnd, out string bareUrl))
            {
                FlushPlain();
                result.Add(new MarkdownInline(text[i..urlEnd], Url: bareUrl));
                i = urlEnd;
                continue;
            }

            plain.Append(c);
            i++;
        }
        FlushPlain();
        return MergeAdjacent(result);
    }

    private static void AppendStyled(
        List<MarkdownInline> target,
        List<MarkdownInline> items,
        bool bold = false,
        bool italic = false,
        bool strike = false)
    {
        foreach (var item in items)
            target.Add(item with
            {
                Bold = item.Bold || bold,
                Italic = item.Italic || italic,
                Strikethrough = item.Strikethrough || strike,
            });
    }

    private static List<MarkdownInline> MergeAdjacent(List<MarkdownInline> items)
    {
        var merged = new List<MarkdownInline>(items.Count);
        foreach (var item in items)
        {
            if (item.Text.Length == 0)
                continue;
            if (merged.Count > 0
                && merged[^1] is { Url: null } previous
                && item.Url is null
                && previous.Bold == item.Bold
                && previous.Italic == item.Italic
                && previous.Code == item.Code
                && previous.Strikethrough == item.Strikethrough)
            {
                merged[^1] = previous with { Text = previous.Text + item.Text };
            }
            else
            {
                merged.Add(item);
            }
        }
        return merged;
    }

    private static bool TryFindEmphasisClose(string text, int start, string delimiter, out int close)
    {
        close = -1;
        if (start >= text.Length)
            return false;
        char marker = delimiter[0];
        int search = start;
        while (search <= text.Length - delimiter.Length)
        {
            int found = text.IndexOf(delimiter, search, StringComparison.Ordinal);
            if (found < 0)
                return false;
            int backslashes = 0;
            for (int k = found - 1; k >= start && text[k] == '\\'; k--)
                backslashes++;
            if (backslashes % 2 == 1)
            {
                search = found + 1;
                continue;
            }
            if (found == start || char.IsWhiteSpace(text[found - 1]))
            {
                search = found + 1;
                continue;
            }
            int after = found + delimiter.Length;
            if (delimiter.Length == 1
                && ((found > start && text[found - 1] == marker) || (after < text.Length && text[after] == marker)))
            {
                search = found + 1;
                continue;
            }
            if (marker == '_' && after < text.Length && char.IsLetterOrDigit(text[after]))
            {
                search = found + 1;
                continue;
            }
            close = found;
            return true;
        }
        return false;
    }

    private static bool CanOpenEmphasis(string text, int index, int length, char marker)
    {
        int next = index + length;
        if (next >= text.Length || char.IsWhiteSpace(text[next]))
            return false;
        if (marker == '_' && index > 0 && (char.IsLetterOrDigit(text[index - 1]) || text[index - 1] == '_'))
            return false;
        return true;
    }

    private static bool TryReadLink(string text, int start, out int end, out string label, out string url)
    {
        end = start;
        label = "";
        url = "";
        if (start >= text.Length || text[start] != '[')
            return false;

        int depth = 0;
        int close = -1;
        for (int i = start; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\\')
            {
                i++;
                continue;
            }
            if (ch == '[')
                depth++;
            else if (ch == ']')
            {
                depth--;
                if (depth == 0)
                {
                    close = i;
                    break;
                }
            }
        }
        if (close < 0 || close + 1 >= text.Length || text[close + 1] != '(')
            return false;

        int j = close + 2;
        while (j < text.Length && char.IsWhiteSpace(text[j]))
            j++;
        string destination;
        if (j < text.Length && text[j] == '<')
        {
            int gt = text.IndexOf('>', j + 1);
            if (gt < 0)
                return false;
            destination = text[(j + 1)..gt];
            j = gt + 1;
        }
        else
        {
            int parenDepth = 0;
            int begin = j;
            for (; j < text.Length; j++)
            {
                char ch = text[j];
                if (ch == '\\' && j + 1 < text.Length)
                {
                    j++;
                    continue;
                }
                if (ch == '(')
                    parenDepth++;
                else if (ch == ')')
                {
                    if (parenDepth == 0)
                        break;
                    parenDepth--;
                }
                else if (char.IsWhiteSpace(ch))
                    break;
            }
            destination = text[begin..j];
        }

        int k = j;
        while (k < text.Length && char.IsWhiteSpace(text[k]))
            k++;
        if (k < text.Length && text[k] is '"' or '\'' or '(')
        {
            char closing = text[k] == '(' ? ')' : text[k];
            k++;
            while (k < text.Length && text[k] != closing)
            {
                if (text[k] == '\\' && k + 1 < text.Length)
                    k++;
                k++;
            }
            if (k >= text.Length)
                return false;
            k++;
            while (k < text.Length && char.IsWhiteSpace(text[k]))
                k++;
        }
        if (k >= text.Length || text[k] != ')')
            return false;

        label = text[(start + 1)..close];
        url = Unescape(destination.Trim());
        end = k + 1;
        return true;
    }

    private static string Unescape(string text)
    {
        if (!text.Contains('\\'))
            return text;
        var builder = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length && IsEscapable(text[i + 1]))
                i++;
            builder.Append(text[i]);
        }
        return builder.ToString();
    }

    private static string StripFormatting(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (char ch in text)
        {
            if (ch is '*' or '_' or '~' or '`')
                continue;
            builder.Append(ch);
        }
        return WebUtility.HtmlDecode(builder.ToString()).Trim();
    }

    private static bool IsAutoLink(string inside) =>
        (inside.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
         || inside.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        && IsSafeUrl(inside);

    private static bool IsHtmlTag(string inside)
    {
        if (inside.Length == 0 || inside[0] == '!')
            return false;
        int i = inside[0] == '/' ? 1 : 0;
        if (i >= inside.Length || !char.IsLetter(inside[i]))
            return false;
        while (i < inside.Length && (char.IsLetterOrDigit(inside[i]) || inside[i] is '-' or ':'))
            i++;
        return i >= inside.Length || char.IsWhiteSpace(inside[i]) || inside[i] is '/' or '>';
    }

    private static bool IsHtmlBreak(string inside)
    {
        string name = inside.TrimStart('/').Split([' ', '\t', '\n', '/'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?.ToLowerInvariant() ?? "";
        return name is "br" or "p" or "div" or "li" or "ul" or "ol" or "summary" or "details"
            or "tr" or "table" or "blockquote" or "pre" or "hr"
            or "h1" or "h2" or "h3" or "h4" or "h5" or "h6";
    }

    private static bool IsBareUrlBoundary(string text, int index) =>
        index == 0
        || char.IsWhiteSpace(text[index - 1])
        || text[index - 1] is '(' or '[' or '>' or ':' or '：' or '（' or '“';

    private static bool TryReadBareUrl(string text, int start, out int end, out string url)
    {
        end = start;
        url = "";
        bool www = text.AsSpan(start).StartsWith("www.", StringComparison.OrdinalIgnoreCase);
        bool http = text.AsSpan(start).StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || text.AsSpan(start).StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        if (!www && !http)
            return false;
        int i = start;
        while (i < text.Length
               && !char.IsWhiteSpace(text[i])
               && text[i] is not ('<' or '>' or '"' or '\'' or '，' or '。' or '；' or '、' or '）'))
            i++;
        while (i > start
               && text[i - 1] is '.' or ',' or ';' or ':' or '!' or '?' or '，' or '。' or '；' or '：' or '！' or '？')
            i--;
        if (i > start && text[i - 1] == ')')
        {
            int open = 0;
            int closing = 0;
            for (int k = start; k < i; k++)
            {
                if (text[k] == '(')
                    open++;
                else if (text[k] == ')')
                    closing++;
            }
            while (i > start && text[i - 1] == ')' && closing > open)
            {
                i--;
                closing--;
            }
        }
        if (i <= start)
            return false;
        string candidate = text[start..i];
        url = www ? "https://" + candidate : candidate;
        if (!IsSafeUrl(url))
            return false;
        end = i;
        return true;
    }

    public static bool IsSafeUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url)
        && Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && !string.IsNullOrEmpty(uri.Host);

    private static bool IsEscapable(char ch) =>
        ch is '\\' or '`' or '*' or '_' or '{' or '}' or '[' or ']' or '(' or ')' or '#' or '+'
            or '-' or '.' or '!' or '|' or '~' or '>';

    private static string StripHtmlComments(string text)
    {
        int start = text.IndexOf("<!--", StringComparison.Ordinal);
        if (start < 0)
            return text;
        var builder = new StringBuilder(text.Length);
        int position = 0;
        while (start >= 0)
        {
            builder.Append(text, position, start - position);
            int end = text.IndexOf("-->", start + 4, StringComparison.Ordinal);
            if (end < 0)
            {
                position = text.Length;
                break;
            }
            position = end + 3;
            start = text.IndexOf("<!--", position, StringComparison.Ordinal);
        }
        builder.Append(text, position, text.Length - position);
        return builder.ToString();
    }

    private static bool TryFence(string trimmed, out char marker, out int length)
    {
        marker = '\0';
        length = 0;
        if (trimmed.Length < 3)
            return false;
        char first = trimmed[0];
        if (first is not ('`' or '~'))
            return false;
        int count = CountRun(trimmed, 0, first);
        if (count < 3)
            return false;
        if (first == '`' && trimmed[count..].Contains('`'))
            return false;
        marker = first;
        length = count;
        return true;
    }

    private static bool IsClosingFence(string trimmed, char marker, int length)
    {
        int count = CountRun(trimmed, 0, marker);
        return count >= length && string.IsNullOrWhiteSpace(trimmed[count..]);
    }

    private static bool TryHeading(string trimmed, out int level, out string content)
    {
        level = 0;
        content = "";
        int hashes = CountRun(trimmed, 0, '#');
        if (hashes is < 1 or > 6)
            return false;
        if (hashes < trimmed.Length && !char.IsWhiteSpace(trimmed[hashes]))
            return false;
        string rest = trimmed[hashes..].Trim();
        int end = rest.Length;
        while (end > 0 && rest[end - 1] == '#')
            end--;
        if (end < rest.Length && (end == 0 || char.IsWhiteSpace(rest[end - 1])))
            rest = rest[..end].TrimEnd();
        level = hashes;
        content = rest;
        return true;
    }

    private static bool TrySetext(string trimmed, out int level)
    {
        level = 0;
        if (trimmed.Length < 2)
            return false;
        char marker = trimmed[0];
        if (marker is not ('=' or '-'))
            return false;
        for (int i = 1; i < trimmed.Length; i++)
        {
            if (trimmed[i] != marker)
                return false;
        }
        level = marker == '=' ? 1 : 2;
        return true;
    }

    private static bool IsRule(string trimmed)
    {
        if (trimmed.Length < 3)
            return false;
        char marker = '\0';
        int count = 0;
        foreach (char ch in trimmed)
        {
            if (ch == ' ')
                continue;
            if (ch is not ('-' or '*' or '_'))
                return false;
            if (marker == '\0')
                marker = ch;
            else if (ch != marker)
                return false;
            count++;
        }
        return count >= 3;
    }

    private static bool IsTableDelimiter(string line)
    {
        string trimmed = line.Trim();
        if (!trimmed.Contains('|'))
            return false;
        var cells = SplitTableRow(trimmed);
        if (cells.Count == 0)
            return false;
        foreach (string cell in cells)
        {
            string value = cell.Trim();
            if (value.Length > 0 && !TableCellDelimiter().IsMatch(value))
                return false;
        }
        return true;
    }

    private static List<string> SplitTableRow(string line)
    {
        string trimmed = line.Trim();
        if (trimmed.StartsWith('|'))
            trimmed = trimmed[1..];
        if (trimmed.EndsWith('|') && !trimmed.EndsWith("\\|", StringComparison.Ordinal))
            trimmed = trimmed[..^1];
        var cells = new List<string>();
        var current = new StringBuilder();
        for (int i = 0; i < trimmed.Length; i++)
        {
            char ch = trimmed[i];
            if (ch == '\\' && i + 1 < trimmed.Length && trimmed[i + 1] == '|')
            {
                current.Append('|');
                i++;
                continue;
            }
            if (ch == '|')
            {
                cells.Add(current.ToString().Trim());
                current.Clear();
                continue;
            }
            current.Append(ch);
        }
        cells.Add(current.ToString().Trim());
        return cells;
    }

    private static IReadOnlyList<IReadOnlyList<MarkdownInline>> ParseCells(List<string> cells) =>
        cells.Select(cell => (IReadOnlyList<MarkdownInline>)ParseInlines(cell, 0)).ToArray();

    private static bool TryListItem(string line, out int indent, out string marker, out string content)
    {
        indent = 0;
        marker = "";
        content = "";
        while (indent < line.Length && line[indent] == ' ')
            indent++;
        if (indent >= line.Length)
            return false;
        int position = indent;
        if (line[position] is '-' or '*' or '+')
        {
            if (position + 1 >= line.Length || !char.IsWhiteSpace(line[position + 1]))
                return false;
            marker = line[position].ToString();
            position++;
        }
        else if (char.IsAsciiDigit(line[position]))
        {
            int digitsStart = position;
            while (position < line.Length && char.IsAsciiDigit(line[position]) && position - digitsStart < 9)
                position++;
            if (position >= line.Length || line[position] is not ('.' or ')'))
                return false;
            if (position + 1 >= line.Length || !char.IsWhiteSpace(line[position + 1]))
                return false;
            marker = line[digitsStart..(position + 1)];
            position++;
        }
        else
        {
            return false;
        }
        while (position < line.Length && char.IsWhiteSpace(line[position]))
            position++;
        content = line[position..].TrimEnd();
        return true;
    }

    private static int FindBacktickClose(string text, int start, int ticks)
    {
        int i = start;
        while (i < text.Length)
        {
            if (text[i] != '`')
            {
                i++;
                continue;
            }
            int run = CountRun(text, i, '`');
            if (run == ticks)
                return i;
            i += run;
        }
        return -1;
    }

    private static int CountRun(string text, int index, char ch)
    {
        int i = index;
        while (i < text.Length && text[i] == ch)
            i++;
        return i - index;
    }

    private static int CountIndent(string line)
    {
        int i = 0;
        while (i < line.Length && line[i] == ' ')
            i++;
        return i;
    }
}
