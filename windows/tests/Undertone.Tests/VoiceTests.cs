using System.Text.Json.Nodes;
using Undertone.Core;
using Undertone.Engine.AI;
using Undertone.Engine.Audio;
using Undertone.Engine.Meeting;
using Undertone.Engine.Speech;
using Undertone.Engine.Storage;

namespace Undertone.Tests;

/// <summary>Telling voices apart, and Undertone's own section of the company context.</summary>
[Collection("FeatureBlocks")]
public class VoiceTests
{
    private static readonly ContextLibrary Library = new(ParityCases.Documents);

    /// <summary>16 kHz mono samples from a 16-bit WAV file.</summary>
    internal static float[] ReadWav(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var i = 12;
        while (i < bytes.Length - 8)
        {
            var id = System.Text.Encoding.ASCII.GetString(bytes, i, 4);
            var size = BitConverter.ToInt32(bytes, i + 4);
            if (id == "data")
            {
                var samples = new float[size / 2];
                for (var k = 0; k < samples.Length; k++) samples[k] = BitConverter.ToInt16(bytes, i + 8 + 2 * k) / 32768f;
                return samples;
            }
            i += 8 + size;
        }
        throw new InvalidDataException("No audio in " + path);
    }

    /// <summary>The same recording played faster: a higher voice that sounds like someone else.</summary>
    private static float[] Faster(float[] samples, double speed)
    {
        var result = new float[(int)(samples.Length / speed)];
        for (var i = 0; i < result.Length; i++)
        {
            var at = i * speed;
            var j = (int)at;
            var t = (float)(at - j);
            result[i] = j + 1 < samples.Length ? samples[j] * (1 - t) + samples[j + 1] * t : samples[^1];
        }
        return result;
    }

