using System.Text.Json;
using System.Text.Json.Nodes;
using Undertone.Core;

namespace Undertone.Tests;

/// <summary>
/// Checks that the C# core produces exactly what the Mac app's Swift core
/// produces for the same inputs. The expected values are in shared/parity,
/// written by mac/Tests/UndertoneCoreTests/ParityTests.swift. The cases
/// here are built from the same inputs, with the same names.
/// </summary>
public class ParityTests
{
    [Fact] public void Prompts() => Check("prompts", ParityCases.Prompts());
    [Fact] public void Requests() => Check("requests", ParityCases.Requests());
    [Fact] public void Glossary() => Check("glossary", ParityCases.Glossary());
    [Fact] public void Transcript() => Check("transcript", ParityCases.Transcript());
    [Fact] public void Questions() => Check("questions", ParityCases.Questions());
    [Fact] public void Parsing() => Check("parsing", ParityCases.Parsing());
    [Fact] public void Streaming() => Check("streaming", ParityCases.Streaming());
    [Fact] public void Logic() => Check("logic", ParityCases.Logic());
    [Fact] public void Context() => Check("context", ParityCases.Context(RepoPaths.Root));
    [Fact] public void Voices() => Check("voices", ParityCases.Voices());

    private static void Check(string name, Dictionary<string, JsonNode?> cases)
    {
        var file = Path.Combine(RepoPaths.Root, "shared", "parity", name + ".json");
        var expected = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        var missing = expected.Select(p => p.Key).Except(cases.Keys).ToList();
        var extra = cases.Keys.Except(expected.Select(p => p.Key)).ToList();
        Assert.True(missing.Count == 0 && extra.Count == 0,
            $"{name}: case names differ. Missing here: {string.Join(", ", missing)}. Not in the Swift file: {string.Join(", ", extra)}");
        var failures = new List<string>();
        foreach (var (key, value) in cases.OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            if (!JsonSame(expected[key], value))
            {
                failures.Add($"{key}\n  Swift: {Show(expected[key])}\n  C#:    {Show(value)}");
            }
        }
        Assert.True(failures.Count == 0, $"{name}: {failures.Count} case(s) differ from the Mac app:\n" + string.Join("\n", failures));
    }

    private static double Number(JsonValue v) =>
        double.Parse(v.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);

    private static string Show(JsonNode? node)
    {
        var text = node?.ToJsonString(Json.Compact) ?? "null";
        return text.Length > 600 ? text[..600] + "…" : text;
    }

    /// <summary>Deep equality, with numbers compared as numbers (JSON does not keep 1 apart from 1.0).</summary>
    internal static bool JsonSame(JsonNode? a, JsonNode? b)
    {
        switch (a, b)
        {
            case (null, null):
                return true;
            case (JsonObject x, JsonObject y):
                return x.Count == y.Count && x.All(p => y.TryGetPropertyValue(p.Key, out var v) && JsonSame(p.Value, v));
            case (JsonArray x, JsonArray y):
                return x.Count == y.Count && x.Zip(y).All(p => JsonSame(p.First, p.Second));
            case (JsonValue x, JsonValue y):
                var kx = x.GetValueKind();
                var ky = y.GetValueKind();
                if (kx != ky) return false;
                return kx switch
                {
                    JsonValueKind.Number => Math.Abs(Number(x) - Number(y)) <= 1e-9 * Math.Max(1, Math.Abs(Number(x))),
                    JsonValueKind.String => x.GetValue<string>() == y.GetValue<string>(),
                    _ => true,
                };
            default:
                return false;
        }
    }
}

internal static class RepoPaths
{
    /// <summary>The repository root: the first folder above the tests that holds shared/parity.</summary>
    public static string Root { get; } = Find();

    private static string Find()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "shared", "parity"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not find shared/parity above " + AppContext.BaseDirectory);
    }
}

/// <summary>The same inputs and cases as ParityCases in ParityTests.swift.</summary>
internal static class ParityCases
{
    // Inputs

    public static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    /// <summary>Wednesday 16 December 2026, 10:15 UTC.</summary>
    public static readonly DateTimeOffset StartedAt = DateTimeOffset.FromUnixTimeSeconds(1_797_416_100);

    public static readonly (string Name, UserProfile Profile)[] Profiles =
    [
        ("full", new UserProfile(" Alex Morgan ", "Software Engineer", "Acme", "I am a software engineer, not a biologist.")),
        ("roleOnly", new UserProfile("", "Engineer", "", "")),
        ("companyOnly", new UserProfile("Dana", "", "Acme", "  Keep it short.  ")),
    ];

    public static Segment Seg(Speaker speaker, double start, double end, string text) => new(speaker, start, end, text, Guid.Empty);

    public static readonly Segment[] Segments =
    [
        Seg(Speaker.Them, 0, 3.2, "Morning all, shall we start with the microbiome results?"),
        Seg(Speaker.Me, 3.5, 6, "Yes, I've got the 16S data here."),
        Seg(Speaker.Them, 6.2, 9.9, "Alex, how does the bridging study timeline look?"),
        Seg(Speaker.Room, 65, 70.5, "The gut microbiome and ADCs both came up."),
        Seg(Speaker.Them, 3725, 3730, "Any thoughts on the in-silico trial?"),
    ];

    public const string GlossaryMarkdown = """
        # Glossary, in plain words
        - **Gut microbiome:** the bacteria living in the gut.
        - **Antibody-drug conjugate (ADC)** - an antibody that carries a toxic payload to a cancer cell.
        - **Payload / linker:** the poison an ADC carries, and the joint that holds it on.
        - **Phase 1, 2, 3:** the stages of human trials.
        - **16S rRNA sequencing (16S)** – reading one gene to tell which bacteria are present.
        - Bridging study: the extra study a regulator asks for in a new region.
        - **Bacterium / bacteria:** a single-celled living thing.
        * Assay: a lab test that measures something.
        Not an entry: just a sentence.
        ## Notes
        - **Not a term:** bold words outside a glossary section are ignored.
        """;

