using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Undertone.Core;

/// <summary>The three jobs the app sends to an AI model.</summary>
public enum Route
{
    /// <summary>Answer a question asked in the meeting, fast.</summary>
    Answer,
    /// <summary>Spot words you may not know and explain them in plain English.</summary>
    Explain,
    /// <summary>After the meeting: summary, decisions and an action plan.</summary>
    Notes,
}

/// <summary>
/// A provider-neutral chat request. The builders below turn it into the
/// Anthropic Messages API body or the OpenAI chat format.
/// </summary>
public sealed record ChatRequest
{
    public required string Model { get; init; }
    /// <summary>Instructions for this job.</summary>
    public required string Instructions { get; init; }
    /// <summary>
    /// The big block of company context. Sent after the instructions and
    /// marked for caching, so repeat calls in a meeting are fast and cheap.
    /// </summary>
    public string? Context { get; init; }
    /// <summary>The per-call part: transcript and question.</summary>
    public required string User { get; init; }
    public required int MaxTokens { get; init; }
    /// <summary>"low", "medium", "high"... (Claude only).</summary>
    public string? Effort { get; init; }
    /// <summary>Claude Opus 5.5 fast mode.</summary>
    public bool FastMode { get; init; }
    /// <summary>Let Anthropic retry on a sibling model if a safety filter declines.</summary>
    public bool RefusalFallback { get; init; } = true;
    /// <summary>Ask for JSON matching this schema (Claude structured outputs).</summary>
    public JsonNode? JsonSchema { get; init; }
}

/// <summary>
/// What each Claude model accepts. Request fields a model does not accept
/// are left out, so changing the model in Settings never breaks a request.
/// </summary>
public static class ModelCapabilities
{
    private static string Family(string model) => model.ToLowerInvariant();

    private static readonly string[] WithoutEffort =
    [
        "claude-3", "claude-haiku-4", "claude-sonnet-4-5", "claude-sonnet-4-0", "claude-opus-4-1", "claude-opus-4-0",
        "claude-sonnet-4-2", "claude-opus-4-2",
    ];

    /// <summary>
    /// The effort setting exists on Claude 4.5-era Opus models and every
    /// model since; Haiku 4.5, Sonnet 4.5 and older reject it.
    /// </summary>
    public static bool SupportsEffort(string model)
    {
        var m = Family(model);
        return m.StartsWith("claude-", StringComparison.Ordinal) && !WithoutEffort.Any(p => m.StartsWith(p, StringComparison.Ordinal));
    }

    /// <summary>Fast mode (speed: "fast") without a beta flag: Claude Opus 5.5 and Claude Fable 5.2.</summary>
    public static bool SupportsFastMode(string model)
    {
        var m = Family(model);
        return m is "claude-opus-5-5" or "claude-fable-5-2" or "claude-mythos-5-2";
    }

    private static readonly string[] WithFallback = ["claude-opus-5-5", "claude-opus-5", "claude-sonnet-5-5", "claude-fable-5", "claude-mythos-5"];

    /// <summary>Server-side refusal fallback ("fallbacks": "default"). Not on Haiku.</summary>
    public static bool SupportsRefusalFallback(string model)
    {
        var m = Family(model);
        return WithFallback.Any(p => m.StartsWith(p, StringComparison.Ordinal));
    }

    /// <summary>Structured JSON output (output_config.format).</summary>
    public static bool SupportsStructuredOutput(string model)
    {
        var m = Family(model);
        return m.StartsWith("claude-", StringComparison.Ordinal) && !m.StartsWith("claude-3", StringComparison.Ordinal);
    }
}

/// <summary>
/// The Anthropic Messages API request, as raw JSON. The Windows app sends it
/// through the official Anthropic SDK; this builder is what the SDK request
/// is checked against, and what the Mac app sends.
/// </summary>
public static class AnthropicApi
{
    public const string Endpoint = "https://api.anthropic.com/v1/messages";
    public const string Version = "2026-10-21";
    public const string FallbackBeta = "server-side-fallback-2026-07-01";

