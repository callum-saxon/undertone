using System.Text.Json.Nodes;

namespace Undertone.Core;

/// <summary>A "what does that mean" card.</summary>
public sealed record ExplainerCard(string Term, string PlainEnglish, string CompanyLink = "");

/// <summary>
/// Reads explainer cards from a model reply. Claude returns clean JSON; local
/// models sometimes wrap it in prose or code fences, so this is forgiving.
/// </summary>
public static class ExplainerParser
{
    public static List<ExplainerCard> Parse(string reply)
    {
        var json = FirstJson(reply);
        if (json is null) return [];
        JsonArray items;
        if (Json.Get(json, "cards") is JsonArray cards) items = cards;
        else if (json is JsonArray array) items = array;
        else return [];

        var result = new List<ExplainerCard>();
        foreach (var item in items)
        {
            var term = (Json.String(Json.Get(item, "term")) ?? "").Trim();
            var plain = (Json.String(Json.Get(item, "plain_english")) ?? Json.String(Json.Get(item, "explanation")) ?? "").Trim();
            var link = (Json.String(Json.Get(item, "company_link")) ?? "").Trim();
            if (term.Length == 0 || plain.Length == 0) continue;
            result.Add(new ExplainerCard(term, plain, link));
        }
        return result;
    }

    /// <summary>The first JSON object or array found in the text.</summary>
    internal static JsonNode? FirstJson(string text)
    {
        if (Json.Parse(text.Trim()) is { } whole) return whole;
        for (var i = 0; i < text.Length; i++)
        {
            var open = text[i];
            if (open != '{' && open != '[') continue;
            var close = open == '{' ? '}' : ']';
            var depth = 0;
            var inString = false;
            var escaped = false;
            for (var j = i; j < text.Length; j++)
            {
                var c = text[j];
                if (inString)
                {
                    if (escaped) escaped = false;
                    else if (c == '\\') escaped = true;
                    else if (c == '"') inString = false;
                    continue;
                }
                if (c == '"') inString = true;
                else if (c == open) depth++;
                else if (c == close)
                {
                    depth--;
                    if (depth == 0)
                    {
                        if (Json.Parse(text[i..(j + 1)]) is { } value) return value;
                        break;
                    }
                }
            }
        }
        return null;
    }
}

/// <summary>
/// A live answer split into the line to say and the supporting points, so the
/// panel can show the SAY line large while the rest streams in.
/// </summary>
public sealed record AnswerParts(string Say, IReadOnlyList<string> Points, string? Check)
{
    private static readonly string[] Bullets = ["- ", "* ", "• "];

    public static AnswerParts Parse(string text)
    {
        var say = "";
        var points = new List<string>();
        string? check = null;
        var loose = new List<string>();
        foreach (var raw in TextTools.SplitLines(text))
        {
            var line = TextTools.TrimSpaces(raw);
            if (line.Length == 0) continue;
            var upper = line.ToUpperInvariant();
            if (upper.StartsWith("SAY:", StringComparison.Ordinal))
            {
                say = TextTools.TrimSpaces(line[4..]);
            }
            else if (upper.StartsWith("CHECK:", StringComparison.Ordinal))
            {
                check = TextTools.TrimSpaces(line[6..]);
            }
            else if (Bullets.Any(b => line.StartsWith(b, StringComparison.Ordinal)))
            {
                points.Add(TextTools.TrimSpaces(line[2..]));
            }
            else if (say.Length == 0 && points.Count == 0)
            {
                loose.Add(line);
            }
            else if (points.Count > 0)
            {
                points[^1] += " " + line;
            }
            else
            {
                say += " " + line;
            }
        }
        if (say.Length == 0) say = string.Join(" ", loose);
        return new AnswerParts(
            MarkdownText.StripInline(say),
            points.Select(MarkdownText.StripInline).ToList(),
            check is null ? null : MarkdownText.StripInline(check));
    }
}

/// <summary>Simple Markdown, read into blocks for display in the notes window.</summary>
public abstract record MarkdownBlock
{
    public sealed record Heading(int Level, string Text) : MarkdownBlock;
    public sealed record Bullet(string Text, int Indent) : MarkdownBlock;
    public sealed record Task(string Text, bool Done, int Indent) : MarkdownBlock;
    public sealed record Numbered(string Number, string Text) : MarkdownBlock;
    public sealed record Paragraph(string Text) : MarkdownBlock;
    public sealed record Rule : MarkdownBlock;
}

public static class MarkdownText
{
    private static readonly string[] Bullets = ["- ", "* ", "• "];