    private static double Cosine(float[] a, float[] b)
    {
        double dot = 0, la = 0, lb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            la += a[i] * a[i];
            lb += b[i] * b[i];
        }
        return dot / Math.Sqrt(la * lb);
    }

    [Fact]
    public async Task VoicePrintsTellTwoVoicesApart()
    {
        if (WhisperTests.Skip) return;
        var model = await VoiceModels.DownloadAsync(folder: WhisperTests.ModelFolder);
        using var printer = new SherpaVoicePrinter(model);
        var speech = ReadWav(WhisperTests.Recording);
        var other = Faster(speech, 1.35);
        var a1 = printer.Print(speech[..(16_000 * 3)])!;
        var a2 = printer.Print(speech[(16_000 * 4)..(16_000 * 7)])!;
        var b = printer.Print(other[..(16_000 * 3)])!;
        Assert.Equal(printer.Dimensions, a1.Length);
        Assert.Null(printer.Print(new float[4_000]));

        var same = Cosine(a1, a2);
        var different = Cosine(a1, b);
        Assert.True(same > 0.5, $"the same speaker should match (cosine {same:0.00})");
        Assert.True(same - different > 0.2, $"a different voice should match less ({same:0.00} against {different:0.00})");

        var clusterer = new VoiceClusterer();
        Assert.Equal(new[] { 1, 2, 1 }, new[] { clusterer.Assign(a1, 3), clusterer.Assign(b, 3), clusterer.Assign(a2, 3) });
    }

    /// <summary>Hands out prepared prints in order, standing in for the voice model.</summary>
    private sealed class ScriptedPrinter(params float[][] prints) : IVoicePrinter
    {
        private int next;
        public float[]? Print(float[] samples) => prints[Math.Min(Interlocked.Increment(ref next) - 1, prints.Length - 1)];
    }

    private sealed class Microphone : IAudioSource
    {
        public string Name => "Test microphone";
        public event Action<float[], int>? Samples;
        public event Action<string>? Stopped;
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
        public void Fail(string reason) => Stopped?.Invoke(reason);
        public void Send(float[] samples) => Samples?.Invoke(samples, 16_000);

        /// <summary>A phrase: half a second of quiet, some seconds of tone, a second of quiet.</summary>
        public void Phrase(double seconds)
        {
            var tone = new float[(int)(16_000 * seconds)];
            for (var i = 0; i < tone.Length; i++) tone[i] = (float)(0.3 * Math.Sin(i * 0.2));
            Send(new float[8_000]);
            Send(tone);
            Send(new float[16_000]);
        }
    }

    /// <returns>The voices shown live, then the segments saved at the end.</returns>
    private static async Task<(List<int?> Live, List<Segment> Saved)> RoomMeetingAsync(double seconds, params float[][] prints)
    {
        var settings = ParityCases.Settings;
        var client = new LlmClient(AIProvider.Claude, null, "", null);
        var folder = Directory.CreateTempSubdirectory("undertone-voices").FullName;
        var microphone = new Microphone();
        string[] said = ["Hello, I am the first speaker.", "And I am someone else.", "Back to the first one."];
        var recognizer = new FakeRecognizer(i => i < said.Length ? said[i] : "");
        await using var session = new MeetingSession(MeetingMode.InPerson, folder, settings, Library, Glossary.From(Library.Notes),
            client, aiEnabled: false, recognizer, microphone, callAudio: null, voices: new ScriptedPrinter(prints));
        await session.StartAsync();
        for (var i = 0; i < said.Length; i++)
        {
            microphone.Phrase(seconds);
            var count = i + 1;
            var until = DateTime.UtcNow.AddSeconds(10);
            while (session.Snapshot().Segments.Count < count && DateTime.UtcNow < until) await Task.Delay(20);
        }
        var live = session.Snapshot().Segments;
        Assert.Equal(said.Length, live.Count);
        var record = await session.StopAsync();
        return (live.Select(s => s.Voice).ToList(), record.Segments.ToList());
    }

    [Fact]
    public async Task EachVoiceInTheRoomGetsItsOwnLabel()
    {
        float[] first = [1, 0, 0, 0];
        float[] second = [0, 1, 0, 0];
        float[] firstAgain = [0.95f, 0.05f, 0.02f, 0];
        var (live, saved) = await RoomMeetingAsync(11, first, second, firstAgain);
        // The first phrase is labelled once a second voice is heard.
        Assert.Equal(new int?[] { 1, 2, 1 }, live);
        Assert.Equal(new int?[] { 1, 2, 1 }, saved.Select(s => s.Voice));
        Assert.All(saved, s => Assert.Equal(Speaker.Room, s.Speaker));
        Assert.Equal("Speaker 2", new SpeakerNames().Name(saved[1]));
    }

    [Fact]
    public async Task AVoiceHeardOnlyBrieflyIsFoldedIntoTheNearestAtTheEnd()
    {
        float[] first = [1, 0, 0, 0];
        float[] second = [0, 1, 0, 0];
        // Two seconds a phrase: under the ten seconds a voice needs to stand on its own after the meeting.
        var (live, saved) = await RoomMeetingAsync(2, first, second, first);
        Assert.Equal(new int?[] { 1, 2, 1 }, live);
        Assert.All(saved, s => Assert.Null(s.Voice));
    }

    [Fact]
    public void VoicesAreNumberedByWhoSpokeFirst()
    {
        var clusterer = new VoiceClusterer();
        float[] first = [1, 0, 0, 0];
        float[] second = [0, 1, 0, 0];
        Assert.Equal(1, clusterer.Assign(first, 12));
        Assert.Equal(2, clusterer.Assign(second, 12));
        Assert.Equal(1, clusterer.Assign([0.9f, 0.1f, 0, 0], 12));
        Assert.Equal(new[] { 1, 2, 1 }, clusterer.Settle());

        var lines = TranscriptFormatter.Lines([
            new Segment(Speaker.Them, 0, 2, "Hello.") { Voice = 1 },
            new Segment(Speaker.Them, 3, 4, "Hi.") { Voice = 2 },
            new Segment(Speaker.Me, 5, 6, "Me here.") { Voice = 1 },
        ]);
        Assert.Equal("[0:00] Speaker 1: Hello.\n[0:03] Speaker 2: Hi.\n[0:05] Me: Me here.", lines);
    }

    [Fact]
    public async Task OneVoiceKeepsThePlainName()
    {
        float[] only = [1, 0, 0, 0];
        var (live, saved) = await RoomMeetingAsync(11, only, only, only);
        Assert.All(live, Assert.Null);
        Assert.All(saved, s => Assert.Null(s.Voice));
    }

    [Fact]
    public void VoiceIsKeptInMeetingJson()
    {
        var record = new MeetingRecord
        {
            Title = "Voices", StartedAt = ParityCases.StartedAt, Mode = MeetingMode.InPerson,
            Segments = [new Segment(Speaker.Room, 0, 2, "Hello.") { Voice = 2 }, new Segment(Speaker.Room, 3, 4, "Hi.")],
        };
        var back = MeetingRecord.Decode(record.Encode())!;
        Assert.Equal(2, back.Segments[0].Voice);
        Assert.Null(back.Segments[1].Voice);
        Assert.DoesNotContain("\"voice\": null", record.Encode());
    }

    [Fact]
    public async Task NotesAreAddedToTheCompanyContextOnce()
    {
        FeatureBlocks.Shared.Clear();
        const string notes = "# Bridging study plan\n\n## Summary\nWe agreed the timeline.\n";
        var server = new FakeServer(_ => FakeServer.ClaudeStream(notes));
        var client = new LlmClient(AIProvider.Claude, "test-key", "", null, new HttpClient(server));
        var root = Directory.CreateTempSubdirectory("undertone-journal").FullName;
        var context = Path.Combine(root, "Context");
        Directory.CreateDirectory(context);
        File.WriteAllText(Path.Combine(context, "company.md"), "Acme makes medicines.");
        var folder = MeetingStore.CreateFolder(Path.Combine(root, "Meetings"), ParityCases.StartedAt);
        var record = new MeetingRecord
        {
            Title = "Meeting", StartedAt = ParityCases.StartedAt, Mode = MeetingMode.Online, Segments = ParityCases.Segments,
        };
        var settings = ParityCases.Settings;

        var written = await MeetingNotes.WriteAsync(record, folder, settings, Library, client, aiReady: true, contextFolder: context);
        var file = Assert.IsType<string>(written.ContextFile);
        Assert.StartsWith(Path.Combine(context, "Undertone", "Meetings"), file);
        var text = File.ReadAllText(file);
        Assert.Contains("written-by: Undertone", text);
        Assert.Contains("We agreed the timeline.", text);
        Assert.Contains("## Transcript", text);
        Assert.Contains("**Alex Morgan**", text);
        Assert.True(File.Exists(Path.Combine(context, "Undertone", "README.md")));

        // Written again under a new title: the old file is replaced, not kept beside it.
        var again = new FakeServer(_ => FakeServer.ClaudeStream("# Japan timeline\n\n## Summary\nMoved to spring.\n"));
        var rewritten = await MeetingNotes.WriteAsync(written.Record, written.Folder, settings, Library,
            new LlmClient(AIProvider.Claude, "test-key", "", null, new HttpClient(again)), aiReady: true, contextFolder: context);
        var only = Assert.Single(Directory.GetFiles(Path.Combine(context, "Undertone", "Meetings")));
        Assert.Equal(rewritten.ContextFile, only);
        Assert.Contains("Japan timeline", only);

        // The library keeps it apart from the company notes, and finds it when asked.
        var library = ContextStore.Load(context);
        Assert.Equal(new[] { "company.md" }, library.Notes.Select(d => d.Path));
        Assert.Single(library.Journal);
        Assert.Contains("Moved to spring", library.JournalText("when was the timeline moved", 2_000));

        // Turned off: nothing is added.
        var off = settings with { AddMeetingsToContext = false };
        var none = await MeetingNotes.WriteAsync(rewritten.Record, rewritten.Folder, off, Library,
            new LlmClient(AIProvider.Claude, "test-key", "", null, new HttpClient(again)), aiReady: true, contextFolder: context);
        Assert.Null(none.ContextFile);

        // Notes only, without the transcript.
        var notesOnly = settings with { AddTranscriptsToContext = false };
        var brief = await MeetingNotes.WriteAsync(rewritten.Record, rewritten.Folder, notesOnly, Library,
            new LlmClient(AIProvider.Claude, "test-key", "", null, new HttpClient(again)), aiReady: true, contextFolder: context);
        Assert.DoesNotContain("## Transcript", File.ReadAllText(brief.ContextFile!));
    }
}