    public static readonly ContextDocument[] Documents =
    [
        new("notes/company.md", """
            # Acme

            Acme runs clinical trials for new medicines.

            The bridging study for the Japan programme is planned for next spring.

            ## Terms
            - **NPS:** net promoter score.
            """),
        new("notes/glossary.md", GlossaryMarkdown),
        new("people.md", "Priya is the CTO. Tom runs operations.\n\nAlex joins in January as a software engineer."),
        new("empty.md", "   \n"),
    ];

    public static UndertoneSettings Settings => new() { UserName = "Alex Morgan", Provider = AIProvider.Claude };

    public static UndertoneSettings BuiltInSettings => Settings with { Provider = AIProvider.BuiltIn };

    /// <summary>The company notes plus two files from Undertone's own record of past meetings.</summary>
    public static readonly ContextDocument[] JournalDocuments =
    [
        .. Documents,
        new("Undertone/Meetings/2026-12-01 10.00 Japan plan.md", """
            # Japan plan (Tuesday 1 December 2026, 10:00)

            ## Decisions
            - The bridging study budget is two million pounds.

            ## Transcript

            **Speaker 1** [0:05]
            We agreed the budget for the bridging study.
            """),
        new("Undertone/Meetings/2026-12-02 09.00 Hiring.md", "# Hiring\n\nMo wants two more engineers by March."),
    ];

    /// <summary>Numbers that look random but are the same on every platform (a 64-bit LCG).</summary>
    public sealed class Numbers(ulong state)
    {
        public double Next()
        {
            state = unchecked(state * 6_364_136_223_846_793_005UL + 1_442_695_040_888_963_407UL);
            return (state >> 33) / 2_147_483_648.0 * 2 - 1;
        }

        public double[] Vector(int count) => Enumerable.Range(0, count).Select(_ => Next()).ToArray();
    }

    public static UndertoneSettings LocalSettings => Settings with { Provider = AIProvider.Local, LocalContextCharacters = 600 };

    // Encoding helpers

    public static JsonNode? Str(string? value) => value is null ? null : JsonValue.Create(value);

    public static JsonArray Strings(IEnumerable<string> values) => new(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());

    public static JsonObject ToJson(ChatRequest r) => new()
    {
        ["model"] = r.Model,
        ["instructions"] = r.Instructions,
        ["context"] = Str(r.Context),
        ["user"] = r.User,
        ["maxTokens"] = r.MaxTokens,
        ["effort"] = Str(r.Effort),
        ["fastMode"] = r.FastMode,
        ["refusalFallback"] = r.RefusalFallback,
        ["jsonSchema"] = r.JsonSchema?.DeepClone(),
    };

    public static JsonObject ToJson(GlossaryEntry e) => new()
    {
        ["term"] = e.Term,
        ["aliases"] = Strings(e.Aliases),
        ["explanation"] = e.Explanation,
        ["source"] = e.Source,
    };

    public static JsonObject ToJson(Segment s)
    {
        var o = new JsonObject
        {
            ["speaker"] = s.Speaker.RawValue(),
            ["start"] = s.Start,
            ["end"] = s.End,
            ["text"] = s.Text,
        };
        if (s.Voice is { } voice) o["voice"] = voice;
        return o;
    }

    public static JsonObject ToJson(MarkdownBlock b) => b switch
    {
        MarkdownBlock.Heading h => new() { ["type"] = "heading", ["level"] = h.Level, ["text"] = h.Text },
        MarkdownBlock.Bullet x => new() { ["type"] = "bullet", ["text"] = x.Text, ["indent"] = x.Indent },
        MarkdownBlock.Task t => new() { ["type"] = "task", ["text"] = t.Text, ["done"] = t.Done, ["indent"] = t.Indent },
        MarkdownBlock.Numbered n => new() { ["type"] = "numbered", ["number"] = n.Number, ["text"] = n.Text },
        MarkdownBlock.Paragraph p => new() { ["type"] = "paragraph", ["text"] = p.Text },
        _ => new() { ["type"] = "rule" },
    };

    private static JsonNode? Opt(int? value) => value is { } v ? JsonValue.Create(v) : null;

    public static JsonObject ToJson(StreamDelta d) => d switch
    {
        StreamDelta.Text t => new() { ["type"] = "text", ["text"] = t.Value },
        StreamDelta.Usage u => new()
        {
            ["type"] = "usage",
            ["inputTokens"] = Opt(u.Value.InputTokens),
            ["outputTokens"] = Opt(u.Value.OutputTokens),
            ["cacheReadTokens"] = Opt(u.Value.CacheReadTokens),
            ["cacheWriteTokens"] = Opt(u.Value.CacheWriteTokens),
        },
        StreamDelta.Stop s => new() { ["type"] = "stop", ["reason"] = Str(s.Reason) },
        StreamDelta.Error e => new() { ["type"] = "error", ["message"] = e.Message },
        _ => throw new InvalidOperationException(),
    };

    private static JsonObject Headers(Dictionary<string, string> headers) =>
        new(headers.Select(h => KeyValuePair.Create(h.Key, (JsonNode?)JsonValue.Create(h.Value))));

    private static JsonArray Array(IEnumerable<JsonNode?> items) => new(items.ToArray());

    // Cases

