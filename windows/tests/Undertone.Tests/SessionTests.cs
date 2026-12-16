using System.Net;
using Undertone.Core;
using Undertone.Engine.AI;
using Undertone.Engine.Audio;
using Undertone.Engine.Meeting;
using Undertone.Engine.Storage;

namespace Undertone.Tests;

/// <summary>
/// A whole meeting, start to finish, with a recording for the other side of
/// the call, a stand-in speech model and a fake Claude server.
/// </summary>
[Collection("FeatureBlocks")]
public class SessionTests
{
    private static readonly ContextLibrary Library = new(ParityCases.Documents);
    private static readonly Glossary Glossary = Glossary.From(Library.Documents);

    private sealed class Silence : IAudioSource
    {
        public string Name => "Silent microphone";
        public event Action<float[], int>? Samples;
        public event Action<string>? Stopped;
        public bool Started { get; private set; }
        public void Start() => Started = true;
        public void Stop() => Started = false;
        public void Dispose() { }
        public void Fail(string reason) => Stopped?.Invoke(reason);
        public void Send(float[] samples) => Samples?.Invoke(samples, 16_000);
    }

    private static async Task<bool> Eventually(Func<bool> condition, double seconds = 10)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            if (condition()) return true;
            await Task.Delay(50);
        }
        return condition();
    }

    [Fact]
    public async Task AQuestionFromTheCallIsTranscribedAndAnswered()
    {
        FeatureBlocks.Shared.Clear();
        var server = new FakeServer(request =>
        {
            var system = request.Body["system"]?.ToJsonString() ?? "";
            if (request.Body["max_tokens"]?.GetValue<int>() == 0) return FakeServer.Json("""{"id":"msg_0","type":"message","role":"assistant","model":"claude-opus-5-5","content":[],"stop_reason":"max_tokens","usage":{"input_tokens":1,"output_tokens":0}}""");
            if (system.Contains("explain", StringComparison.OrdinalIgnoreCase) && !system.Contains("SAY:", StringComparison.Ordinal))
                return FakeServer.ClaudeStream("""[{"term":"Bridging study","plain_english":"An extra study for a new region.","company_link":"Planned for Japan next spring."}]""");
            return FakeServer.ClaudeStream("SAY: It is planned for next spring.\n- The Japan programme needs it.");
        });
        var client = new LlmClient(AIProvider.Claude, "test-key", "", null, new HttpClient(server));
        var folder = Directory.CreateTempSubdirectory("undertone-meeting").FullName;
        var microphone = new Silence();
        var call = new WavFileSource(WhisperTests.Recording);
        var said = new[] { "Alex, when is the bridging study for the gut microbiome work planned?" };
        var recognizer = new FakeRecognizer(i => i < said.Length ? said[i] : "");

        await using var session = new MeetingSession(MeetingMode.Online, folder, ParityCases.Settings, Library, Glossary,
            client, aiEnabled: true, recognizer, microphone, call);
        await session.StartAsync();
        Assert.Equal(MeetingPhase.Recording, session.Phase);
        Assert.True(microphone.Started);
        await call.Completion;

        Assert.True(await Eventually(() => session.Snapshot().Segments.Count == 1), "the phrase was not transcribed");
        var segment = session.Snapshot().Segments[0];
        Assert.Equal(Speaker.Them, segment.Speaker);
        Assert.Equal(said[0], segment.Text);

        // The question was spotted and answered without pressing anything.
        Assert.True(await Eventually(() => session.Snapshot().Cards.Any(c => c.Kind == CardKind.Answer && c.Status == CardStatus.Done)),
            "no answer card finished");
        var answer = session.Snapshot().Cards.First(c => c.Kind == CardKind.Answer);
        Assert.Equal(said[0], answer.Title);
        Assert.Equal("It is planned for next spring.", answer.AnswerParts.Say);
        Assert.Equal("claude-opus-5-5", answer.Model);

        // Words from the glossary are explained straight away, with no AI call.
        var glossaryCards = session.Snapshot().Cards.Where(c => c.Kind == CardKind.Glossary).Select(c => c.Title).ToList();
        Assert.Contains("Gut microbiome", glossaryCards);
        Assert.Contains("Bridging study", glossaryCards);
        Assert.Contains(session.Snapshot().Cards, c => c.Kind == CardKind.Notice && c.Title.StartsWith("Recording.", StringComparison.Ordinal));

        // A question typed into the panel.
        session.AnswerNow("What does NPS mean?");
        Assert.True(await Eventually(() => session.Snapshot().Cards.Count(c => c.Kind == CardKind.Answer && c.Status == CardStatus.Done) == 2));
        Assert.Equal("You asked: What does NPS mean?", session.Snapshot().Cards.First(c => c.Kind == CardKind.Answer).Title);

        var record = await session.StopAsync();
        Assert.Equal(MeetingPhase.Finished, session.Phase);
        Assert.NotNull(record.EndedAt);
        Assert.Single(record.Segments);
        Assert.DoesNotContain(record.Cards, c => c.Kind == "notice");
        Assert.Equal("answer", record.Cards.First(c => c.Kind == "answer").Kind);
        Assert.True(File.Exists(Path.Combine(folder, MeetingStore.RecordFile)));
        Assert.Contains(said[0], File.ReadAllText(Path.Combine(folder, MeetingStore.TranscriptFile)));

        // Every Claude call sent the same company context and the answers used fast mode.
        var answers = server.Requests.Where(r => r.Body["model"]?.GetValue<string>() == "claude-opus-5-5" && r.Body["max_tokens"]?.GetValue<int>() > 0).ToList();
        Assert.Equal(2, answers.Count);
        Assert.All(answers, r => Assert.Equal("fast", r.Body["speed"]?.GetValue<string>()));
    }

    [Fact]
    public async Task WithoutAKeyNothingIsSentButTheTranscriptStillWorks()
    {
        FeatureBlocks.Shared.Clear();
        var server = new FakeServer(_ => FakeServer.Error(HttpStatusCode.Unauthorized, "should not be called"));
        var client = new LlmClient(AIProvider.Claude, null, "", null, new HttpClient(server));
        var folder = Directory.CreateTempSubdirectory("undertone-meeting").FullName;
        var microphone = new Silence();
        var recognizer = new FakeRecognizer(_ => "What is a bridging study?");

        await using var session = new MeetingSession(MeetingMode.InPerson, folder, ParityCases.Settings, Library, Glossary,
            client, aiEnabled: false, recognizer, microphone, callAudio: new Silence());
        await session.StartAsync();
        var tone = new float[16_000 * 2];
        for (var i = 0; i < tone.Length; i++) tone[i] = (float)(0.3 * Math.Sin(i * 0.2));
        microphone.Send(new float[8_000]);
        microphone.Send(tone);
        microphone.Send(new float[16_000]);
        Assert.True(await Eventually(() => session.Snapshot().Segments.Count == 1));
        Assert.Equal(Speaker.Room, session.Snapshot().Segments[0].Speaker);
        Assert.Contains(session.Snapshot().Cards, c => c.Kind == CardKind.Glossary && c.Title == "Bridging study");
        Assert.Contains(session.Snapshot().Cards, c => c.Kind == CardKind.Notice && c.Title.StartsWith("No Claude API key", StringComparison.Ordinal));

        microphone.Fail("unplugged");
        Assert.Contains(session.Snapshot().Cards, c => c.Title == "The microphone stopped: unplugged");

        var record = await session.StopAsync();
        Assert.Empty(server.Requests);
        Assert.Equal(MeetingMode.InPerson, record.Mode);
        Assert.Throws<LlmException>(() =>
            MeetingNotes.WriteAsync(record, folder, ParityCases.Settings, Library, client, aiReady: false).GetAwaiter().GetResult());
    }

    [Fact]
    public async Task NotesAreWrittenSavedAndTheFolderIsNamedAfterTheMeeting()
    {
        FeatureBlocks.Shared.Clear();
        const string notes = "# Bridging study plan\n\n## Summary\nWe agreed the timeline.\n\n## Action plan\n- [ ] **Alex:** draft the data plan (Friday)\n- [ ] **Priya:** confirm the budget\n\n## Open questions\n- Which sites?\n";
        var server = new FakeServer(_ => FakeServer.ClaudeStream(notes));
        var client = new LlmClient(AIProvider.Claude, "test-key", "", null, new HttpClient(server));
        var root = Directory.CreateTempSubdirectory("undertone-meetings").FullName;
        var folder = MeetingStore.CreateFolder(root, ParityCases.StartedAt);
        var record = new MeetingRecord
        {
            Title = "Meeting",
            StartedAt = ParityCases.StartedAt,
            EndedAt = ParityCases.StartedAt.AddMinutes(30),
            Mode = MeetingMode.Online,
            Segments = ParityCases.Segments,
        };
        MeetingStore.Save(record, folder);

        var streamed = new List<string>();
        var written = await MeetingNotes.WriteAsync(record, folder, ParityCases.Settings, Library, client, aiReady: true, streamed.Add);

        Assert.Equal(notes.TrimEnd(), written.Markdown);
        Assert.NotEmpty(streamed);
        Assert.Equal("Bridging study plan", written.Record.Title);
        Assert.Equal("claude-opus-5-5", written.Record.NotesModel);
        Assert.EndsWith("Bridging study plan", Path.GetFileName(written.Folder));
        Assert.False(Directory.Exists(folder));
        Assert.Equal(written.Markdown, MeetingStore.Notes(written.Folder));
        Assert.Equal("Bridging study plan", MeetingStore.Load(written.Folder)!.Title);
        Assert.Equal("- [ ] **Alex:** draft the data plan (Friday)\n- [ ] **Priya:** confirm the budget", MeetingNotes.ActionPlan(notes));
        Assert.Equal("Just text.", MeetingNotes.ActionPlan("Just text."));

        var recent = Assert.Single(MeetingStore.Recent(root));
        Assert.Equal("Bridging study plan", recent.Title);
        Assert.True(recent.HasNotes);

        var empty = await MeetingNotes.WriteAsync(record with { Segments = [] }, written.Folder, ParityCases.Settings, Library, client, aiReady: true);
        Assert.Equal(MeetingNotes.NothingTranscribed, empty.Markdown);
    }
}