/// <summary>
/// Undertone's own model, run by llama.cpp's server. Needs a llama-server
/// build: set UNDERTONE_LLAMA_SERVER to its path (CI does). Uses a tiny test
/// model, so the words are nonsense; what is checked is that the app can
/// start the server, stream from it, warm it up and get JSON in the right shape.
/// </summary>
[Collection("FeatureBlocks")]
public class LocalModelServerTests
{
    private static string? Executable => LocalModelServer.FindExecutable();

    [Fact]
    public void ServerOptions()
    {
        var model = BuiltInModels.Find(null);
        Assert.Equal(BuiltInModels.DefaultId, model.Id);
        Assert.Equal(BuiltInModels.DefaultId, new UndertoneSettings().BuiltInModel);
        var server = new LocalModelServer("llama-server", "/models/m.gguf", model);
        var args = server.Arguments();
        Assert.Equal("127.0.0.1", args[args.ToList().IndexOf("--host") + 1]);
        Assert.Equal("32768", args[args.ToList().IndexOf("--ctx-size") + 1]);
        Assert.Equal("1", args[args.ToList().IndexOf("--parallel") + 1]);
        var small = server.Arguments(memoryBytes: 16_000_000_000).ToList();
        var big = server.Arguments(memoryBytes: 32_000_000_000).ToList();
        Assert.Equal("q8_0", small[small.IndexOf("--cache-type-k") + 1]);
        Assert.Equal("f16", big[big.IndexOf("--cache-type-v") + 1]);
        Assert.Equal("f16", LocalModelServer.CacheTypeFor(BuiltInModels.Find(BuiltInModels.TestId), 8_000_000_000));
        Assert.Equal(Path.Combine(Path.GetFullPath("/models"), "cache"), args[args.ToList().IndexOf("--slot-save-path") + 1]);
        Assert.DoesNotContain("--device", args);
        Assert.Equal("none", server.Arguments(withoutGpu: true)[^1]);
        Assert.StartsWith("http://127.0.0.1:", server.BaseUrl);
    }