    public static Dictionary<string, JsonNode?> Prompts()
    {
        var c = new Dictionary<string, JsonNode?>();
        foreach (var (name, p) in Profiles)
        {
            c[$"answerInstructions.{name}"] = Core.Prompts.AnswerInstructions(p);
            c[$"explainInstructions.{name}"] = Core.Prompts.ExplainInstructions(p);
            c[$"notesInstructions.{name}"] = Core.Prompts.NotesInstructions(p);
            c[$"contextBlock.{name}"] = Str(Core.Prompts.ContextBlock("  <document path=\"a.md\">\nFacts\n</document>\n", p));
            c[$"answerUser.noQuestion.{name}"] = Core.Prompts.AnswerUser("[0:01] Them: Hello?", null, p);
            c[$"profile.displayName.{name}"] = p.DisplayName;
            c[$"profile.who.{name}"] = p.Who;
        }
        var full = Profiles[0].Profile;
        c["contextBlock.blank"] = Str(Core.Prompts.ContextBlock(" \n ", full));
        c["answerUser.question"] = Core.Prompts.AnswerUser("[0:06] Them: How long?", "  How long will it take? ", full);
        c["answerUser.emptyTranscript"] = Core.Prompts.AnswerUser("", "   ", full);
        c["answerUser.earlier"] = Core.Prompts.AnswerUser("[0:06] Them: How long?", "How long?", full, "  <document path=\"x.md\">\nEarlier\n</document>\n ");
        c["answerUser.earlierBlank"] = Core.Prompts.AnswerUser("[0:06] Them: How long?", null, full, " \n");
        c["explainUser.full"] = Core.Prompts.ExplainUser("[0:01] Them: Hi", "[0:09] Them: The ADC payload", ["Gut microbiome", "ADC"]);
        c["explainUser.empty"] = Core.Prompts.ExplainUser("", "", []);
        c["notesUser.online"] = Core.Prompts.NotesUser("[0:01] Them: Hi", StartedAt, 3725, MeetingMode.Online, Utc);
        c["notesUser.inPerson"] = Core.Prompts.NotesUser("", StartedAt, 59.9, MeetingMode.InPerson, Utc);
        c["explainSchema"] = Core.Prompts.ExplainSchema();
        return c;
    }

    public static Dictionary<string, JsonNode?> Requests()
    {
        var c = new Dictionary<string, JsonNode?>();
        var library = new ContextLibrary(Documents);
        var transcript = new Transcript(Segments);
        foreach (var (name, s) in new[] { ("claude", Settings), ("local", LocalSettings), ("builtIn", BuiltInSettings) })
        {
            var f = new RequestFactory(s, library);
            c[$"{name}.sendsWholeLibrary"] = f.SendsWholeLibrary;
            c[$"{name}.answer"] = ToJson(f.Answer(Segments, "How does the timeline look?"));
            c[$"{name}.answer.noQuestion"] = ToJson(f.Answer(Segments[..2], null));
            c[$"{name}.answerPrewarm"] = f.AnswerPrewarm() is { } warm ? ToJson(warm) : null;
            c[$"{name}.explain"] = ToJson(f.Explain(Segments[..2], Segments[2..4], ["16S rRNA sequencing"]));
            c[$"{name}.notes"] = ToJson(f.Notes(transcript, StartedAt, MeetingMode.Online, Utc));
        }
        var empty = new RequestFactory(Settings, new ContextLibrary([]));
        c["claude.emptyLibrary.answer"] = ToJson(empty.Answer([], null));
        c["claude.emptyLibrary.answerPrewarm"] = empty.AnswerPrewarm() is { } emptyWarm ? ToJson(emptyWarm) : null;

        // Past meetings from Undertone's own record are added to answers that match them.
        var withJournal = new ContextLibrary(JournalDocuments);
        foreach (var (name, s) in new[] { ("claude", Settings), ("builtIn", BuiltInSettings) })
        {
            var f = new RequestFactory(s, withJournal);
            c[$"journal.{name}.answer"] = ToJson(f.Answer(Segments, "What is the budget for the bridging study?"));
            c[$"journal.{name}.answer.noMatch"] = ToJson(f.Answer([], "Zebra?"));
            c[$"journal.{name}.sendsWholeLibrary"] = f.SendsWholeLibrary;
        }

        var factory = new RequestFactory(Settings, library);
        var answer = factory.Answer(Segments, "How does the timeline look?");
        var explain = factory.Explain([], Segments, []);
        var notes = factory.Notes(transcript, StartedAt, MeetingMode.InPerson, Utc);
        c["anthropic.answer"] = AnthropicApi.Body(answer);
        c["anthropic.answer.prewarm"] = AnthropicApi.Body(answer, stream: false, prewarm: true);
        c["anthropic.explain"] = AnthropicApi.Body(explain);
        c["anthropic.notes"] = AnthropicApi.Body(notes);
        c["anthropic.oldModel"] = AnthropicApi.Body(answer with { Model = "claude-haiku-4-5" });
        var noExtras = explain with { RefusalFallback = false, JsonSchema = null };
        c["anthropic.noExtras"] = AnthropicApi.Body(noExtras, stream: false);
        c["anthropic.headers.answer"] = Headers(AnthropicApi.Headers("test-key", answer));
        c["anthropic.headers.noFallback"] = Headers(AnthropicApi.Headers("test-key", noExtras));

        c["openai.answer"] = OpenAICompatibleApi.Body(answer);
        c["openai.explain"] = OpenAICompatibleApi.Body(explain, stream: false);
        c["openai.explain.structured"] = OpenAICompatibleApi.Body(explain, structuredOutput: true);
        c["openai.answer.structured"] = OpenAICompatibleApi.Body(answer, structuredOutput: true);
        c["openai.headers.key"] = Headers(OpenAICompatibleApi.Headers("local-key"));
        c["openai.headers.noKey"] = Headers(OpenAICompatibleApi.Headers(""));
        string[] bases = ["http://localhost:11434/v1", " http://192.168.1.20:8000/v1/// ", "http://localhost:1234/v1/chat/completions"];
        for (var i = 0; i < bases.Length; i++)
        {
            c[$"openai.endpoint.{i}"] = Str(OpenAICompatibleApi.Endpoint(bases[i])?.OriginalString);
        }

        string[] models =
        [
            "claude-opus-5-5", "claude-fable-5-2", "claude-mythos-5-2", "claude-sonnet-5-5", "claude-haiku-5-5",
            "claude-opus-5", "claude-opus-4-8", "claude-haiku-4-5", "claude-sonnet-4-5", "claude-3-7-sonnet", "qwen3:8b",
        ];
        foreach (var m in models)
        {
            c[$"capabilities.{m}"] = new JsonObject
            {
                ["effort"] = ModelCapabilities.SupportsEffort(m),
                ["fastMode"] = ModelCapabilities.SupportsFastMode(m),
                ["refusalFallback"] = ModelCapabilities.SupportsRefusalFallback(m),
                ["structuredOutput"] = ModelCapabilities.SupportsStructuredOutput(m),
            };
        }

        var d = new UndertoneSettings();
        c["settings.defaults"] = new JsonObject
        {
            ["userRole"] = d.UserRole, ["company"] = d.Company, ["aboutYou"] = d.AboutYou,
            ["provider"] = d.Provider.RawValue(), ["answerModel"] = d.AnswerModel,
            ["answerEffort"] = d.AnswerEffort, ["fastAnswers"] = d.FastAnswers,
            ["explainModel"] = d.ExplainModel, ["notesModel"] = d.NotesModel,
            ["notesEffort"] = d.NotesEffort, ["localBaseURL"] = d.LocalBaseUrl,
            ["localModel"] = d.LocalModel, ["localContextCharacters"] = d.LocalContextCharacters,
            ["claudeContextCharacters"] = d.ClaudeContextCharacters, ["lastMode"] = d.LastMode.RawValue(),
            ["localeIdentifier"] = d.LocaleIdentifier, ["autoAnswer"] = d.AutoAnswer,
            ["explainers"] = d.Explainers, ["echoFilter"] = d.EchoFilter,
            ["openPanelOnStart"] = d.OpenPanelOnStart, ["hideFromScreenSharing"] = d.HideFromScreenSharing,
            ["reminderToTellPeople"] = d.ReminderToTellPeople, ["saveAudio"] = d.SaveAudio,
            ["builtInModel"] = d.BuiltInModel, ["builtInContextCharacters"] = d.BuiltInContextCharacters,
            ["separateVoices"] = d.SeparateVoices, ["addMeetingsToContext"] = d.AddMeetingsToContext,
            ["addTranscriptsToContext"] = d.AddTranscriptsToContext,
            ["providers"] = Array(Enum.GetValues<AIProvider>().Select(p => (JsonNode?)new JsonObject
            {
                ["name"] = p.RawValue(), ["display"] = p.DisplayName(), ["isLocal"] = p.IsLocal(),
            })),
        };
        return c;
    }

