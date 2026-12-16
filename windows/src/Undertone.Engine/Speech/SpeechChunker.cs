namespace Undertone.Engine.Speech;

/// <summary>A stretch of speech, ready for the speech model.</summary>
public sealed record SpeechChunk(float[] Samples, long StartSample, int SpeechFrames)
{
    /// <summary>Seconds from the start of the channel's audio.</summary>
    public double Start => StartSample / (double)SpeechChunker.SampleRate;
    public double Duration => Samples.Length / (double)SpeechChunker.SampleRate;
    /// <summary>How much of the chunk sounded like speech, in seconds.</summary>
    public double SpeechSeconds => SpeechFrames * SpeechChunker.FrameSamples / (double)SpeechChunker.SampleRate;
}

/// <summary>
/// Cuts a stream of 16 kHz audio into phrases at the pauses, so each phrase
/// can be transcribed as soon as it ends. Quiet stretches are never sent to
/// the speech model, which keeps it fast and stops it inventing words.
///
/// It works on 30 ms frames. A frame counts as speech when it is clearly
/// louder than the background noise (the quietest level of the last three
/// seconds). A phrase ends after 0.7 s of quiet, or after a short pause once
/// it is 6 s long, and never runs past 12 s.
/// </summary>
public sealed class SpeechChunker
{
    public const int SampleRate = 16_000;
    public const int FrameSamples = 480;

    private const int PreRollFrames = 10;          // 0.3 s kept from before the speech started
    private const int EndSilenceFrames = 23;       // 0.7 s of quiet ends a phrase
    private const int SoftCutFrames = 200;         // 6 s: from here a short pause is enough
    private const int SoftCutSilenceFrames = 8;    // 0.25 s
    private const int MaxFrames = 400;             // 12 s
    private const int KeepSilenceFrames = 7;       // 0.2 s of quiet kept at the end
    private const int MinSpeechFrames = 13;        // 0.4 s of speech, or the phrase is dropped
    private const int MinChunkSamples = SampleRate * 11 / 10; // the model wants at least 1 s
    private const int FloorWindow = 100;           // 3 s of frame levels for the noise floor

    private readonly float[] frame = new float[FrameSamples];
    private int frameFill;
    private long framesDone;
    private readonly Queue<float[]> preRoll = new();
    private List<float[]>? current;
    private long currentStartFrame;
    private int speechFrames;
    private int silenceRun;
    private readonly double[] levels = new double[FloorWindow];
    private int levelCount;
    private int levelNext;

    /// <summary>The loudness of the latest frame, 0 to 1, for level meters.</summary>
    public float Level { get; private set; }

    /// <summary>True while a phrase is being heard.</summary>
    public bool InSpeech => current is not null;

    /// <summary>Seconds of audio received so far.</summary>
    public double SecondsSeen => (framesDone * FrameSamples + frameFill) / (double)SampleRate;

    /// <summary>Adds audio; returns any phrases that ended.</summary>
    public List<SpeechChunk> Push(ReadOnlySpan<float> samples)
    {
        var ready = new List<SpeechChunk>();
        while (samples.Length > 0)
        {
            var take = Math.Min(FrameSamples - frameFill, samples.Length);
            samples[..take].CopyTo(frame.AsSpan(frameFill));
            frameFill += take;
            samples = samples[take..];
            if (frameFill == FrameSamples)
            {
                ProcessFrame(frame.ToArray(), ready);
                frameFill = 0;
            }
        }
        return ready;
    }

    /// <summary>Ends the stream: returns the phrase still being heard, if any.</summary>
    public List<SpeechChunk> Flush()
    {
        var ready = new List<SpeechChunk>();
        if (frameFill > 0)
        {
            Array.Clear(frame, frameFill, FrameSamples - frameFill);
            ProcessFrame(frame.ToArray(), ready);
            frameFill = 0;
        }
        if (current is not null) EndPhrase(ready, trimSilence: true);
        return ready;
    }

    private void ProcessFrame(float[] samples, List<SpeechChunk> ready)
    {
        double sum = 0;
        foreach (var s in samples) sum += s * s;
        var decibels = 20 * Math.Log10(Math.Sqrt(sum / samples.Length) + 1e-9);
        Level = (float)Math.Clamp((decibels + 60) / 55, 0, 1);

        levels[levelNext] = decibels;
        levelNext = (levelNext + 1) % FloorWindow;
        levelCount = Math.Min(levelCount + 1, FloorWindow);
        var floor = double.MaxValue;
        for (var i = 0; i < levelCount; i++) floor = Math.Min(floor, levels[i]);
        floor = Math.Clamp(floor, -90, -30);
        var isSpeech = decibels > Math.Max(floor + 10, -50);

        var index = framesDone;
        framesDone++;

        if (current is null)
        {
            if (isSpeech)
            {
                current = [.. preRoll, samples];
                currentStartFrame = index - preRoll.Count;
                preRoll.Clear();
                speechFrames = 1;
                silenceRun = 0;
            }
            else
            {
                preRoll.Enqueue(samples);
                if (preRoll.Count > PreRollFrames) preRoll.Dequeue();
            }
            return;
        }

        current.Add(samples);
        if (isSpeech)
        {
            speechFrames++;
            silenceRun = 0;
        }
        else
        {
            silenceRun++;
        }

        if (silenceRun >= EndSilenceFrames || (current.Count >= SoftCutFrames && silenceRun >= SoftCutSilenceFrames))
        {
            EndPhrase(ready, trimSilence: true);
        }
        else if (current.Count >= MaxFrames)
        {
            EndPhrase(ready, trimSilence: false);
        }
    }

    private void EndPhrase(List<SpeechChunk> ready, bool trimSilence)
    {
        var frames = current!;
        if (trimSilence && silenceRun > KeepSilenceFrames)
        {
            frames.RemoveRange(frames.Count - (silenceRun - KeepSilenceFrames), silenceRun - KeepSilenceFrames);
        }
        if (speechFrames >= MinSpeechFrames)
        {
            var length = Math.Max(frames.Count * FrameSamples, MinChunkSamples);
            var audio = new float[length];
            for (var i = 0; i < frames.Count; i++) frames[i].CopyTo(audio, i * FrameSamples);
            ready.Add(new SpeechChunk(audio, currentStartFrame * FrameSamples, speechFrames));
        }
        current = null;
        speechFrames = 0;
        silenceRun = 0;
        // Audio already sent is not sent again as the next phrase's lead-in.
        preRoll.Clear();
    }
}
