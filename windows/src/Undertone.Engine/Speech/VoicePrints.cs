using SherpaOnnx;
using Undertone.Engine.Storage;

namespace Undertone.Engine.Speech;

/// <summary>Makes a voice print for a phrase: numbers that describe how the speaker sounds.</summary>
public interface IVoicePrinter
{
    /// <summary>The print for 16 kHz mono audio, or null when the phrase is too short to tell.</summary>
    float[]? Print(float[] samples);
}

/// <summary>
/// The voice model: WeSpeaker's ResNet34, trained on thousands of speakers
/// (VoxCeleb), run by sherpa-onnx on this computer. It reads pitch, tone and
/// timbre from about a second of speech; it never stores who anyone is.
/// </summary>
public static class VoiceModels
{
    public const string FileName = "wespeaker_en_voxceleb_resnet34_LM.onnx";
    public const long Bytes = 26_530_589;
    public static readonly Uri Url = new($"https://huggingface.co/csukuangfj/speaker-embedding-models/resolve/main/{FileName}");

    public static string PathFor(string? folder = null) => Path.Combine(folder ?? AppPaths.ModelsFolder, FileName);

    public static bool IsInstalled(string? folder = null) => Downloads.IsComplete(PathFor(folder), Bytes);

    public static Task<string> DownloadAsync(IProgress<double>? progress = null, string? folder = null,
        HttpClient? http = null, CancellationToken cancellationToken = default) =>
        Downloads.FetchAsync(Url, Bytes, PathFor(folder), "the voice model", progress, http, cancellationToken);
}

/// <summary>Voice prints from sherpa-onnx. One phrase at a time; safe to call from any thread.</summary>
public sealed class SherpaVoicePrinter : IVoicePrinter, IDisposable
{
    private readonly Lock gate = new();
    private readonly SpeakerEmbeddingExtractor extractor;
    private bool disposed;

    public SherpaVoicePrinter(string modelPath, int threads = 2)
    {
        var config = new SpeakerEmbeddingExtractorConfig();
        config.Model = modelPath;
        config.NumThreads = threads;
        config.Provider = "cpu";
        extractor = new SpeakerEmbeddingExtractor(config);
    }

    public int Dimensions => extractor.Dim;

    public float[]? Print(float[] samples)
    {
        if (samples.Length < SpeechChunker.SampleRate / 2) return null;
        lock (gate)
        {
            if (disposed) return null;
            var stream = extractor.CreateStream();
            try
            {
                stream.AcceptWaveform(SpeechChunker.SampleRate, samples);
                stream.InputFinished();
                return extractor.IsReady(stream) ? extractor.Compute(stream) : null;
            }
            finally
            {
                stream.Dispose();
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            extractor.Dispose();
        }
    }
}
