using Undertone.Core;
using Undertone.Engine.Audio;
using Undertone.Engine.Speech;

namespace Undertone.Tests;

public class SpeechChunkerTests
{
    private static float[] Noise(double seconds, double decibels, int seed = 1)
    {
        var random = new Random(seed);
        var amplitude = Math.Pow(10, decibels / 20) * Math.Sqrt(3);
        var samples = new float[(int)(seconds * SpeechChunker.SampleRate)];
        for (var i = 0; i < samples.Length; i++) samples[i] = (float)((random.NextDouble() * 2 - 1) * amplitude);
        return samples;
    }

    private static float[] Join(params float[][] parts) => parts.SelectMany(p => p).ToArray();

    [Fact]
    public void OnePhraseBetweenPausesBecomesOneChunk()
    {
        var chunker = new SpeechChunker();
        var audio = Join(Noise(1, -65), Noise(2, -20, 2), Noise(1.5, -65, 3));
        var chunks = chunker.Push(audio);
        chunks.AddRange(chunker.Flush());

        var chunk = Assert.Single(chunks);
        Assert.InRange(chunk.Start, 0.6, 1.0);           // 0.3 s lead-in before the speech at 1 s
        Assert.InRange(chunk.Duration, 2.3, 2.7);        // the speech plus a little quiet each side
        Assert.InRange(chunk.SpeechSeconds, 1.9, 2.1);
    }

    [Fact]
    public void ClicksAreNotSpeech()
    {
        var chunker = new SpeechChunker();
        var chunks = chunker.Push(Join(Noise(1, -65), Noise(0.15, -15, 2), Noise(2, -65, 3)));
        chunks.AddRange(chunker.Flush());
        Assert.Empty(chunks);
    }

    [Fact]
    public void LongSpeechIsCutIntoPiecesOfAtMostTwelveSeconds()
    {
        var chunker = new SpeechChunker();
        var chunks = chunker.Push(Join(Noise(0.5, -65), Noise(30, -20, 2)));
        chunks.AddRange(chunker.Flush());
        Assert.Equal(3, chunks.Count);
        Assert.All(chunks, c => Assert.True(c.Duration <= 12.01, $"{c.Duration} s"));
        // No audio is sent twice.
        for (var i = 1; i < chunks.Count; i++)
        {
            Assert.True(chunks[i].Start >= chunks[i - 1].Start + chunks[i - 1].Duration - 0.001);
        }
    }

    [Fact]
    public void SteadyBackgroundNoiseIsNotSpeech()
    {
        var chunker = new SpeechChunker();
        // A loud fan, then someone talking over it.
        var chunks = chunker.Push(Join(Noise(6, -35), Join(Noise(2, -18, 2)), Noise(2, -35, 3)));
        chunks.AddRange(chunker.Flush());
        var chunk = Assert.Single(chunks);
        Assert.InRange(chunk.Start, 5.5, 6.0);
    }

    [Fact]
    public void ShortPhrasesArePaddedToOverOneSecond()
    {
        var chunker = new SpeechChunker();
        var chunks = chunker.Push(Join(Noise(1, -65), Noise(0.5, -20, 2), Noise(1.5, -65, 3)));
        var chunk = Assert.Single(chunks);
        Assert.True(chunk.Duration >= 1.1);
    }
}

public class SpeechFilterTests
{
    [Theory]
    [InlineData("[BLANK_AUDIO]")]
    [InlineData(" (music playing) ")]
    [InlineData("*coughs*")]
    [InlineData("♪♪")]
    [InlineData("Subtitles by the Amara.org community")]
    public void InventedTextIsDropped(string text) => Assert.Null(SpeechFilter.Clean(text, 3, 0.9f));

    [Fact]
    public void ThankYouOnABriefSoundIsDroppedButKeptWhenClearlySaid()
    {
        Assert.Null(SpeechFilter.Clean(" Thank you.", 0.5, 0.9f));
        Assert.Null(SpeechFilter.Clean("Thank you.", 2, 0.3f));
        Assert.Equal("Thank you.", SpeechFilter.Clean("Thank you.", 1.5, 0.8f));
    }

    [Fact]
    public void RepeatsAreCollapsed()
    {
        Assert.Equal("So we can ship it on Friday.", SpeechFilter.Clean("So we can we can we can ship it on Friday.", 4, 0.8f));
        Assert.Equal("Yes.", SpeechFilter.CollapseRepeats("yes yes Yes."));
        Assert.Equal("yes yes", SpeechFilter.CollapseRepeats("yes yes"));
    }

    [Fact]
    public void ThePromptReadBackIsDropped()
    {
        var prompt = "A meeting at Acme. Words used: Acme, gut microbiome, bridging study, NPS.";
        Assert.Null(SpeechFilter.Clean("Words used: Acme, gut microbiome", 3, 0.8f, prompt));
        Assert.Equal("The gut microbiome matters.", SpeechFilter.Clean("The gut microbiome matters.", 3, 0.8f, prompt));
    }

    [Fact]
    public void BracketsInsideRealSpeechAreRemoved()
    {
        Assert.Equal("Shall we start?", SpeechFilter.Clean("[BLANK_AUDIO] Shall we start?", 2, 0.9f));
    }

    [Fact]
    public void PromptHasTheCompanyAndGlossaryTermsAndStaysShort()
    {
        var glossary = new Glossary(Core.Glossary.Parse(ParityCases.GlossaryMarkdown, "glossary.md"));
        var prompt = SpeechFilter.Prompt("Acme", glossary);
        Assert.StartsWith("A meeting at Acme. Words used: Acme, Gut microbiome, Antibody-drug conjugate", prompt);
        Assert.EndsWith(".", prompt);
        Assert.True(SpeechFilter.Prompt("Acme", glossary, limit: 80).Length <= 80);
        Assert.Equal("A work meeting.", SpeechFilter.Prompt("", new Glossary([])));
    }