    public static Dictionary<string, JsonNode?> Glossary()
    {
        var c = new Dictionary<string, JsonNode?>();
        var entries = Core.Glossary.Parse(GlossaryMarkdown, "glossary.md");
        c["parse"] = Array(entries.Select(ToJson));
        c["parse.wholeFile"] = Array(Core.Glossary.Parse("- **Mission:** better medicines, sooner\nTerm: no bullet\n- A:b", "g.md", wholeFileIsGlossary: true).Select(ToJson));
        c["parse.sections"] = Array(Core.Glossary.Parse("# Meeting notes\n- Owner: Alex\n## Terms\n- **NPS:** net promoter score\n### Acronyms\n- QC: quality control\n# Other\n- **X-ray:** ignored here", "notes.md").Select(ToJson));
        var fromDocs = Core.Glossary.From(new ContextLibrary(Documents).Documents);
        c["from"] = Array(fromDocs.Entries.Select(ToJson));
        var g = new Core.Glossary(entries);
        string[] sentences =
        [
            "The gut microbiome changes how ADCs work.",
            "We ran 16S on the samples; the payload and the linker look fine.",
            "Two bacteria, one bacterium, and an assay or two.",
            "Is the bridging study in phase 1?",
            "Nothing to see here.",
            "",
        ];
        for (var i = 0; i < sentences.Length; i++)
        {
            c[$"matches.{i}"] = Strings(g.Matches(sentences[i]).Select(e => e.Term));
        }
        c["matches.excluding"] = Strings(g.Matches(sentences[0], new HashSet<string> { "gut microbiome" }).Select(e => e.Term));
        foreach (var term in new[] { "Antibody-drug conjugate (ADC)", "Payload / linker", "Phase 1, 2, 3", "B", "Cell (biology) / cells, tissue", "(ADC)", "C. diff" })
        {
            c[$"aliases.{term}"] = Strings(Core.Glossary.AliasesFor(term));
        }
        (string, string)[] pairs = [("gut", "gut"), ("adcs", "adc"), ("assays", "assay"), ("therapies", "therapy"), ("bacteria", "bacterium"), ("boxes", "box")];
        for (var i = 0; i < pairs.Length; i++)
        {
            c[$"sameWord.{i}"] = Core.Glossary.SameWord(pairs[i].Item1, pairs[i].Item2);
        }
        return c;
    }

