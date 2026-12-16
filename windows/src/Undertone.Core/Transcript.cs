using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace Undertone.Core;

/// <summary>
/// Who is speaking. Online meetings get two channels: your microphone ("Me")
/// and the computer's audio ("Them"). In-person meetings have one microphone
/// that hears everyone ("Room").
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<Speaker>))]
public enum Speaker
{
    [JsonStringEnumMemberName("me")] Me,
    [JsonStringEnumMemberName("them")] Them,
    [JsonStringEnumMemberName("room")] Room,
}

public static class SpeakerExtensions
{
    public static string Label(this Speaker speaker) => speaker switch
    {
        Speaker.Me => "Me",
        Speaker.Them => "Them",
        _ => "Room",
    };

    /// <summary>The name used in saved files and the parity tests: "me", "them", "room".</summary>
    public static string RawValue(this Speaker speaker) => speaker.Label().ToLowerInvariant();

    /// <summary>
    /// True when this speaker is someone other than the app's user.
    /// "Room" counts, because in person the microphone hears other people too.
    /// </summary>
    public static bool IsOtherPeople(this Speaker speaker) => speaker != Speaker.Me;
}

/// <summary>One finished phrase of speech.</summary>
public sealed record Segment
{
    public Segment(Speaker speaker, double start, double end, string text, Guid? id = null)
    {
        Id = id ?? Guid.NewGuid();
        Speaker = speaker;
        Start = start;
        End = Math.Max(end, start);
        Text = text;
    }

    // For reading meeting.json (written by either app).
    [JsonConstructor]
    private Segment(Guid id, Speaker speaker, double start, double end, string text) : this(speaker, start, end, text, id)
    {
    }