    [Fact]
    public async Task TheTinyModelAnswersThroughTheApp()
    {
        if (Executable is not { } executable) return;
        var tiny = BuiltInModels.Find(BuiltInModels.TestId);
        var modelPath = await BuiltInModels.DownloadAsync(tiny, folder: WhisperTests.ModelFolder);
        var log = Path.Combine(Directory.CreateTempSubdirectory("undertone-llama").FullName, "local-model.log");
        await using var server = new LocalModelServer(executable, modelPath, tiny, log);
        var settings = ParityCases.Settings with { Provider = AIProvider.BuiltIn, BuiltInModel = tiny.Id, BuiltInContextCharacters = 2_000 };
        var client = new LlmClient(AIProvider.BuiltIn, null, server.BaseUrl, null, localReady: server.WaitReadyAsync);
        var factory = new RequestFactory(settings, new ContextLibrary([new ContextDocument("a.md", "Acme makes medicines.")]));

        var pieces = new List<string>();
        var reply = await client.RunAsync(factory.Answer(ParityCases.Segments[..2], "What does Acme do?") with { MaxTokens = 24 },
            TimeSpan.FromMinutes(2), pieces.Add);
        Assert.True(server.IsRunning);
        Assert.NotEmpty(reply.Text);
        Assert.NotEmpty(pieces);
        Assert.Equal(tiny.Id, reply.Model);
        Assert.Contains("Ready after", File.ReadAllText(log));

        // Warming up and a held-to-shape explanation.
        await client.PrewarmAsync(factory.AnswerPrewarm()!);
        var explain = await client.RunAsync(factory.Explain([], ParityCases.Segments[..2], []) with { MaxTokens = 200 }, TimeSpan.FromMinutes(2));
        var json = JsonNode.Parse(ModelText.Visible(explain.Text));
        Assert.NotNull(json?["cards"]);
    }