    public static Dictionary<string, JsonNode?> Transcript()
    {
        var c = new Dictionary<string, JsonNode?>();
        string[] texts = ["In-silico trials", "Naïve café's 16S rRNA — done!", "  ", "C. diff & E. coli: 2x", "Über-fast λ-phage 3µm"];
        for (var i = 0; i < texts.Length; i++) c[$"words.{i}"] = Strings(TextTools.Words(texts[i]));
        c["clip.short"] = TextTools.Clip("Short text", 40);
        c["clip.word"] = TextTools.Clip("The quick brown fox jumps over the lazy dog", 18);
        c["clip.noSpace"] = TextTools.Clip("Supercalifragilistic", 5);
        c["keepEnd.short"] = TextTools.KeepEnd("one\ntwo", 20);
        c["keepEnd.line"] = TextTools.KeepEnd("first line\nsecond line\nthird line", 16);
        c["keepEnd.noLine"] = TextTools.KeepEnd("abcdefghij", 4);
        c["clock"] = Strings(new[] { 0, 5.9, 59.99, 60, 245, 3599, 3600, 3725, -3 }.Select(TranscriptFormatter.Clock));
        c["lines"] = TranscriptFormatter.Lines(Segments);
        c["lines.names"] = TranscriptFormatter.Lines(Segments, new SpeakerNames("Alex", "", "Everyone"));
        c["markdown"] = TranscriptFormatter.Markdown("Pipeline review", StartedAt, 3730, Segments, timeZone: Utc);
        c["markdown.empty"] = TranscriptFormatter.Markdown("Meeting", StartedAt, 0, [], timeZone: Utc);
        Segment[] joinable =
        [
            Seg(Speaker.Them, 0, 2, "First part."), Seg(Speaker.Them, 5, 7, "Second part."), Seg(Speaker.Them, 11.5, 12, "Too late."),
            Seg(Speaker.Me, 12.5, 13, "Mine."), Seg(Speaker.Them, 13.5, 14, "Back to them."),
        ];
        c["merged"] = Array(TranscriptFormatter.Merged(joinable).Select(ToJson));
        c["dateLong"] = DateText.Long(StartedAt, Utc);
        c["folderStamp"] = DateText.FolderStamp(StartedAt, Utc);

        var t = new Core.Transcript();
        t.Append(Seg(Speaker.Them, 5, 6, " Later "));
        t.Append(Seg(Speaker.Me, 1, 2, "Earlier"));
        t.Append(Seg(Speaker.Room, 3, 4, "   "));
        t.Append(Seg(Speaker.Them, 5.5, 7, "Middle"));
        t.Append(Seg(Speaker.Me, 8, 7, "End before start"));
        c["transcript.append"] = Array(t.Segments.Select(ToJson));
        c["transcript.wordCount"] = t.WordCount;
        c["transcript.duration"] = t.Duration;
        c["transcript.tail"] = Array(t.Tail(2, 8).Select(ToJson));
        c["transcript.since"] = Array(t.Since(5).Select(ToJson));
        c["transcript.last"] = Array(t.Last(2).Select(ToJson));

        var them = Seg(Speaker.Them, 10, 14, "We should look at the microbiome results next week");
        Segment[] echoes =
        [
            Seg(Speaker.Me, 11, 15, "we should look at the microbiome results next week"),
            Seg(Speaker.Me, 12, 13, "look at the microbiome results"),
            Seg(Speaker.Me, 30, 33, "we should look at the microbiome results next week"),
            Seg(Speaker.Me, 11, 12, "Yes, sounds good"),
            Seg(Speaker.Me, 11, 12, "microbiome results"),
        ];
        c["echo"] = Array(echoes.Select(e => (JsonNode?)EchoFilter.IsLikelyEcho(e, [them])));
        c["speakerNames"] = Strings(Enum.GetValues<Speaker>().Select(s => new SpeakerNames("", "Team", "").Name(s)));

        // Voices told apart: "Speaker 2" on the call or in the room, never for "Me".
        Segment[] voiced =
        [
            Seg(Speaker.Them, 0, 2, "Hello from one.") with { Voice = 1 }, Seg(Speaker.Them, 3, 4, "Still one.") with { Voice = 1 },
            Seg(Speaker.Them, 5, 6, "Now two.") with { Voice = 2 }, Seg(Speaker.Me, 6.5, 7, "Me.") with { Voice = 1 },
            Seg(Speaker.Room, 8, 9, "Room, no voice."), Seg(Speaker.Room, 9.5, 10, "Room voice three.") with { Voice = 3 },
        ];
        c["voices.lines"] = TranscriptFormatter.Lines(voiced);
        c["voices.merged"] = Array(TranscriptFormatter.Merged(voiced).Select(ToJson));
        c["voices.markdown"] = TranscriptFormatter.Markdown("Voices", StartedAt, 10, voiced, timeZone: Utc);
        var record = new MeetingRecord
        {
            Id = Guid.Parse("12345678-1234-1234-1234-123456789012"), Title = "Voices", StartedAt = StartedAt,
            Mode = MeetingMode.Online, Segments = voiced[..3],
        };
        c["voices.record"] = JsonNode.Parse(record.Encode());
        return c;
    }

    public static Dictionary<string, JsonNode?> Questions()
    {
        var c = new Dictionary<string, JsonNode?>();
        var detector = new QuestionDetector("Alex Morgan");
        string[] texts =
        [
            "What is the timeline for the bridging study?",
            "Alex, can you walk us through the data",
            "This works, right?",
            "Yes.",
            "Can you share the slides?",
            "Tell me about the gut microbiome results",
            "I think we should move on to the next item",
            "So the warehouse holds two hundred thousand items, you know?",
            "Why did the assay fail, right?",
            "Any thoughts on the pricing for Japan?",
            "Is there a way to speed this up",
            "Alex mentioned the API yesterday.",
            "how would you handle the data pipeline",
            "Thoughts on that?",
            "Does anyone know when Priya is back?",
            "",
        ];
        for (var i = 0; i < texts.Length; i++)
        {
            c[$"score.{i}"] = detector.Score(texts[i]);
            c[$"isQuestion.{i}"] = detector.IsQuestion(texts[i]);
            c[$"addressesUser.{i}"] = detector.AddressesUser(texts[i]);
        }
        c["noName.addressesUser"] = new QuestionDetector("").AddressesUser("Alex, a question");
        c["shortName.addressesUser"] = new QuestionDetector("J Smith").AddressesUser("J, a question");
        return c;
    }

