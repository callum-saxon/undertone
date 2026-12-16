using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Undertone.Core;

/// <summary>
/// Builds the AI requests for a meeting from your settings, your context
/// files and the transcript so far.
/// </summary>
public sealed class RequestFactory(UndertoneSettings settings, ContextLibrary library)
{
    public UndertoneSettings Settings { get; } = settings;
    public UserProfile Profile { get; } = new(settings);
    public ContextLibrary Library { get; } = library;

    /// <summary>How many characters of context to send.</summary>
    private int ContextBudget => Settings.Provider switch
    {
        AIProvider.Claude => Settings.ClaudeContextCharacters,
        AIProvider.BuiltIn => Settings.BuiltInContextCharacters,
        _ => Settings.LocalContextCharacters,
    };

    private bool IsClaude => Settings.Provider == AIProvider.Claude;

    /// <summary>How much of past meetings to add to an answer (it is not cached, so kept small for local models).</summary>
    private int JournalBudget => IsClaude ? 20_000 : 4_000;

    /// <summary>
    /// True when the whole library is sent on every call, so the prompt is
    /// identical each time and can be cached (and pre-warmed).
    /// </summary>
    public bool SendsWholeLibrary => Library.TotalCharacters <= ContextBudget;

    private string? Context(string query) =>
        Library.IsEmpty ? null : Prompts.ContextBlock(Library.Text(query, ContextBudget), Profile);

    private string? Effort(string value) => IsClaude ? value : null;

    private string? Earlier(string query)
    {
        var text = Library.JournalText(query, JournalBudget);
        return text.Length == 0 ? null : text;
    }

    public ChatRequest Answer(IReadOnlyList<Segment> recent, string? question)
    {
        var transcript = TranscriptFormatter.Lines(recent);
        var query = (question ?? "") + " " + TranscriptFormatter.Lines(recent.Skip(Math.Max(0, recent.Count - 4)));
        return new ChatRequest
        {
            Model = Settings.ModelFor(Route.Answer),
            Instructions = Prompts.AnswerInstructions(Profile),
            Context = Context(query),
            User = Prompts.AnswerUser(transcript, question, Profile, Earlier(query)),
            // A local model can run on; the reply only needs a few lines.
            MaxTokens = IsClaude ? 2_000 : 400,
            Effort = Effort(Settings.AnswerEffort),
            FastMode = IsClaude && Settings.FastAnswers,
        };
    }

    /// <summary>
    /// The same request as Answer, minus the transcript, used to fill the
    /// prompt cache (Claude's, or a local model's) when the meeting starts.
    /// </summary>
    public ChatRequest? AnswerPrewarm() =>
        SendsWholeLibrary && !Library.IsEmpty ? Answer([], null) : null;

    public ChatRequest Explain(IReadOnlyList<Segment> earlier, IReadOnlyList<Segment> newSegments, IEnumerable<string> alreadyExplained)
    {
        var newText = TranscriptFormatter.Lines(newSegments);
        return new ChatRequest
        {
            Model = Settings.ModelFor(Route.Explain),
            Instructions = Prompts.ExplainInstructions(Profile),
            Context = Context(newText),
            User = Prompts.ExplainUser(TextTools.KeepEnd(TranscriptFormatter.Lines(earlier), 1_500), newText, alreadyExplained),
            MaxTokens = IsClaude ? 2_000 : 800,
            Effort = Effort("low"),
            RefusalFallback = true,
            JsonSchema = Prompts.ExplainSchema(),
        };
    }

    public ChatRequest Notes(Transcript transcript, DateTimeOffset startedAt, MeetingMode mode, TimeZoneInfo? timeZone = null)
    {
        var lines = TranscriptFormatter.Lines(TranscriptFormatter.Merged(transcript.Segments));
        if (Settings.Provider == AIProvider.BuiltIn)
        {
            // Undertone's own model reads about 32,000 tokens: keep the end of very long meetings.
            lines = TextTools.KeepEnd(lines, 64_000);
        }
        else if (Settings.Provider == AIProvider.Local)
        {
            // Small local models: keep the end of very long meetings.
            lines = TextTools.KeepEnd(lines, Math.Max(20_000, Settings.LocalContextCharacters * 2));
        }
        return new ChatRequest
        {
            Model = Settings.ModelFor(Route.Notes),
            Instructions = Prompts.NotesInstructions(Profile),
            Context = Context(lines),
            User = Prompts.NotesUser(lines, startedAt, transcript.Duration, mode, timeZone),
            MaxTokens = IsClaude ? 16_000 : 4_000,
            Effort = Effort(Settings.NotesEffort),
        };
    }
}