    public static List<MarkdownBlock> Blocks(string markdown)
    {
        var blocks = new List<MarkdownBlock>();
        var paragraph = new List<string>();
        void Flush()
        {
            if (paragraph.Count == 0) return;
            blocks.Add(new MarkdownBlock.Paragraph(string.Join(" ", paragraph)));
            paragraph.Clear();
        }

        foreach (var raw in TextTools.SplitLines(markdown))
        {
            var indent = raw.TakeWhile(c => c == ' ').Count() / 2;
            var line = TextTools.TrimSpaces(raw);
            if (line.Length == 0) { Flush(); continue; }
            if (line is "---" or "***") { Flush(); blocks.Add(new MarkdownBlock.Rule()); continue; }
            if (line.StartsWith('#'))
            {
                var level = line.TakeWhile(c => c == '#').Count();
                var text = TextTools.TrimSpaces(line[level..]);
                if (level <= 6 && text.Length > 0)
                {
                    Flush();
                    blocks.Add(new MarkdownBlock.Heading(level, text));
                    continue;
                }
            }
            if (TaskItem(line) is { } task)
            {
                Flush();
                blocks.Add(new MarkdownBlock.Task(task.Text, task.Done, indent));
                continue;
            }
            if (Bullets.Any(b => line.StartsWith(b, StringComparison.Ordinal)))
            {
                Flush();
                blocks.Add(new MarkdownBlock.Bullet(line[2..], indent));
                continue;
            }
            var dot = line.IndexOf('.');
            if (dot > 0 && line[..dot].All(char.IsNumber) && line[(dot + 1)..].StartsWith(' '))
            {
                Flush();
                blocks.Add(new MarkdownBlock.Numbered(line[..dot], TextTools.TrimSpaces(line[(dot + 1)..])));
                continue;
            }
            paragraph.Add(line);
        }
        Flush();
        return blocks;
    }

    private static readonly (string Box, bool Done)[] Boxes = [("[ ] ", false), ("[x] ", true), ("[X] ", true)];

    /// <summary>"- [ ] text" or "- [x] text".</summary>
    internal static (string Text, bool Done)? TaskItem(string line)
    {
        foreach (var bullet in new[] { "- ", "* " })
        {
            if (!line.StartsWith(bullet, StringComparison.Ordinal)) continue;
            var rest = line[bullet.Length..];
            foreach (var (box, done) in Boxes)
            {
                if (rest.StartsWith(box, StringComparison.Ordinal)) return (rest[box.Length..], done);
            }
        }
        return null;
    }

    /// <summary>Removes **bold**, __bold__ and `code` marks, for plain display.</summary>
    public static string StripInline(string text) =>
        text.Replace("**", "").Replace("__", "").Replace("`", "");
}

/// <summary>Names for meeting folders and titles.</summary>
public static class MeetingNaming
{
    /// <summary>The first "# Title" line of the notes.</summary>
    public static string? Title(string notesMarkdown)
    {
        foreach (var raw in TextTools.SplitLines(notesMarkdown))
        {
            var line = TextTools.TrimSpaces(raw);
            if (!line.StartsWith("# ", StringComparison.Ordinal)) continue;
            var title = TextTools.TrimSpaces(MarkdownText.StripInline(line[2..]));
            return title.Length == 0 ? null : title;
        }
        return null;
    }

    /// <summary>A safe folder name: "2026-12-16 10.15 Pipeline review".</summary>
    public static string FolderName(DateTimeOffset startedAt, string? title, TimeZoneInfo? timeZone = null)
    {
        var stamp = DateText.FolderStamp(startedAt, timeZone);
        return string.IsNullOrEmpty(title) ? $"{stamp} Meeting" : $"{stamp} {Sanitize(title)}";
    }

    private const string Banned = "/\\:*?\"<>|\n\r\t";

    public static string Sanitize(string text, int maxLength = 60)
    {
        var cleaned = new string(text.Select(c => Banned.Contains(c) ? ' ' : c).ToArray());
        while (cleaned.Contains("  ", StringComparison.Ordinal)) cleaned = cleaned.Replace("  ", " ");
        cleaned = cleaned.Trim(' ', '.');
        if (TextTools.Length(cleaned) > maxLength) cleaned = TextTools.TrimSpaces(TextTools.Prefix(cleaned, maxLength));
        return cleaned.Length == 0 ? "Meeting" : cleaned;
    }
}

/// <summary>
/// Some local models (Qwen, DeepSeek) write their reasoning inside
/// &lt;think&gt;...&lt;/think&gt; before the answer. Only the answer is shown.
/// </summary>
public static class ModelText
{
    public static string Visible(string text)
    {
        var output = text;
        int open;
        while ((open = output.IndexOf("<think>", StringComparison.Ordinal)) >= 0)
        {
            var close = output.IndexOf("</think>", open + 7, StringComparison.Ordinal);
            // Still thinking: hide everything from <think> on.
            output = close >= 0 ? output.Remove(open, close + 8 - open) : output[..open];
        }
        // A stray closing tag (the opening one was in the template).
        var stray = output.IndexOf("</think>", StringComparison.Ordinal);
        if (stray >= 0) output = output[(stray + 8)..];
        return output.Trim();
    }
}