    public static Dictionary<string, JsonNode?> Parsing()
    {
        var c = new Dictionary<string, JsonNode?>();
        string[] replies =
        [
            """{"cards":[{"term":"16S","plain_english":"A way to tell which bacteria are present.","company_link":"Used in the data."}]}""",
            "Here you go:\n```json\n" + """[{"term": "ADC", "explanation": "A drug with a payload."}, {"term": "", "plain_english": "x"}]""" + "\n```",
            """{"cards": []}""",
            "no json here",
            """Text {"cards":[{"term":"Brace } in text","plain_english":"Quote \" and brace {"}]} trailing""",
            """{broken {"cards":[{"term":"Second","plain_english":"Found after a broken start."}]}""",
        ];
        for (var i = 0; i < replies.Length; i++)
        {
            c[$"explainer.{i}"] = Array(ExplainerParser.Parse(replies[i]).Select(e => (JsonNode?)new JsonObject
            {
                ["term"] = e.Term, ["plainEnglish"] = e.PlainEnglish, ["companyLink"] = e.CompanyLink,
            }));
        }
        string[] answers =
        [
            "SAY: We expect results in **March**.\n- The study has 40 patients\n- Data from `Q1`\nCHECK: Confirm the date with Tom.",
            "We expect results in March.\nThat is the plan.",
            "say: lower case works\n* point one\ncontinues here\n• point two",
            "- Only points\n- Two of them",
            "",
        ];
        for (var i = 0; i < answers.Length; i++)
        {
            var a = AnswerParts.Parse(answers[i]);
            c[$"answer.{i}"] = new JsonObject { ["say"] = a.Say, ["points"] = Strings(a.Points), ["check"] = Str(a.Check) };
        }
        const string markdown = """
            # Pipeline review

            ## Summary
            - First point with **bold**
              - Nested point
            - [ ] **Me**: send the deck (by Friday)
            - [x] Done item
            1. Numbered one
            12. Numbered twelve
            Plain paragraph line one
            line two.
            ---
            ####### Not a heading
            #
            2.5 is a number, not a list
            """;
        c["markdown.blocks"] = Array(MarkdownText.Blocks(markdown).Select(ToJson));
        c["markdown.stripInline"] = MarkdownText.StripInline("**Bold** and __under__ and `code` and *single*");
        c["naming.title"] = Str(MeetingNaming.Title("Intro\n#Not\n#  **Pipeline review** \n# Second"));
        c["naming.title.none"] = Str(MeetingNaming.Title("## Summary\nNo title"));
        c["naming.folder.titled"] = MeetingNaming.FolderName(StartedAt, "Pipeline: Q1/Q2 review?", Utc);
        c["naming.folder.untitled"] = MeetingNaming.FolderName(StartedAt, null, Utc);
        c["naming.sanitize"] = Strings(new[]
        {
            "  A  very\tlong   title...  ", "///", "Café review <draft>", string.Concat(Enumerable.Repeat("word ", 20)),
        }.Select(s => MeetingNaming.Sanitize(s)));
        c["visible"] = Strings(new[]
        {
            "<think>planning</think>SAY: Hello",
            "<think>still going",
            "reasoning</think> Answer",
            "  plain  ",
            "<think>a</think>One<think>b</think>Two",
        }.Select(ModelText.Visible));
        return c;
    }

    public static Dictionary<string, JsonNode?> Streaming()
    {
        var c = new Dictionary<string, JsonNode?>();
        var parser = new SseLineParser();
        var stream = "event: message_start\r\ndata: {\"type\":\"message_start\"}\r\n\r\n: comment\ndata:no space\nevent: ping\n\ndata: {\"a\":1}";
        c["sse"] = Array(parser.FeedText(stream).Select(e => (JsonNode?)new JsonObject { ["event"] = Str(e.Event), ["data"] = e.Data }));
        string[] openAI =
        [
            """{"choices":[{"delta":{"content":"Hel"},"finish_reason":null}]}""",
            """{"choices":[{"delta":{},"finish_reason":"length"}],"usage":{"prompt_tokens":10,"completion_tokens":5}}""",
            """{"choices":[{"delta":{"content":""},"finish_reason":"stop"}]}""",
            "[DONE]",
            """{"error":{"message":"model not found"}}""",
            """{"error":"plain error"}""",
            "not json",
        ];
        for (var i = 0; i < openAI.Length; i++)
        {
            c[$"openai.{i}"] = Array(OpenAIStreamDecoder.Decode(new SseEvent(null, openAI[i])).Select(ToJson));
        }
        string[] anthropic =
        [
            """{"type":"message_start","message":{"usage":{"input_tokens":12,"cache_read_input_tokens":3000,"cache_creation_input_tokens":0}}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"SAY:"}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"hmm"}}""",
            """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":42}}""",
            """{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}""",
        ];
        for (var i = 0; i < anthropic.Length; i++)
        {
            c[$"anthropic.{i}"] = Array(AnthropicStreamDecoder.Decode(new SseEvent(null, anthropic[i])).Select(ToJson));
        }
        (int, string)[] errors =
        [
            (401, "{}"), (403, """{"error":{"message":"Not allowed for this org"}}"""), (403, ""),
            (404, """{"error":{"message":"model: claude-x"}}"""), (413, ""), (429, ""), (529, ""),
            (400, """{"error":{"type":"invalid_request_error","message":"max_tokens: too large"}}"""),
            (400, """{"message":"top-level message"}"""), (418, "teapot"),
        ];
        for (var i = 0; i < errors.Length; i++)
        {
            c[$"error.{i}"] = ApiErrorText.Message(errors[i].Item1, errors[i].Item2);
        }
        return c;
    }