/// <summary>
/// Decides when to look for new words to explain: every MinInterval
/// seconds, and only when enough new speech has arrived.
/// </summary>
public sealed class ExplainScheduler(double minInterval = 20, int minNewWords = 25)
{
    public double MinInterval { get; } = minInterval;
    public int MinNewWords { get; } = minNewWords;
    public double LastRun { get; private set; } = double.MinValue;
    /// <summary>Segments starting before this time have been looked at already.</summary>
    public double CoveredUntil { get; private set; } = -1;

    public List<Segment> NewSegments(Transcript transcript) =>
        transcript.Segments.Where(s => s.Start > CoveredUntil).ToList();

    public bool ShouldRun(double now, Transcript transcript) =>
        now - LastRun >= MinInterval && NewSegments(transcript).Sum(s => s.WordCount) >= MinNewWords;

    public void MarkRun(double now, IReadOnlyList<Segment> covering)
    {
        LastRun = now;
        if (covering.Count > 0) CoveredUntil = Math.Max(CoveredUntil, covering.Max(s => s.Start));
    }
}

/// <summary>Decides whether a finished phrase should get an automatic answer.</summary>
public sealed class AutoAnswerPolicy(double cooldown = 20, double threshold = 0.6)
{
    private readonly HashSet<string> answered = [];

    public double Cooldown { get; } = cooldown;
    public double Threshold { get; } = threshold;
    public double LastAnswered { get; private set; } = double.MinValue;

    public bool ShouldAnswer(Segment segment, QuestionDetector detector, double now)
    {
        if (!segment.Speaker.IsOtherPeople()) return false;
        if (now - LastAnswered < Cooldown) return false;
        var key = string.Join(" ", TextTools.Words(segment.Text));
        if (answered.Contains(key)) return false;
        var score = detector.Score(segment.Text) + (detector.AddressesUser(segment.Text) ? 0.1 : 0);
        if (score < Threshold) return false;
        answered.Add(key);
        LastAnswered = now;
        return true;
    }

    /// <summary>Call when an answer was asked for by hand, so an automatic one does not follow straight after.</summary>
    public void NoteManualAnswer(double now) => LastAnswered = now;
}

/// <summary>A card saved with the meeting.</summary>
public sealed record SavedCard(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("body")] string Body,
    // Seconds from the start of the meeting.
    [property: JsonPropertyName("at")] double At);

/// <summary>Everything saved about one meeting (meeting.json), in the same shape as the Mac app's.</summary>
public sealed record MeetingRecord
{
    [JsonPropertyName("id")] public Guid Id { get; init; } = Guid.NewGuid();
    [JsonPropertyName("title")] public string Title { get; init; } = "Meeting";
    [JsonPropertyName("startedAt"), JsonConverter(typeof(IsoDateConverter))] public DateTimeOffset StartedAt { get; init; }
    [JsonPropertyName("endedAt"), JsonConverter(typeof(OptionalIsoDateConverter))] public DateTimeOffset? EndedAt { get; init; }
    [JsonPropertyName("mode")] public MeetingMode Mode { get; init; }
    [JsonPropertyName("segments")] public IReadOnlyList<Segment> Segments { get; init; } = [];
    [JsonPropertyName("cards")] public IReadOnlyList<SavedCard> Cards { get; init; } = [];
    [JsonPropertyName("notesModel")] public string? NotesModel { get; init; }

    [JsonIgnore]
    public double Duration => EndedAt is { } end
        ? (end - StartedAt).TotalSeconds
        : Segments.Count > 0 ? Segments[^1].End : 0;

    private static readonly JsonSerializerOptions Options = new(Json.Indented)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static MeetingRecord? Decode(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<MeetingRecord>(json, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public string Encode() => JsonSerializer.Serialize(this, Options);
}

/// <summary>Dates as "2026-12-16T10:15:00Z", the ISO 8601 form the Mac app reads and writes.</summary>
public sealed class IsoDateConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        DateTimeOffset.Parse(reader.GetString() ?? "", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
}

/// <summary>The same, for a date that may be missing.</summary>
public sealed class OptionalIsoDateConverter : JsonConverter<DateTimeOffset?>
{
    private static readonly IsoDateConverter Inner = new();

    public override DateTimeOffset? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.Null ? null : Inner.Read(ref reader, typeof(DateTimeOffset), options);

    public override void Write(Utf8JsonWriter writer, DateTimeOffset? value, JsonSerializerOptions options)
    {
        if (value is { } date) Inner.Write(writer, date, options);
        else writer.WriteNullValue();
    }
}