    [JsonPropertyName("id")] public Guid Id { get; init; }
    [JsonPropertyName("speaker")] public Speaker Speaker { get; init; }
    /// <summary>Seconds from the start of the meeting.</summary>
    [JsonPropertyName("start")] public double Start { get; init; }
    [JsonPropertyName("end")] public double End { get; init; }
    [JsonPropertyName("text")] public string Text { get; init; }
    /// <summary>
    /// Which voice spoke, when voices are told apart: 1, 2, 3… within the
    /// speaker's channel ("Them" on a call, "Room" in person). Missing otherwise.
    /// </summary>
    [JsonPropertyName("voice"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Voice { get; init; }

    [JsonIgnore] public int WordCount => TextTools.Words(Text).Count;

    /// <summary>True when the two came from the same person, as far as the app can tell.</summary>
    public bool SameVoiceAs(Segment other) => Speaker == other.Speaker && Voice == other.Voice;
}

/// <summary>The running transcript of one meeting, kept in time order.</summary>
public sealed class Transcript
{
    private readonly List<Segment> segments;

    public Transcript(IEnumerable<Segment>? segments = null)
    {
        this.segments = (segments ?? []).OrderBy(s => s.Start).ToList();
    }

    public IReadOnlyList<Segment> Segments => segments;

    /// <summary>
    /// Adds a segment in time order. Two channels finish phrases at slightly
    /// different times, so a new segment is not always the latest one.
    /// </summary>
    public void Append(Segment segment)
    {
        var trimmed = segment.Text.Trim();
        if (trimmed.Length == 0) return;
        var s = segment with { Text = trimmed };
        if (segments.Count > 0 && segments[^1].Start > s.Start)
        {
            var index = segments.FindIndex(x => x.Start > s.Start);
            segments.Insert(index < 0 ? segments.Count : index, s);
        }
        else
        {
            segments.Add(s);
        }
    }

    /// <summary>
    /// Removes segments, for example a phrase the microphone heard from the
    /// speakers (an echo of what the other people said).
    /// </summary>
    public void RemoveAll(Predicate<Segment> shouldRemove) => segments.RemoveAll(shouldRemove);

    /// <summary>Changes segments in place, for example to label whose voice each one is. Times must not change.</summary>
    public void Update(Func<Segment, Segment> change)
    {
        for (var i = 0; i < segments.Count; i++) segments[i] = change(segments[i]);
    }

    public bool IsEmpty => segments.Count == 0;
    public int WordCount => segments.Sum(s => s.WordCount);
    public double Duration => segments.Count > 0 ? segments[^1].End : 0;

    /// <summary>Segments that end within the last <paramref name="seconds"/> before <paramref name="now"/>.</summary>
    public List<Segment> Tail(double seconds, double now) => segments.Where(s => s.End >= now - seconds).ToList();

    /// <summary>Segments that started at or after <paramref name="time"/>.</summary>
    public List<Segment> Since(double time) => segments.Where(s => s.Start >= time).ToList();

    /// <summary>The last <paramref name="count"/> segments.</summary>
    public List<Segment> Last(int count) => segments.Skip(Math.Max(0, segments.Count - count)).ToList();
}

/// <summary>Turns segments into text for people (Markdown) and for the model (plain lines).</summary>
public static class TranscriptFormatter
{
    /// <summary>"4:05" or "1:02:03".</summary>
    public static string Clock(double seconds)
    {
        var total = Math.Max(0, (long)Math.Floor(seconds));
        var h = total / 3600;
        var m = total % 3600 / 60;
        var s = total % 60;
        return h > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{h}:{m:00}:{s:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{m}:{s:00}");
    }

    /// <summary>One line per segment, for prompts: "[4:05] Them: text".</summary>
    public static string Lines(IEnumerable<Segment> segments, SpeakerNames? names = null)
    {
        names ??= new SpeakerNames();
        return string.Join("\n", segments.Select(s => $"[{Clock(s.Start)}] {names.Name(s)}: {s.Text}"));
    }

    /// <summary>
    /// A readable Markdown transcript. Back-to-back phrases from the same
    /// speaker are joined into one paragraph.
    /// </summary>
    public static string Markdown(string title, DateTimeOffset startedAt, double duration, IEnumerable<Segment> segments,
        SpeakerNames? names = null, TimeZoneInfo? timeZone = null)
    {
        names ??= new SpeakerNames();
        var list = segments.ToList();
        var output = new StringBuilder();
        output.Append($"# {title}\n\n");
        output.Append($"{DateText.Long(startedAt, timeZone)} · {Clock(duration)}\n\n");
        if (list.Count == 0)
        {
            output.Append("_No speech was transcribed._\n");
            return output.ToString();
        }
        foreach (var group in Merged(list))
        {
            output.Append($"**{names.Name(group)}** [{Clock(group.Start)}]  \n{group.Text}\n\n");
        }
        return output.ToString();
    }

    /// <summary>
    /// Joins consecutive segments from the same speaker when the gap between
    /// them is under <paramref name="maxGap"/> seconds.
    /// </summary>
    public static List<Segment> Merged(IEnumerable<Segment> segments, double maxGap = 4)
    {
        var result = new List<Segment>();
        foreach (var s in segments)
        {
            if (result.Count > 0 && result[^1].SameVoiceAs(s) && s.Start - result[^1].End <= maxGap)
            {
                var last = result[^1];
                result[^1] = last with { Text = last.Text + " " + s.Text, End = Math.Max(last.End, s.End) };
            }
            else
            {
                result.Add(s);
            }
        }
        return result;
    }
}

/// <summary>Display names for the speakers, e.g. "Alex" instead of "Me".</summary>
public sealed record SpeakerNames
{
    public SpeakerNames(string me = "Me", string them = "Them", string room = "Room")
    {
        Me = me.Length == 0 ? "Me" : me;
        Them = them.Length == 0 ? "Them" : them;
        Room = room.Length == 0 ? "Room" : room;
    }

    public string Me { get; }
    public string Them { get; }
    public string Room { get; }

    public string Name(Speaker speaker) => speaker switch
    {
        Speaker.Me => Me,
        Speaker.Them => Them,
        _ => Room,
    };

    /// <summary>"Speaker 2" when the voice is known, otherwise the channel's name.</summary>
    public string Name(Segment segment) =>
        segment.Voice is { } voice && segment.Speaker != Speaker.Me ? $"Speaker {voice}" : Name(segment.Speaker);
}

/// <summary>
/// Without headphones, your microphone also hears the other people through
/// the speakers, so the same words show up twice: once as "Them" and once as
/// "Me". This spots the copy on the "Me" side so it can be dropped.
/// </summary>
public static class EchoFilter
{
    /// <summary>
    /// True when <paramref name="mine"/> looks like a copy of something said on
    /// the other channel within <paramref name="window"/> seconds.
    /// </summary>
    public static bool IsLikelyEcho(Segment mine, IEnumerable<Segment> others, double window = 6)
    {
        var mineWords = TextTools.Words(mine.Text);
        if (mineWords.Count < 3) return false;
        var mineSet = mineWords.ToHashSet();
        foreach (var other in others)
        {
            if (other.Speaker == mine.Speaker) continue;
            if (!(other.End >= mine.Start - window && other.Start <= mine.End + window)) continue;
            var otherSet = TextTools.Words(other.Text).ToHashSet();
            if (otherSet.Count == 0) continue;
            var shared = mineSet.Count(otherSet.Contains);
            var containment = (double)shared / Math.Min(mineSet.Count, otherSet.Count);
            var union = mineSet.Union(otherSet).Count();
            var jaccard = (double)shared / union;
            if (jaccard >= 0.6 || (containment >= 0.8 && shared >= 3)) return true;
        }
        return false;
    }
}

/// <summary>Small text helpers shared by the rest of the core.</summary>
public static class TextTools
{
    /// <summary>Lowercased words made of letters and digits. "In-silico" gives ["in", "silico"].</summary>
    public static List<string> Words(string text)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        foreach (var rune in text.ToLowerInvariant().EnumerateRunes())
        {
            if (IsAlphanumeric(rune))
            {
                current.Append(rune.ToString());
            }
            else if (current.Length > 0)
            {
                words.Add(current.ToString());
                current.Clear();
            }
        }
        if (current.Length > 0) words.Add(current.ToString());
        return words;
    }

    /// <summary>Letters, marks and numbers, like Swift's CharacterSet.alphanumerics.</summary>
    public static bool IsAlphanumeric(Rune rune) => Rune.GetUnicodeCategory(rune) switch
    {
        UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
            or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
            or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark
            or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber => true,
        _ => false,
    };

    /// <summary>True for letters only (Swift's CharacterSet.letters: letters and marks).</summary>
    public static bool IsLetter(Rune rune) => Rune.GetUnicodeCategory(rune) switch
    {
        UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
            or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
            or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark => true,
        _ => false,
    };

    /// <summary>The number of characters as a person counts them (Swift's String.count).</summary>
    public static int Length(string text) => IsAscii(text) ? text.Length : new StringInfo(text).LengthInTextElements;

    /// <summary>The first <paramref name="count"/> characters, as a person counts them.</summary>
    public static string Prefix(string text, int count)
    {
        if (count <= 0) return "";
        if (IsAscii(text)) return text.Length <= count ? text : text[..count];
        var info = new StringInfo(text);
        return info.LengthInTextElements <= count ? text : info.SubstringByTextElements(0, count);
    }

    /// <summary>The last <paramref name="count"/> characters, as a person counts them.</summary>
    public static string Suffix(string text, int count)
    {
        if (count <= 0) return "";
        if (IsAscii(text)) return text.Length <= count ? text : text[^count..];
        var info = new StringInfo(text);
        var total = info.LengthInTextElements;
        return total <= count ? text : info.SubstringByTextElements(total - count);
    }

    /// <summary>Cuts text to at most <paramref name="limit"/> characters, at a word break where possible.</summary>
    public static string Clip(string text, int limit)
    {
        if (Length(text) <= limit) return text;
        var cut = Prefix(text, limit);
        var space = cut.LastIndexOf(' ');
        return space >= 0 ? cut[..space] + "…" : cut + "…";
    }

    /// <summary>Keeps only the last <paramref name="limit"/> characters, starting at a line break where possible.</summary>
    public static string KeepEnd(string text, int limit)
    {
        if (Length(text) <= limit) return text;
        var tail = Suffix(text, limit);
        var newline = tail.IndexOf('\n');
        return newline >= 0 ? tail[(newline + 1)..] : tail;
    }

    /// <summary>Trims spaces and tabs only (Swift's .whitespaces), not line breaks.</summary>
    public static string TrimSpaces(string text) => text.Trim(SpaceCharacters);

    private static readonly char[] SpaceCharacters =
    [
        ' ', '\t', '\u00A0', '\u1680', '\u2000', '\u2001', '\u2002', '\u2003', '\u2004', '\u2005', '\u2006',
        '\u2007', '\u2008', '\u2009', '\u200A', '\u202F', '\u205F', '\u3000',
    ];

    /// <summary>Splits on every kind of line break, one piece per break (Swift's components(separatedBy: .newlines)).</summary>
    public static string[] SplitLines(string text) => text.Split(NewlineCharacters);

    private static readonly char[] NewlineCharacters = ['\n', '\r', '\u000B', '\u000C', '\u0085', '\u2028', '\u2029'];

    private static bool IsAscii(string text)
    {
        foreach (var ch in text)
        {
            if (ch > 0x7F) return false;
        }
        return true;
    }
}

/// <summary>Date text used in files and headings.</summary>
public static class DateText
{
    private static readonly CultureInfo British = CultureInfo.GetCultureInfo("en-GB");

    private static DateTimeOffset InZone(DateTimeOffset date, TimeZoneInfo? timeZone) =>
        TimeZoneInfo.ConvertTime(date, timeZone ?? TimeZoneInfo.Local);

    /// <summary>"Wednesday 16 December 2026, 10:15".</summary>
    public static string Long(DateTimeOffset date, TimeZoneInfo? timeZone = null) =>
        InZone(date, timeZone).ToString("dddd d MMMM yyyy, HH:mm", British);

    /// <summary>"2026-12-16 10.15", safe in a folder name.</summary>
    public static string FolderStamp(DateTimeOffset date, TimeZoneInfo? timeZone = null) =>
        InZone(date, timeZone).ToString("yyyy-MM-dd HH.mm", CultureInfo.InvariantCulture);
}