    public static Dictionary<string, JsonNode?> Logic()
    {
        var c = new Dictionary<string, JsonNode?>();
        var scheduler = new ExplainScheduler();
        var t = new Core.Transcript();
        var log = new JsonArray();
        const string words12 = "one two three four five six seven eight nine ten eleven twelve";
        double[] times = [5.0, 10, 15, 22, 30, 45, 50];
        for (var i = 0; i < times.Length; i++)
        {
            var now = times[i];
            t.Append(Seg(Speaker.Them, now - 4, now - 1, $"{words12} {i}"));
            var run = scheduler.ShouldRun(now, t);
            if (run) scheduler.MarkRun(now, scheduler.NewSegments(t));
            log.Add(new JsonObject { ["now"] = now, ["run"] = run, ["newWords"] = scheduler.NewSegments(t).Sum(s => s.WordCount) });
        }
        c["explainScheduler"] = log;

        var policy = new AutoAnswerPolicy();
        var detector = new QuestionDetector("Alex");
        (Speaker, double, string)[] said =
        [
            (Speaker.Me, 1, "What do you think about the timeline?"),
            (Speaker.Them, 2, "What do you think about the timeline?"),
            (Speaker.Them, 10, "How many patients are in the study?"),
            (Speaker.Them, 25, "How many patients are in the study?"),
            (Speaker.Them, 30, "Alex, the data looks good."),
            (Speaker.Room, 50, "Alex, can you share the plan"),
            (Speaker.Them, 80, "It is fine, right?"),
        ];
        var answers = new JsonArray();
        foreach (var (speaker, now, text) in said)
        {
            answers.Add(policy.ShouldAnswer(Seg(speaker, now - 1, now, text), detector, now));
        }
        policy.NoteManualAnswer(90);
        answers.Add(policy.ShouldAnswer(Seg(Speaker.Them, 95, 96, "Why is the model so slow?"), detector, 96));
        answers.Add(policy.ShouldAnswer(Seg(Speaker.Them, 115, 116, "Why is the model so slow?"), detector, 116));
        c["autoAnswer"] = answers;

        var settings = new UndertoneSettings();
        c["model.builtIn"] = Strings(Enum.GetValues<Route>().Select(settings.ModelFor));
        settings.Provider = AIProvider.Claude;
        c["model.claude"] = Strings(Enum.GetValues<Route>().Select(settings.ModelFor));
        settings.Provider = AIProvider.Local;
        c["model.local"] = Strings(Enum.GetValues<Route>().Select(settings.ModelFor));
        c["modes"] = Array(Enum.GetValues<MeetingMode>().Select(m => (JsonNode?)new JsonObject
        {
            ["name"] = m.RawValue(), ["display"] = m.DisplayName(), ["mic"] = m.MicrophoneSpeaker().RawValue(),
        }));

        // meeting.json: either app can open the other's meetings.
        var id = Guid.Parse("12345678-1234-1234-1234-123456789012");
        var full = new MeetingRecord
        {
            Id = id, Title = "Bridging study plan", StartedAt = StartedAt, EndedAt = StartedAt.AddSeconds(1800),
            Mode = MeetingMode.Online, Segments = Segments, Cards = [new SavedCard("answer", "When?", "Next spring.", 12.5)],
            NotesModel = "claude-opus-5-5",
        };
        var open = new MeetingRecord { Id = id, Title = "Meeting", StartedAt = StartedAt, Mode = MeetingMode.InPerson };
        c["record.full"] = JsonNode.Parse(full.Encode());
        c["record.open"] = JsonNode.Parse(open.Encode());
        c["record.duration"] = new JsonArray(full.Duration, open.Duration);
        return c;
    }

    public static Dictionary<string, JsonNode?> Context(string repo)
    {
        var c = new Dictionary<string, JsonNode?>();
        var library = ContextLibrary.Load(Path.Combine(repo, "context"));
        c["starter.paths"] = Strings(library.Documents.Select(d => d.Path));
        c["starter.totalCharacters"] = library.TotalCharacters;
        c["starter.estimatedTokens"] = library.EstimatedTokens;
        c["starter.fullText"] = library.FullText();
        c["starter.chunkCount"] = library.Chunks().Count;
        string[] queries =
        [
            "what is the timeline for the product launch",
            "How do churn and net revenue retention differ?",
            "the the and of",
        ];
        for (var i = 0; i < queries.Length; i++)
        {
            c[$"starter.ranked.{i}"] = Strings(library.RankedChunks(queries[i]).Take(6).Select(x => $"{x.Path}#{x.Index}"));
            c[$"starter.relevant.{i}"] = library.Text(queries[i], 3_000);
        }
        var glossary = Core.Glossary.From(library.Documents);
        c["starter.glossary.count"] = glossary.Entries.Count;
        c["starter.glossary.first"] = Strings(glossary.Entries.Take(8).Select(e => e.Term));
        c["starter.glossary.matches"] = Strings(glossary.Matches("Our ARR grew but churn rose, so the board wants an MVP and a signed SOW before the Series A.").Select(e => e.Term));

        var small = new ContextLibrary(Documents);
        c["small.paths"] = Strings(small.Documents.Select(d => d.Path));
        c["small.chunks"] = Array(small.Chunks(80).Select(x => (JsonNode?)new JsonObject { ["path"] = x.Path, ["index"] = x.Index, ["text"] = x.Text }));
        c["small.relevant"] = small.RelevantText("bridging study Japan", 400);
        c["small.ranked.noQuery"] = Strings(small.RankedChunks("the and", 80).Select(x => $"{x.Path}#{x.Index}"));
        c["frontMatter"] = Strings(new[]
        {
            "---\ntitle: x\n---\n\nBody text\n",
            "---\r\ntitle: y\r\n---\r\nBody",
            "---\nno end",
            "Plain --- text",
        }.Select(ContextLibrary.StripFrontMatter));

        // Undertone's own record of past meetings is kept apart from the company notes.
        var journal = new ContextLibrary(JournalDocuments);
        c["journal.notes"] = Strings(journal.Notes.Select(d => d.Path));
        c["journal.journal"] = Strings(journal.Journal.Select(d => d.Path));
        c["journal.totalCharacters"] = journal.TotalCharacters;
        c["journal.journalCharacters"] = journal.JournalCharacters;
        c["journal.fullTextSame"] = journal.FullText() == small.FullText();
        c["journal.text.match"] = journal.JournalText("bridging study budget", 2_000);
        c["journal.text.small"] = journal.JournalText("engineers March budget", 150);
        c["journal.text.noMatch"] = journal.JournalText("zebra", 2_000);
        c["journal.text.stopWords"] = journal.JournalText("the and of", 2_000);
        c["journal.onlyIsEmpty"] = new ContextLibrary(JournalDocuments[^2..]).IsEmpty;
        c["journal.isJournal"] = Array(new[] { "Undertone/Meetings/a.md", "Undertone/README.md", "undertone/x.md", "Notes/Undertone/x.md", "Undertone" }
            .Select(p => (JsonNode?)ContextLibrary.IsJournal(p)));
        return c;
    }

