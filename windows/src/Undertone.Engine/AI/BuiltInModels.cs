using Undertone.Engine.Storage;

namespace Undertone.Engine.AI;

/// <summary>A model Undertone can run itself, with llama.cpp, on this computer.</summary>
/// <param name="ContextTokens">How much text the model reads at once (prompt and reply together).</param>
/// <param name="CacheType">How the server stores what it has read: q8_0 halves the memory, f16 suits tiny models.</param>
public sealed record BuiltInModel(string Id, string Name, string FileName, Uri Url, long Bytes, int ContextTokens, string About, string CacheType = "q8_0")
{
    public string SizeText => Downloads.SizeText(Bytes);
}

/// <summary>
/// The models on offer for Undertone's own AI. They are open models (Apache
/// 2.0), downloaded once and run on this computer, so no account, key or
/// internet connection is needed during meetings and nothing leaves the
/// computer.
/// </summary>
public static class BuiltInModels
{
    public const string DefaultId = "qwen3-4b-instruct-2507";
    public const string TestId = "stories-260k";

    public static IReadOnlyList<BuiltInModel> All { get; } =
    [
        new(DefaultId, "Standard: Qwen3 4B", "Qwen3-4B-Instruct-2507-Q4_K_M.gguf",
            Hub("unsloth/Qwen3-4B-Instruct-2507-GGUF", "Qwen3-4B-Instruct-2507-Q4_K_M.gguf"),
            2_497_281_120, 32_768, "Recommended. Runs on most laptops with 16 GB of memory."),
        new("qwen3-30b-a3b-instruct-2507", "Large: Qwen3 30B-A3B", "Qwen3-30B-A3B-Instruct-2507-Q4_K_M.gguf",
            Hub("unsloth/Qwen3-30B-A3B-Instruct-2507-GGUF", "Qwen3-30B-A3B-Instruct-2507-Q4_K_M.gguf"),
            18_556_686_752, 32_768, "Better answers and notes, about as quick. Needs 32 GB of memory or more."),
        new(TestId, "Tiny (for testing)", "stories260K.gguf", Hub("ggml-org/models", "tinyllamas/stories260K.gguf"),
            1_185_376, 2_048, "Used by the self-tests. Writes nonsense.", CacheType: "f16"),
    ];

    /// <summary>The model with this id, or the default one.</summary>
    public static BuiltInModel Find(string? id) =>
        All.FirstOrDefault(m => m.Id == id) ?? All.First(m => m.Id == DefaultId);

    public static string PathFor(BuiltInModel model, string? folder = null) =>
        Path.Combine(folder ?? AppPaths.ModelsFolder, model.FileName);

    public static bool IsInstalled(BuiltInModel model, string? folder = null) => Downloads.IsComplete(PathFor(model, folder), model.Bytes);

    public static Task<string> DownloadAsync(BuiltInModel model, IProgress<double>? progress = null, string? folder = null,
        HttpClient? http = null, CancellationToken cancellationToken = default) =>
        Downloads.FetchAsync(model.Url, model.Bytes, PathFor(model, folder), "Undertone's AI model", progress, http, cancellationToken);

    private static Uri Hub(string repository, string file) => new($"https://huggingface.co/{repository}/resolve/main/{file}");
}