    [Fact]
    public void ReadingsAreNamedByModelAndContext()
    {
        var settings = ParityCases.Settings with { Provider = AIProvider.BuiltIn };
        ChatRequest Prewarm(string text) =>
            new RequestFactory(settings, new ContextLibrary([new ContextDocument("a.md", text)])).AnswerPrewarm()!;
        var key = LocalModelServer.PromptKey("m", Prewarm("Acme makes medicines."));
        Assert.Matches("^context-[0-9a-f]{16}$", key);
        Assert.Equal(key, LocalModelServer.PromptKey("m", Prewarm("Acme makes medicines.")));
        Assert.NotEqual(key, LocalModelServer.PromptKey("m", Prewarm("Acme makes vaccines.")));
        Assert.NotEqual(key, LocalModelServer.PromptKey("other", Prewarm("Acme makes medicines.")));
        // The transcript and question come after the context, so they do not change the name.
        var answer = new RequestFactory(settings, new ContextLibrary([new ContextDocument("a.md", "Acme makes medicines.")]))
            .Answer(ParityCases.Segments[..2], "What does Acme do?");
        Assert.Equal(key, LocalModelServer.PromptKey("m", answer));
    }

    [Fact]
    public async Task AReadingOfTheContextIsSavedAndLoadedInTheNextMeeting()
    {
        if (Executable is not { } executable) return;
        var tiny = BuiltInModels.Find(BuiltInModels.TestId);
        var modelPath = await BuiltInModels.DownloadAsync(tiny, folder: WhisperTests.ModelFolder);
        var folder = Directory.CreateTempSubdirectory("undertone-llama").FullName;
        var log = Path.Combine(folder, "local-model.log");
        var cache = Path.Combine(folder, "cache");
        var settings = ParityCases.Settings with { Provider = AIProvider.BuiltIn, BuiltInModel = tiny.Id, BuiltInContextCharacters = 2_000 };
        var factory = new RequestFactory(settings, new ContextLibrary([new ContextDocument("a.md", "Acme makes medicines and vaccines.")]));
        var prewarm = factory.AnswerPrewarm()!;

        await using (var first = new LocalModelServer(executable, modelPath, tiny, log, cache))
        {
            var key = first.KeyFor(prewarm);
            Assert.False(first.HasSaved(key));
            var client = new LlmClient(AIProvider.BuiltIn, null, first.BaseUrl, null, localReady: first.WaitReadyAsync, promptCache: first);
            await client.PrewarmAsync(prewarm);
            Assert.True(first.HasSaved(key));
        }

        // A new server, as in the next meeting, loads the saved reading instead of reading again.
        await using var second = new LocalModelServer(executable, modelPath, tiny, Path.Combine(folder, "second.log"), cache);
        await second.WaitReadyAsync();
        Assert.True(await second.RestoreAsync(second.KeyFor(prewarm)));
        Assert.Contains("Loaded the saved reading", File.ReadAllText(Path.Combine(folder, "second.log")));
        var reply = await new LlmClient(AIProvider.BuiltIn, null, second.BaseUrl, null, localReady: second.WaitReadyAsync, promptCache: second)
            .RunAsync(factory.Answer(ParityCases.Segments[..2], "What does Acme do?") with { MaxTokens = 8 }, TimeSpan.FromMinutes(2));
        Assert.NotEmpty(reply.Text);

        // Only the newest few readings are kept.
        for (var i = 0; i < LocalModelServer.SavedReadingsKept + 1; i++) await second.SaveAsync($"context-{i:0000000000000000}");
        Assert.Equal(LocalModelServer.SavedReadingsKept, Directory.GetFiles(cache, "context-*.bin").Length);
        Assert.False(await second.RestoreAsync("context-ffffffffffffffff"));
    }

    [Fact]
    public async Task AMissingModelFileGivesAPlainMessage()
    {
        if (Executable is not { } executable) return;
        var log = Path.Combine(Directory.CreateTempSubdirectory("undertone-llama").FullName, "local-model.log");
        await using var server = new LocalModelServer(executable, "/no/such/model.gguf", BuiltInModels.Find(BuiltInModels.TestId), log);
        var client = new LlmClient(AIProvider.BuiltIn, null, server.BaseUrl, null, localReady: server.WaitReadyAsync);
        var error = await Assert.ThrowsAsync<LlmException>(() =>
            client.RunAsync(new ChatRequest { Model = "x", Instructions = "x", User = "x", MaxTokens = 4 }, TimeSpan.FromSeconds(60)));
        Assert.Contains("stopped while loading", error.Message);
    }
}