    /// <summary>
    /// The JSON body. With <paramref name="prewarm"/>, the body only writes the prompt
    /// cache (max_tokens 0) so the first real question in a meeting is fast.
    /// </summary>
    public static JsonObject Body(ChatRequest request, bool stream = true, bool prewarm = false)
    {
        var system = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = request.Instructions } };
        if (!string.IsNullOrEmpty(request.Context))
        {
            system.Add(new JsonObject
            {
                ["type"] = "text",
                ["text"] = request.Context,
                ["cache_control"] = new JsonObject { ["type"] = "ephemeral" },
            });
        }
        var body = new JsonObject
        {
            ["model"] = request.Model,
            ["max_tokens"] = prewarm ? 0 : request.MaxTokens,
            ["system"] = system,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "user", ["content"] = prewarm ? "warmup" : request.User },
            },
        };
        if (stream && !prewarm) body["stream"] = true;

        var outputConfig = new JsonObject();
        if (request.Effort is { } effort && ModelCapabilities.SupportsEffort(request.Model)) outputConfig["effort"] = effort;
        if (!prewarm && request.JsonSchema is { } schema && ModelCapabilities.SupportsStructuredOutput(request.Model))
        {
            outputConfig["format"] = new JsonObject { ["type"] = "json_schema", ["schema"] = schema.DeepClone() };
        }
        if (outputConfig.Count > 0) body["output_config"] = outputConfig;

        if (request.FastMode && ModelCapabilities.SupportsFastMode(request.Model)) body["speed"] = "fast";
        if (UsesFallback(request)) body["fallbacks"] = "default";
        return body;
    }

    public static Dictionary<string, string> Headers(string apiKey, ChatRequest request)
    {
        var headers = new Dictionary<string, string>
        {
            ["content-type"] = "application/json",
            ["x-api-key"] = apiKey,
            ["anthropic-version"] = Version,
        };
        if (UsesFallback(request)) headers["anthropic-beta"] = FallbackBeta;
        return headers;
    }

    public static bool UsesFallback(ChatRequest request) =>
        request.RefusalFallback && ModelCapabilities.SupportsRefusalFallback(request.Model);
}

/// <summary>
/// Builds requests for servers that speak the OpenAI chat format
/// (Ollama, LM Studio, llama.cpp server, vLLM, and many others).
/// </summary>
public static class OpenAICompatibleApi
{
    /// <summary>"http://localhost:11434/v1" becomes ".../v1/chat/completions".</summary>
    public static Uri? Endpoint(string baseUrl)
    {
        var trimmed = baseUrl.Trim().TrimEnd('/');
        var full = trimmed.EndsWith("/chat/completions", StringComparison.Ordinal) ? trimmed : trimmed + "/chat/completions";
        return Uri.TryCreate(full, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri
            : null;
    }

    /// <param name="structuredOutput">Ask the server to hold the reply to the JSON schema
    /// (llama.cpp, which runs Undertone's own model, does this exactly).</param>
    public static JsonObject Body(ChatRequest request, bool stream = true, bool structuredOutput = false)
    {
        // The company context goes first: local servers reuse the work done on
        // the start of a prompt, and answers and explanations share this part.
        var system = request.Instructions;
        if (!string.IsNullOrEmpty(request.Context)) system = request.Context + "\n\n" + request.Instructions;
        var user = request.User;
        if (request.JsonSchema is not null) user += "\n\nReply with JSON only, no other text.";
        var body = new JsonObject
        {
            ["model"] = request.Model,
            ["max_tokens"] = request.MaxTokens,
            ["stream"] = stream,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = system },
                new JsonObject { ["role"] = "user", ["content"] = user },
            },
        };
        if (structuredOutput && request.JsonSchema is { } schema)
        {
            body["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject { ["name"] = "reply", ["schema"] = schema.DeepClone() },
            };
        }
        return body;
    }

    public static Dictionary<string, string> Headers(string? apiKey)
    {
        var headers = new Dictionary<string, string> { ["content-type"] = "application/json" };
        if (!string.IsNullOrEmpty(apiKey)) headers["authorization"] = $"Bearer {apiKey}";
        return headers;
    }
}

/// <summary>Small JSON helpers used across the core.</summary>
public static class Json
{
    /// <summary>Compact JSON with sorted keys, so the same input always gives the same text.</summary>
    public static string Encode(JsonNode? node) => Sorted(node)?.ToJsonString(Compact) ?? "null";

    public static readonly JsonSerializerOptions Compact = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    public static readonly JsonSerializerOptions Indented = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>A copy of the node with every object's keys in order.</summary>
    public static JsonNode? Sorted(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => KeyValuePair.Create(p.Key, Sorted(p.Value)))),
        JsonArray a => new JsonArray(a.Select(Sorted).ToArray()),
        null => null,
        _ => node.DeepClone(),
    };

    /// <summary>Parses JSON text. Returns null when the text is not valid JSON.</summary>
    public static JsonNode? Parse(string text)
    {
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static JsonNode? Get(JsonNode? node, string key) =>
        node is JsonObject o && o.TryGetPropertyValue(key, out var value) ? value : null;

    public static JsonNode? Get(JsonNode? node, int index) =>
        node is JsonArray a && index >= 0 && index < a.Count ? a[index] : null;

    public static string? String(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    public static int? Int(JsonNode? node)
    {
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return (int)Math.Clamp(l, int.MinValue, int.MaxValue);
        if (v.TryGetValue<double>(out var d)) return (int)d;
        return null;
    }
}
