using Undertone.Core;
using Undertone.Engine.AI;
using Undertone.Engine.Audio;
using Undertone.Engine.Speech;
using Undertone.Engine.Storage;

namespace Undertone.Engine.Meeting;

public enum MeetingPhase { Starting, Recording, Stopping, Finished, Failed }

/// <summary>Everything the live panel shows, read at one moment.</summary>
public sealed record SessionSnapshot(
    MeetingPhase Phase,
    string? Error,
    double Elapsed,
    IReadOnlyList<Segment> Segments,
    IReadOnlyList<LiveCard> Cards,
    IReadOnlyDictionary<Speaker, float> Levels,
    IReadOnlySet<Speaker> Hearing,
    long Version);

/// <summary>
/// One meeting being recorded: audio in, transcript, live cards. The same
/// steps as the Mac app's MeetingSession. All methods are safe to call from
/// any thread; <see cref="Changed"/> is raised on a background thread.
/// </summary>
public sealed class MeetingSession : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly UndertoneSettings settings;
    private readonly RequestFactory factory;
    private readonly Glossary glossary;
    private readonly LlmClient client;
    private readonly QuestionDetector detector;
    private readonly bool aiEnabled;
    private readonly SpeechWorker worker;
    private readonly IAudioSource microphone;
    private readonly IAudioSource? callAudio;
    private readonly Func<DateTimeOffset> clock;
    private readonly string prompt;
    private readonly IVoicePrinter? voices;
    private readonly string? aiOffNotice;
    private readonly bool localModel;

    private readonly Dictionary<Speaker, TranscriptionChannel> channels = [];
    private readonly Dictionary<Speaker, double> offsets = [];
    private readonly Transcript transcript = new();
    private readonly List<LiveCard> cards = [];
    private readonly HashSet<string> explained = [];
    private readonly ExplainScheduler explainScheduler;
    private readonly AutoAnswerPolicy autoAnswer = new();
    private readonly Dictionary<Guid, CancellationTokenSource> answerTasks = [];
    private readonly CancellationTokenSource lifetime = new();
    // Voices, for each channel that hears other people: who spoke each phrase.
    private readonly Dictionary<Speaker, VoiceClusterer> clusterers = [];
    private readonly Dictionary<Speaker, List<Guid>> voicedPhrases = [];
    private readonly Dictionary<Guid, int> liveVoices = [];
    private Timer? timer;
    private bool explainRunning;
    private CancellationTokenSource? explainCancel;
    private DateTimeOffset lastWarmCall = DateTimeOffset.MinValue;
    private DateTimeOffset lastSave;
    private MeetingPhase phase = MeetingPhase.Starting;
    private string? error;
    private long version;

    /// <param name="aiEnabled">False when the AI cannot be used (no API key, or the model is not downloaded): the transcript and glossary cards still work, but nothing is sent to an AI automatically.</param>
    /// <param name="callAudio">The computer's sound, for online meetings.</param>
    /// <param name="voices">Voice prints, to tell different people apart. Null leaves "Them" and "Room" as they are.</param>
    /// <param name="aiOffNotice">What to say when <paramref name="aiEnabled"/> is false.</param>
    /// <param name="clock">Only for tests.</param>
    public MeetingSession(MeetingMode mode, string folder, UndertoneSettings settings, ContextLibrary library, Glossary glossary,
        LlmClient client, bool aiEnabled, ISpeechRecognizer recognizer, IAudioSource microphone, IAudioSource? callAudio,
        Func<DateTimeOffset>? clock = null, IVoicePrinter? voices = null, string? aiOffNotice = null)
    {
        this.voices = settings.SeparateVoices ? voices : null;
        this.aiOffNotice = aiOffNotice;
        localModel = settings.Provider.IsLocal();
        // A model on this computer is slower and shares the processor with
        // speech recognition, so it looks for words to explain less often.
        explainScheduler = localModel ? new ExplainScheduler(minInterval: 45, minNewWords: 40) : new ExplainScheduler();
        Mode = mode;
        Folder = folder;
        this.settings = settings;
        factory = new RequestFactory(settings, library);
        this.glossary = glossary;
        this.client = client;
        detector = new QuestionDetector(settings.UserName);
        this.aiEnabled = aiEnabled;
        this.microphone = microphone;
        this.callAudio = mode == MeetingMode.Online ? callAudio : null;
        this.clock = clock ?? (() => DateTimeOffset.Now);
        StartedAt = this.clock();
        lastSave = StartedAt;
        prompt = SpeechFilter.Prompt(settings.Company, glossary);
        worker = new SpeechWorker(recognizer);
        worker.FallingBehind += () => AddNotice(
            "Speech recognition is falling behind, so the transcript is running late. Pick a faster speech model in Settings, under Meetings.");
        worker.Failed += message => AddNotice($"Speech recognition stopped: {message}");
    }

    public Guid Id { get; } = Guid.NewGuid();
    public MeetingMode Mode { get; }
    public string Folder { get; }
    public DateTimeOffset StartedAt { get; }

    /// <summary>Raised (on a background thread) whenever anything changes.</summary>
    public event Action? Changed;

    public double Now => (clock() - StartedAt).TotalSeconds;

    public MeetingPhase Phase
    {
        get
        {
            lock (gate) return phase;
        }
    }

    public bool IsActive => Phase is MeetingPhase.Starting or MeetingPhase.Recording;

    public SessionSnapshot Snapshot()
    {
        lock (gate)
        {
            var levels = channels.ToDictionary(c => c.Key, c => c.Value.Level);
            var hearing = channels.Where(c => c.Value.HearingSpeech).Select(c => c.Key).ToHashSet();
            return new SessionSnapshot(phase, error, Now, transcript.Segments.ToList(), cards.ToList(), levels, hearing, version);
        }
    }

    // Start

    public Task StartAsync() => Task.Run(() =>
    {
        try
        {
            StartAudio();
            lock (gate) phase = MeetingPhase.Recording;
            timer = new Timer(_ => Tick(), null, 500, 500);
            WarmUp();
            if (settings.ReminderToTellPeople) AddNotice("Recording. Let everyone know you are taking notes.");
            if (!aiEnabled) AddNotice(aiOffNotice ?? "No Claude API key yet, so the transcript is recorded but there are no live answers. Add a key in Settings.");
            Notify();
        }
        catch (Exception e)
        {
            StopSources();
            lock (gate)
            {
                phase = MeetingPhase.Failed;
                error = e.Message;
            }
            Notify();
        }
    });

    private void StartAudio()
    {
        var micSpeaker = Mode.MicrophoneSpeaker();
        var micChannel = MakeChannel(micSpeaker);
        microphone.Samples += (samples, rate) => micChannel.Append(samples, rate);
        microphone.Stopped += reason => AddNotice($"The microphone stopped: {reason}");
        try
        {
            microphone.Start();
        }
        catch (Exception e)
        {
            throw new InvalidOperationException($"Could not open the microphone ({microphone.Name}): {e.Message}", e);
        }
        lock (gate)
        {
            channels[micSpeaker] = micChannel;
            offsets[micSpeaker] = Now;
        }

        if (callAudio is null) return;
        var themChannel = MakeChannel(Speaker.Them);
        callAudio.Samples += (samples, rate) => themChannel.Append(samples, rate);
        callAudio.Stopped += reason => AddNotice($"Computer audio stopped: {reason} Only your microphone is being recorded now.");
        try
        {
            callAudio.Start();
            lock (gate)
            {
                channels[Speaker.Them] = themChannel;
                offsets[Speaker.Them] = Now;
            }
        }
        catch (Exception e)
        {
            themChannel.Dispose();
            AddNotice($"Only your microphone is being recorded. Could not record the computer's sound: {e.Message}");
        }
    }

    private TranscriptionChannel MakeChannel(Speaker speaker)
    {
        var audioFile = settings.SaveAudio ? Path.Combine(Folder, $"audio-{speaker.RawValue()}.wav") : null;
        // Your own microphone on a call is only you; the others can be told apart.
        var printer = speaker == Speaker.Me ? null : voices;
        return new TranscriptionChannel(speaker, worker, prompt, Receive, audioFile, printer);
    }

    // Transcript

    private void Receive(SpeechPiece piece)
    {
        Segment segment;
        lock (gate)
        {
            if (phase is not (MeetingPhase.Recording or MeetingPhase.Stopping) || piece.Text.Length == 0) return;
            var offset = offsets.GetValueOrDefault(piece.Speaker);
            segment = new Segment(piece.Speaker, offset + piece.Start, offset + piece.End, piece.Text);
            if (piece.Print is { } print) segment = PlaceVoice(segment, print, piece.SpeechSeconds);
            // Audio time can run ahead of the clock if a source skipped quiet.
            var current = Now;
            if (segment.End > current + 1)
            {
                var length = Math.Max(0, segment.End - segment.Start);
                segment = segment with { End = current, Start = Math.Max(0, current - length) };
            }

            if (settings.EchoFilter && Mode == MeetingMode.Online)
            {
                if (segment.Speaker == Speaker.Me)
                {
                    var theirs = transcript.Segments.Where(s => s.Speaker == Speaker.Them).ToList();
                    if (EchoFilter.IsLikelyEcho(segment, theirs)) return;
                }
                else if (segment.Speaker == Speaker.Them)
                {
                    var heard = segment;
                    transcript.RemoveAll(s => s.Speaker == Speaker.Me && EchoFilter.IsLikelyEcho(s, [heard]));
                }
            }
            transcript.Append(segment);
            version++;
        }
        AfterNewSegment(segment);
        Notify();
    }

    /// <summary>
    /// Works out whose voice a phrase is. Labels only appear once a second
    /// voice is heard on the channel; then the earlier phrases get theirs too.
    /// Called with the lock held.
    /// </summary>
    private Segment PlaceVoice(Segment segment, float[] print, double seconds)
    {
        if (!clusterers.TryGetValue(segment.Speaker, out var clusterer))
        {
            clusterer = new VoiceClusterer();
            clusterers[segment.Speaker] = clusterer;
            voicedPhrases[segment.Speaker] = [];
        }
        var before = clusterer.VoiceCount;
        var voice = clusterer.Assign(print, seconds);
        voicedPhrases[segment.Speaker].Add(segment.Id);
        liveVoices[segment.Id] = voice;
        if (clusterer.VoiceCount < 2) return segment;
        if (before < 2)
        {
            var speaker = segment.Speaker;
            transcript.Update(s => s.Speaker == speaker && liveVoices.TryGetValue(s.Id, out var v) ? s with { Voice = v } : s);
        }
        return segment with { Voice = voice };
    }

    /// <summary>
    /// With the whole meeting heard, each phrase is placed again, which fixes
    /// most early mistakes. A channel where only one voice was heard keeps its
    /// plain name. Called with the lock held.
    /// </summary>
    private void SettleVoices()
    {
        foreach (var (speaker, clusterer) in clusterers)
        {
            var labels = clusterer.Settle();
            var ids = voicedPhrases[speaker];
            var final = new Dictionary<Guid, int>();
            for (var i = 0; i < ids.Count && i < labels.Count; i++) final[ids[i]] = labels[i];
            var several = labels.Distinct().Count() > 1;
            transcript.Update(s => s.Speaker == speaker && final.TryGetValue(s.Id, out var v) ? s with { Voice = several ? v : null } : s);
        }
        version++;
    }

    private void AfterNewSegment(Segment segment)
    {
        bool answer;
        lock (gate)
        {
            if (phase != MeetingPhase.Recording) return;
            if (settings.Explainers && segment.Speaker.IsOtherPeople())
            {
                foreach (var entry in glossary.Matches(segment.Text, explained).Take(2))
                {
                    explained.Add(entry.Id);
                    Insert(new LiveCard { Kind = CardKind.Glossary, Title = entry.Term, Body = entry.Explanation, At = Now });
                }
            }
            answer = aiEnabled && settings.AutoAnswer && autoAnswer.ShouldAnswer(segment, detector, Now);
        }
        if (answer) StartAnswer(segment.Text);
        MaybeExplain();
    }

    // Answers

    /// <summary>Answers the latest question (or the one you typed) using the company context.</summary>
    public void AnswerNow(string? typed = null)
    {
        string? question;
        lock (gate)
        {
            if (phase is not (MeetingPhase.Recording or MeetingPhase.Finished)) return;
            autoAnswer.NoteManualAnswer(Now);
            question = string.IsNullOrWhiteSpace(typed) ? LatestQuestion() : typed.Trim();
        }
        StartAnswer(question, typed: !string.IsNullOrWhiteSpace(typed));
    }

    /// <summary>The most recent thing other people said that sounds like a question.</summary>
    private string? LatestQuestion() =>
        transcript.Tail(120, Now).Where(s => s.Speaker.IsOtherPeople()).LastOrDefault(s => detector.IsQuestion(s.Text))?.Text;

    private void StartAnswer(string? question, bool typed = false)
    {
        ChatRequest request;
        LiveCard card;
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        lock (gate)
        {
            // On this computer an explanation would slow the answer down: the answer comes first.
            if (localModel) explainCancel?.Cancel();
            var recent = transcript.Tail(240, Now);
            if (recent.Count < 6) recent = transcript.Last(12);
            request = factory.Answer(recent, question);
            var title = question ?? "What was just said";
            card = new LiveCard
            {
                Kind = CardKind.Answer,
                Title = typed ? $"You asked: {title}" : title,
                Status = CardStatus.Streaming,
                At = Now,
                Model = request.Model,
            };
            Insert(card);
            answerTasks[card.Id] = cancel;
            lastWarmCall = clock();
        }
        Notify();

        var id = card.Id;
        _ = Task.Run(async () =>
        {
            try
            {
                var reply = await client.RunAsync(request, TimeSpan.FromSeconds(localModel ? 180 : 60),
                    text => Update(id, c => c with { Body = c.Body + text }), cancel.Token);
                Update(id, c => c with
                {
                    Status = CardStatus.Done,
                    FirstWordAfter = reply.FirstTextAfter?.TotalSeconds,
                    Body = c.Body.Length == 0 ? reply.Text : c.Body,
                });
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                // Dismissed or stopped.
            }
            catch (Exception e)
            {
                Update(id, c => c with { Status = CardStatus.Failed, Error = e.Message });
            }
            finally
            {
                lock (gate) answerTasks.Remove(id);
                cancel.Dispose();
            }
        });
    }

    // Explainers

    private void MaybeExplain()
    {
        ChatRequest request;
        CancellationTokenSource cancel;
        lock (gate)
        {
            if (!aiEnabled || !settings.Explainers || explainRunning || phase != MeetingPhase.Recording) return;
            if (localModel && answerTasks.Count > 0) return;
            if (!explainScheduler.ShouldRun(Now, transcript)) return;
            var fresh = explainScheduler.NewSegments(transcript);
            explainScheduler.MarkRun(Now, fresh);
            if (fresh.Count == 0) return;
            var firstNew = fresh[0];
            var earlier = transcript.Segments.Where(s => s.Start < firstNew.Start).TakeLast(10).ToList();
            var already = cards.Where(c => c.Kind is CardKind.Explainer or CardKind.Glossary).Select(c => c.Title).ToList();
            request = factory.Explain(earlier, fresh, already);
            explainRunning = true;
            cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            explainCancel = cancel;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var reply = await client.RunAsync(request, TimeSpan.FromSeconds(localModel ? 120 : 45), cancellationToken: cancel.Token);
                AddExplainers(ExplainerParser.Parse(reply.VisibleText));
            }
            catch (Exception)
            {
                // Explainers are a bonus: a failed or stopped one is skipped quietly.
            }
            finally
            {
                lock (gate)
                {
                    explainRunning = false;
                    if (explainCancel == cancel) explainCancel = null;
                }
                cancel.Dispose();
            }
        });
    }

    private void AddExplainers(List<ExplainerCard> found)
    {
        lock (gate)
        {
            foreach (var item in found.Take(3))
            {
                var key = item.Term.ToLowerInvariant();
                if (item.Term.Length == 0 || !explained.Add(key)) continue;
                Insert(new LiveCard { Kind = CardKind.Explainer, Title = item.Term, Body = item.PlainEnglish, Detail = item.CompanyLink, At = Now });
            }
        }
        Notify();
    }

    // Cards

    private void Insert(LiveCard card)
    {
        cards.Insert(0, card);
        if (cards.Count > 80) cards.RemoveRange(80, cards.Count - 80);
        version++;
    }

    private void Update(Guid id, Func<LiveCard, LiveCard> change)
    {
        lock (gate)
        {
            var index = cards.FindIndex(c => c.Id == id);
            if (index < 0) return;
            cards[index] = change(cards[index]);
            version++;
        }
        Notify();
    }

    public void AddNotice(string text)
    {
        lock (gate) Insert(new LiveCard { Kind = CardKind.Notice, Title = text, At = Now });
        Notify();
    }

    public void Dismiss(Guid id)
    {
        lock (gate)
        {
            if (answerTasks.Remove(id, out var cancel)) cancel.Cancel();
            cards.RemoveAll(c => c.Id == id);
            version++;
        }
        Notify();
    }

    // Timer, warm-up and autosave

    private void Tick()
    {
        bool warm = false, save = false;
        List<(TranscriptionChannel Channel, double Offset)> open;
        lock (gate)
        {
            if (phase != MeetingPhase.Recording) return;
            // Claude keeps the cached company context for five minutes;
            // refresh it so a question late in a quiet meeting is still fast.
            if ((clock() - lastWarmCall).TotalSeconds > 240) warm = true;
            if ((clock() - lastSave).TotalSeconds > 30)
            {
                lastSave = clock();
                save = true;
            }
            open = channels.Values.Select(c => (c, offsets.GetValueOrDefault(c.Speaker))).ToList();
            version++;
        }
        var now = Now;
        foreach (var (channel, offset) in open) channel.CatchUp(now - offset);
        MaybeExplain();
        if (warm) WarmUp();
        if (save) SaveQuietly();
        Notify();
    }

    private void WarmUp()
    {
        lock (gate) lastWarmCall = clock();
        if (!aiEnabled) return;
        if (factory.AnswerPrewarm() is { } answer) _ = Task.Run(() => client.PrewarmAsync(answer, lifetime.Token));
        if (settings.Explainers && settings.Provider == AIProvider.Claude && factory.SendsWholeLibrary)
        {
            var explain = factory.Explain([], [], []) with { JsonSchema = null };
            _ = Task.Run(() => client.PrewarmAsync(explain, lifetime.Token));
        }
    }

    private void SaveQuietly()
    {
        try
        {
            MeetingStore.Save(Record(), Folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The next autosave or the final save will try again.
        }
    }

    // Stop

    /// <summary>
    /// Stops recording, waits for the speech model to finish the last
    /// phrases, saves the transcript and returns the record.
    /// </summary>
    public async Task<MeetingRecord> StopAsync()
    {
        List<TranscriptionChannel> open;
        lock (gate)
        {
            if (phase is not (MeetingPhase.Recording or MeetingPhase.Starting)) return Record();
            phase = MeetingPhase.Stopping;
            open = channels.Values.ToList();
        }
        Notify();
        timer?.Dispose();
        timer = null;
        StopSources();
        // A slow computer may still be working through earlier phrases.
        var wait = TimeSpan.FromSeconds(Math.Clamp(worker.BacklogSeconds * 2 + 10, 10, 120));
        await Task.WhenAll(open.Select(c => c.FinishAsync(wait)));
        lock (gate)
        {
            SettleVoices();
            phase = MeetingPhase.Finished;
            EndedAt = clock();
        }
        var record = Record();
        SaveQuietly();
        Notify();
        return record;
    }

    private void StopSources()
    {
        try
        {
            microphone.Stop();
        }
        catch (Exception)
        {
            // Already stopped.
        }
        try
        {
            callAudio?.Stop();
        }
        catch (Exception)
        {
            // Already stopped.
        }
    }

    public DateTimeOffset? EndedAt { get; private set; }

    public MeetingRecord Record(string title = "Meeting")
    {
        lock (gate)
        {
            return new MeetingRecord
            {
                Id = Id,
                Title = title,
                StartedAt = StartedAt,
                EndedAt = phase == MeetingPhase.Finished ? EndedAt ?? clock() : null,
                Mode = Mode,
                Segments = transcript.Segments.ToList(),
                Cards = cards.Where(c => c.Kind != CardKind.Notice).Reverse()
                    .Select(c => new SavedCard(c.KindName, c.Title, c.Kind == CardKind.Answer ? ModelText.Visible(c.Body) : c.Body, c.At))
                    .ToList(),
            };
        }
    }

    private void Notify() => Changed?.Invoke();

    public async ValueTask DisposeAsync()
    {
        timer?.Dispose();
        StopSources();
        await lifetime.CancelAsync();
        lock (gate)
        {
            foreach (var channel in channels.Values) channel.Dispose();
        }
        microphone.Dispose();
        callAudio?.Dispose();
        await worker.DisposeAsync();
        lifetime.Dispose();
    }
}