    [Fact]
    public void LanguageComesFromTheModelOrTheLocale()
    {
        Assert.Equal("en", SpeechFilter.Language(SpeechModels.Find("small.en-q5_1"), "fr-FR"));
        Assert.Equal("fr", SpeechFilter.Language(SpeechModels.Find("large-v3-turbo-q5_0"), "fr-FR"));
        Assert.Equal("small.en-q5_1", SpeechModels.Find("not-a-model").Id);
    }
}

public class ResamplerTests
{
    [Fact]
    public void FortyEightKilohertzBecomesSixteen()
    {
        var resampler = new MonoResampler(48_000);
        var total = 0;
        for (var i = 0; i < 10; i++) total += resampler.Process(new float[4_800]).Length;
        Assert.InRange(total, 15_800, 16_000);
    }

    [Fact]
    public void SixteenKilohertzPassesStraightThrough()
    {
        var input = new float[] { 0.1f, -0.2f, 0.3f };
        Assert.Equal(input, new MonoResampler(16_000).Process(input));
    }

    [Fact]
    public void ToneSurvivesResampling()
    {
        // A 440 Hz tone at 44.1 kHz keeps its loudness after resampling.
        var input = new float[44_100];
        for (var i = 0; i < input.Length; i++) input[i] = (float)(0.5 * Math.Sin(2 * Math.PI * 440 * i / 44_100.0));
        var output = new MonoResampler(44_100).Process(input);
        var rms = Math.Sqrt(output.Skip(1000).Take(10_000).Sum(s => s * s) / 10_000);
        Assert.InRange(rms, 0.33, 0.38);
    }
}

/// <summary>
/// Runs the real speech model (whisper.cpp, the tiny English model) on a
/// recording. The model (78 MB) is downloaded once into the temp folder, or
/// the folder named by UNDERTONE_MODEL_CACHE. Set UNDERTONE_SKIP_WHISPER=1
/// to skip this when offline.
/// </summary>
public class WhisperTests
{
    public static string Recording => Path.Combine(RepoPaths.Root, "shared", "test-audio", "jfk.wav");

    public static string ModelFolder =>
        Environment.GetEnvironmentVariable("UNDERTONE_MODEL_CACHE") is { Length: > 0 } folder
            ? folder
            : Path.Combine(Path.GetTempPath(), "undertone-models");

    public static bool Skip => Environment.GetEnvironmentVariable("UNDERTONE_SKIP_WHISPER") == "1";

    public static async Task<string> TinyModelAsync() =>
        await SpeechModels.DownloadAsync(SpeechModels.Find("tiny.en"), folder: ModelFolder);

    [Fact]
    public async Task ARecordingIsTranscribedOnThisComputer()
    {
        if (Skip) return;
        var model = await TinyModelAsync();
        Assert.True(SpeechModels.IsInstalled(SpeechModels.Find("tiny.en"), ModelFolder));

        await using var worker = new SpeechWorker(WhisperRecognizer.Load(model, "en", "A speech.", "tiny.en"));
        var pieces = new List<SpeechPiece>();
        var channel = new TranscriptionChannel(Speaker.Them, worker, "A speech.", p => { lock (pieces) pieces.Add(p); });
        var source = new WavFileSource(Recording);
        source.Samples += (samples, rate) => channel.Append(samples, rate);
        source.Start();
        await source.Completion;
        await channel.FinishAsync(TimeSpan.FromSeconds(120));

        var text = SpeechFilter.Normalize(string.Join(" ", pieces.Select(p => p.Text)));
        Assert.Contains("ask not what your country can do for you", text);
        Assert.Contains("what you can do for your country", text);
        Assert.All(pieces, p => Assert.Equal(Speaker.Them, p.Speaker));
        Assert.InRange(pieces[0].Start, 0, 1.5);
        Assert.InRange(pieces[^1].End, 8, 11.5);
    }

    [Fact]
    public async Task AudioCanBeSavedAlongside()
    {
        var folder = Directory.CreateTempSubdirectory("undertone-audio").FullName;
        var file = Path.Combine(folder, "audio-them.wav");
        await using var worker = new SpeechWorker(new FakeRecognizer(_ => "hello"));
        var channel = new TranscriptionChannel(Speaker.Them, worker, "", _ => { }, file);
        channel.Append(new float[48_000], 48_000);
        await channel.FinishAsync(TimeSpan.FromSeconds(5));
        // About one second at 16 kHz, 16-bit, plus the header (the resampler holds back a few samples).
        Assert.InRange(new FileInfo(file).Length, 44 + 31_000, 44 + 32_000);
    }
}

/// <summary>A stand-in speech model: says whatever the test wants for each phrase.</summary>
internal sealed class FakeRecognizer(Func<int, string> say) : ISpeechRecognizer
{
    private int calls;

    public string Name => "fake";

    public Task<IReadOnlyList<RecognizedText>> RecognizeAsync(float[] samples, CancellationToken cancellationToken = default)
    {
        var text = say(Interlocked.Increment(ref calls) - 1);
        IReadOnlyList<RecognizedText> found = text.Length == 0 ? [] : [new RecognizedText(text, 0, samples.Length / 16_000.0, 0.9f)];
        return Task.FromResult(found);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
