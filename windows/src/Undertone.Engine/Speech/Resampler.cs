using NAudio.Dsp;

namespace Undertone.Engine.Speech;

/// <summary>Converts mono audio at any rate to the 16 kHz the speech model wants.</summary>
public sealed class MonoResampler
{
    private readonly WdlResampler? resampler;
    private readonly double ratio;

    public MonoResampler(int inputRate, int outputRate = SpeechChunker.SampleRate)
    {
        InputRate = inputRate;
        ratio = outputRate / (double)inputRate;
        if (inputRate == outputRate) return;
        resampler = new WdlResampler();
        resampler.SetMode(true, 2, false);
        resampler.SetFilterParms();
        resampler.SetFeedMode(true);
        resampler.SetRates(inputRate, outputRate);
    }

    public int InputRate { get; }

    public float[] Process(ReadOnlySpan<float> input)
    {
        if (resampler is null) return input.ToArray();
        if (input.IsEmpty) return [];
        var needed = resampler.ResamplePrepare(input.Length, 1, out var buffer);
        input[..Math.Min(needed, input.Length)].CopyTo(buffer);
        var output = new float[(int)Math.Ceiling(input.Length * ratio) + 64];
        var produced = resampler.ResampleOut(output, Math.Min(needed, input.Length), output.Length, 1);
        return output[..produced];
    }
}
