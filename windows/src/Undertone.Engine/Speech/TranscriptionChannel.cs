using Undertone.Core;
using Undertone.Engine.Audio;

namespace Undertone.Engine.Speech;

/// <summary>A phrase from one channel, with times in seconds from the start of that channel's audio.</summary>
/// <param name="Print">The speaker's voice print, when voices are being told apart.</param>
/// <param name="SpeechSeconds">How much of the phrase was speech.</param>
public sealed record SpeechPiece(Speaker Speaker, string Text, double Start, double End, float[]? Print = null, double SpeechSeconds = 0);

/// <summary>
/// One stream of audio turned into text. Online meetings use two: your
/// microphone ("Me") and the computer's sound ("Them"). In person, one
/// microphone ("Room"). Audio is cut into phrases at the pauses and each
/// phrase goes to the speech model on this computer.
/// </summary>
public sealed class TranscriptionChannel : IDisposable
{
    private readonly SpeechWorker worker;
    private readonly Action<SpeechPiece> onPiece;
    private readonly string prompt;
    private readonly SpeechChunker chunker = new();
    private readonly object gate = new();
    private readonly WavWriter? audioCopy;
    private readonly IVoicePrinter? voices;
    private MonoResampler? resampler;
    private bool closed;

    /// <param name="audioFile">When set, a 16 kHz copy of the audio is saved there.</param>
    /// <param name="voices">When set, each phrase gets a voice print, so different people can be told apart.</param>
    public TranscriptionChannel(Speaker speaker, SpeechWorker worker, string prompt, Action<SpeechPiece> onPiece, string? audioFile = null,
        IVoicePrinter? voices = null)
    {
        Speaker = speaker;
        this.worker = worker;
        this.prompt = prompt;
        this.onPiece = onPiece;
        this.voices = voices;
        if (audioFile is not null) audioCopy = new WavWriter(audioFile, SpeechChunker.SampleRate);
    }

    public Speaker Speaker { get; }

    /// <summary>The latest loudness, 0 to 1.</summary>
    public float Level => chunker.Level;

    /// <summary>True while someone is speaking on this channel.</summary>
    public bool HearingSpeech => chunker.InSpeech;

    /// <summary>Seconds of audio received so far.</summary>
    public double SecondsHeard
    {
        get
        {
            lock (gate) return chunker.SecondsSeen;
        }
    }

    /// <summary>Feeds mono audio at any sample rate. Safe to call from an audio thread.</summary>
    public void Append(ReadOnlySpan<float> samples, int sampleRate)
    {
        lock (gate)
        {
            if (closed || samples.IsEmpty) return;
            if (resampler is null || resampler.InputRate != sampleRate) resampler = new MonoResampler(sampleRate);
            Feed(resampler.Process(samples));
        }
    }

    /// <summary>
    /// Fills in quiet when the source has sent nothing for a while. Windows
    /// sends no call audio while nothing is playing, and without this the
    /// times in the transcript would fall behind the clock.
    /// </summary>
    public void CatchUp(double secondsSinceStart)
    {
        lock (gate)
        {
            if (closed) return;
            var behind = secondsSinceStart - chunker.SecondsSeen;
            if (behind < 1.0) return;
            Feed(new float[(int)(behind * SpeechChunker.SampleRate)]);
        }
    }

    private void Feed(float[] samples)
    {
        audioCopy?.Write(samples);
        foreach (var chunk in chunker.Push(samples)) Submit(chunk);
    }

    private void Submit(SpeechChunk chunk) => worker.Enqueue(chunk, Heard);

    private void Heard(SpeechChunk chunk, IReadOnlyList<RecognizedText> found)
    {
        var parts = new List<string>();
        double? start = null;
        double end = 0;
        foreach (var item in found)
        {
            if (SpeechFilter.Clean(item.Text, chunk.SpeechSeconds, item.Probability, prompt) is not { } text) continue;
            parts.Add(text);
            start ??= item.Start;
            end = item.End;
        }
        if (parts.Count == 0) return;
        // Whisper's times can run past the real audio into the padding.
        var realEnd = Math.Min(end, chunk.Duration);
        float[]? print = null;
        try
        {
            print = voices?.Print(chunk.Samples);
        }
        catch (Exception)
        {
            // Without a print the phrase keeps the channel's name ("Them" or "Room").
        }
        onPiece(new SpeechPiece(Speaker, string.Join(' ', parts), chunk.Start + (start ?? 0), chunk.Start + Math.Max(realEnd, start ?? 0),
            print, chunk.SpeechSeconds));
    }

    /// <summary>Stops listening and waits for the last phrases to be transcribed.</summary>
    public async Task FinishAsync(TimeSpan timeout)
    {
        lock (gate)
        {
            if (closed) return;
            closed = true;
            foreach (var chunk in chunker.Flush()) Submit(chunk);
        }
        await worker.DrainAsync(timeout);
        audioCopy?.Dispose();
    }

    public void Dispose()
    {
        lock (gate) closed = true;
        audioCopy?.Dispose();
    }
}
