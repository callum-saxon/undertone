using Undertone.Engine.Storage;

namespace Undertone.Engine.Speech;

/// <summary>A Whisper speech model that Undertone can download.</summary>
public sealed record SpeechModel(string Id, string Name, long Bytes, string About)
{
    /// <summary>English-only models are smaller and more accurate for English.</summary>
    public bool EnglishOnly => Id.Contains(".en", StringComparison.Ordinal);
    public string FileName => $"ggml-{Id}.bin";
    public Uri Url => new($"https://huggingface.co/ggerganov/whisper.cpp/resolve/main/{FileName}");
    public string SizeText => Downloads.SizeText(Bytes);
}

/// <summary>
/// The speech models on offer and where they are kept. Speech is turned
/// into text on this computer by whisper.cpp, so no audio leaves it.
/// </summary>
public static class SpeechModels
{
    public const string DefaultId = "small.en-q5_1";

    public static IReadOnlyList<SpeechModel> All { get; } =
    [
        new("base.en-q5_1", "Fast (English)", 59_721_011, "Quickest. Fine for clear audio and older laptops."),
        new("small.en-q5_1", "Balanced (English)", 190_098_681, "Recommended. Accurate, and keeps up on most laptops."),
        new("medium.en-q5_0", "Accurate (English)", 539_225_533, "Better with accents and jargon. Needs a fast computer."),
        new("large-v3-turbo-q5_0", "Many languages", 574_041_195, "For meetings that are not in English. Needs a fast computer."),
        new("tiny.en", "Tiny (for testing)", 77_704_715, "Used by the self-tests. Too rough for real meetings."),
    ];

    /// <summary>The model with this id, or the default one.</summary>
    public static SpeechModel Find(string? id) =>
        All.FirstOrDefault(m => m.Id == id) ?? All.First(m => m.Id == DefaultId);

    public static string PathFor(SpeechModel model, string? folder = null) =>
        Path.Combine(folder ?? AppPaths.ModelsFolder, model.FileName);

    public static bool IsInstalled(SpeechModel model, string? folder = null) => Downloads.IsComplete(PathFor(model, folder), model.Bytes);

    /// <summary>
    /// Downloads a model if it is not there yet, and returns its path. A
    /// broken download is resumed next time. <paramref name="progress"/> gets 0 to 1.
    /// </summary>
    public static Task<string> DownloadAsync(SpeechModel model, IProgress<double>? progress = null,
        string? folder = null, HttpClient? http = null, CancellationToken cancellationToken = default) =>
        Downloads.FetchAsync(model.Url, model.Bytes, PathFor(model, folder), "the speech model", progress, http, cancellationToken);
}