    public static Dictionary<string, JsonNode?> Voices()
    {
        var c = new Dictionary<string, JsonNode?>();
        // Three made-up people plus one who sounds a lot like the first; each phrase is their voice plus some noise.
        var numbers = new Numbers(42);
        var a = numbers.Vector(16);
        var b = numbers.Vector(16);
        var third = numbers.Vector(16);
        var close = a.Zip(numbers.Vector(16)).Select(p => 0.85 * p.First + 0.15 * p.Second).ToArray();
        double[][] people = [a, b, third, close];
        (int Person, double Seconds)[] script =
        [
            (0, 3), (0, 2.5), (1, 4), (0, 1), (1, 0.8), (2, 5), (2, 3), (1, 2), (0, 6), (3, 2), (2, 1.2),
            (3, 3), (1, 0.4), (0, 2), (2, 2.5), (1, 3), (3, 1), (0, 4),
        ];
        var prints = new List<float[]>();
        foreach (var line in script)
        {
            var noise = numbers.Vector(16);
            prints.Add(people[line.Person].Zip(noise).Select(p => (float)(p.First + 0.3 * p.Second)).ToArray());
        }
        foreach (var (name, threshold, maxVoices) in new[] { ("default", 0.5, 8), ("strict", 0.97, 8), ("loose", 0.0, 8), ("two", 0.97, 2) })
        {
            var clusterer = new VoiceClusterer(threshold, maxVoices);
            var live = prints.Select((p, i) => clusterer.Assign(p, script[i].Seconds)).ToList();
            c[$"{name}.live"] = Array(live.Select(v => (JsonNode?)v));
            c[$"{name}.voiceCount"] = clusterer.VoiceCount;
            c[$"{name}.settled"] = Array(clusterer.Settle().Select(v => (JsonNode?)v));
            c[$"{name}.settled.merge95"] = Array(clusterer.Settle(mergeThreshold: 0.95).Select(v => (JsonNode?)v));
            c[$"{name}.settled.keepSmall"] = Array(clusterer.Settle(minVoiceSeconds: 0).Select(v => (JsonNode?)v));
            c[$"{name}.settled.bigOnly"] = Array(clusterer.Settle(minVoiceSeconds: 15).Select(v => (JsonNode?)v));
        }
        var empty = new VoiceClusterer();
        c["empty.settled"] = Array(empty.Settle().Select(v => (JsonNode?)v));
        c["zero.live"] = empty.Assign([0f, 0f, 0f], 2);

        // Undertone's file for a meeting in the company context.
        var voiced = Segments.ToArray();
        voiced[0] = voiced[0] with { Voice = 1 };
        voiced[2] = voiced[2] with { Voice = 2 };
        voiced[4] = voiced[4] with { Voice = 1 };
        var record = new MeetingRecord
        {
            Id = Guid.Parse("12345678-1234-1234-1234-123456789012"), Title = "Pipeline review", StartedAt = StartedAt,
            EndedAt = StartedAt.AddSeconds(3730), Mode = MeetingMode.Online, Segments = voiced,
        };
        const string notes = "<think>plan</think>\n# Pipeline review\n\n## Summary\n- The bridging study is planned for spring.\n\n## Actions\n- [ ] **Me**: send the deck\n";
        c["journal.path"] = ContextJournal.RelativePath(StartedAt, "Pipeline: Q1/Q2 review?", Utc);
        c["journal.markdown"] = ContextJournal.Markdown(record, notes, includeTranscript: true, new SpeakerNames(me: "Alex"), Utc);
        c["journal.markdown.notesOnly"] = ContextJournal.Markdown(record, notes, includeTranscript: false, timeZone: Utc);
        c["journal.markdown.noNotes"] = ContextJournal.Markdown(record, "<think>only thinking", includeTranscript: true, timeZone: Utc);
        var untitled = new MeetingRecord { Id = record.Id, Title = "Meeting", StartedAt = StartedAt, Mode = MeetingMode.InPerson };
        c["journal.markdown.noTitle"] = ContextJournal.Markdown(untitled, "\n\n## Summary\nShort.", includeTranscript: true, timeZone: Utc);
        c["journal.readMe"] = ContextJournal.ReadMe;
        return c;
    }
}
