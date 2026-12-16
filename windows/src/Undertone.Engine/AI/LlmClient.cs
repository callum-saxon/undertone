using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta.Messages;
using Undertone.Core;

namespace Undertone.Engine.AI;

/// <summary>Why a request to the AI did not give an answer, in words for the person using the app.</summary>
public sealed class LlmException(string message, int status = 0, bool refused = false) : Exception(message)
{
    /// <summary>The HTTP status, or 0 when the request never got one.</summary>
    public int Status { get; } = status;
    public bool Refused { get; } = refused;

    public static LlmException NoApiKey() =>
        new("No Claude API key yet. Add one in Settings, under AI.");

    public static LlmException BadServerAddress(string address) =>
        new($"The local model address \"{address}\" is not valid. Check it in Settings, under AI.");

    public static LlmException RefusedByModel() =>
        new("Claude declined this one (a safety filter can be strict on some topics). Try asking it another way, or pick another model in Settings.", refused: true);

    public static LlmException CannotReach(string detail) => new($"Could not reach the AI service: {detail}");
}

/// <summary>
/// Optional Claude features that this account could not use. Remembered
/// until the app quits, so a refused feature is not tried on every call.
/// </summary>
public sealed class FeatureBlocks
{
    public static FeatureBlocks Shared { get; } = new();

    private readonly Lock gate = new();
    private readonly Dictionary<string, DateTimeOffset> until = [];

    public bool IsBlocked(string feature)
    {
        lock (gate) return until.TryGetValue(feature, out var date) && date > DateTimeOffset.UtcNow;
    }

    public void Block(string feature, TimeSpan? duration = null)
    {
        lock (gate) until[feature] = duration is { } d ? DateTimeOffset.UtcNow + d : DateTimeOffset.MaxValue;
    }

    public void Clear()
    {
        lock (gate) until.Clear();
    }
}

/// <summary>What came back from a model.</summary>
public sealed class LlmReply
{
    public string Text { get; set; } = "";
    public string? StopReason { get; set; }
    public long? InputTokens { get; set; }
    public long? OutputTokens { get; set; }
    public long? CacheReadTokens { get; set; }
    public long? CacheWriteTokens { get; set; }
    /// <summary>Time from sending to the first word.</summary>
    public TimeSpan? FirstTextAfter { get; set; }
    public string Model { get; set; } = "";

    /// <summary>The text without any &lt;think&gt; block a local model wrote.</summary>
    public string VisibleText => ModelText.Visible(Text);
}

/// <summary>
/// Talks to Claude (through the official Anthropic SDK for C#) or to a local
/// model server (OpenAI chat format), always streaming so words appear as
/// they arrive. Mirrors the Mac app's LLMClient, retries included.
/// </summary>
public sealed class LlmClient
{
    private static readonly HttpClient SharedHttp = new() { Timeout = Timeout.InfiniteTimeSpan };

    private readonly HttpClient http;
    private readonly string? anthropicBaseUrl;

    /// <param name="localReady">For Undertone's own model: waits until its server has loaded the model.</param>
    /// <param name="promptCache">For Undertone's own model: saves its reading of the company context for later meetings.</param>
    public LlmClient(AIProvider provider, string? anthropicKey, string localBaseUrl, string? localKey,
        HttpClient? httpClient = null, string? anthropicBaseUrl = null, Func<CancellationToken, Task>? localReady = null,
        IPromptCache? promptCache = null)
    {
        Provider = provider;
        AnthropicKey = anthropicKey;
        LocalBaseUrl = localBaseUrl;
        LocalKey = localKey;
        http = httpClient ?? SharedHttp;
        this.anthropicBaseUrl = anthropicBaseUrl;
        this.localReady = localReady;
        this.promptCache = promptCache;
    }

    private readonly Func<CancellationToken, Task>? localReady;
    private readonly IPromptCache? promptCache;

    public AIProvider Provider { get; }
    public string? AnthropicKey { get; }
    public string LocalBaseUrl { get; }
    public string? LocalKey { get; }

    /// <summary>
    /// Sends a request and streams the reply. <paramref name="onText"/> gets
    /// each new piece of text as it arrives (on a background thread).
    /// </summary>
    public async Task<LlmReply> RunAsync(ChatRequest original, TimeSpan timeout, Action<string>? onText = null,
        CancellationToken cancellationToken = default)
    {
        var request = original;
        var blocks = FeatureBlocks.Shared;
        if (Provider == AIProvider.Claude)
        {
            if (blocks.IsBlocked("fast")) request = request with { FastMode = false };
            if (blocks.IsBlocked("fallbacks")) request = request with { RefusalFallback = false };
            if (blocks.IsBlocked($"schema:{request.Model}")) request = request with { JsonSchema = null };
        }

        var attempts = 0;
        while (true)
        {
            attempts++;
            try
            {
                return await OnceAsync(request, timeout, onText, cancellationToken).ConfigureAwait(false);
            }
            catch (LlmException e) when (e.Status != 0)
            {
                var status = e.Status;
                if (attempts > 3) throw;
                if (Provider == AIProvider.Claude)
                {
                    // Fast mode is a newer option with its own rate limits and
                    // is not on every account: drop it, try at normal speed.
                    if (request.FastMode && ModelCapabilities.SupportsFastMode(request.Model) && status is 400 or 403 or 404 or 429)
                    {
                        request = request with { FastMode = false };
                        blocks.Block("fast", status == 429 ? TimeSpan.FromSeconds(120) : null);
                        continue;
                    }
                    if (request.JsonSchema is not null && status == 400)
                    {
                        request = request with { JsonSchema = null };
                        blocks.Block($"schema:{request.Model}");
                        continue;
                    }
                    if (request.RefusalFallback && ModelCapabilities.SupportsRefusalFallback(request.Model) && status is 400 or 403)
                    {
                        request = request with { RefusalFallback = false };
                        blocks.Block("fallbacks");
                        continue;
                    }
                }
                // Busy or briefly down: one quick retry.
                if (status is 429 or 500 or 502 or 503 or 529 && attempts <= 2)
                {
                    await Task.Delay(800, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                throw;
            }
        }
    }

    /// <summary>
    /// Fills the prompt cache (Claude's, or a local server's) with the
    /// instructions and company context, so the first real question in a
    /// meeting is answered faster. Returns no text. Failures are ignored.
    /// </summary>
    public async Task PrewarmAsync(ChatRequest original, CancellationToken cancellationToken = default)
    {
        if (Provider != AIProvider.Claude)
        {
            await LocalPrewarmAsync(original, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (string.IsNullOrEmpty(AnthropicKey)) return;
        var request = original;
        if (FeatureBlocks.Shared.IsBlocked("fast")) request = request with { FastMode = false };
        if (FeatureBlocks.Shared.IsBlocked("fallbacks")) request = request with { RefusalFallback = false };
        try
        {
            var client = MakeAnthropicClient(TimeSpan.FromSeconds(30));
            await client.Beta.Messages.Create(ClaudeRequest.Params(request, prewarm: true), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Debug.WriteLine($"Prewarm failed: {e.Message}");
        }
    }

    /// <summary>
    /// A local server reads the prompt and writes one word, which leaves the
    /// prompt in its cache. With Undertone's own model, a reading saved by an
    /// earlier meeting is loaded first, and a new reading is saved for the next.
    /// </summary>
    private async Task LocalPrewarmAsync(ChatRequest request, CancellationToken cancellationToken)
    {
        try
        {
            if (localReady is not null) await localReady(cancellationToken).ConfigureAwait(false);
            if (OpenAICompatibleApi.Endpoint(LocalBaseUrl) is not { } endpoint) return;
            var key = promptCache?.KeyFor(request);
            var restored = key is not null && await promptCache!.RestoreAsync(key, cancellationToken).ConfigureAwait(false);
            var body = OpenAICompatibleApi.Body(request with { MaxTokens = 1 }, stream: false);
            using var message = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(Json.Encode(body), Encoding.UTF8, "application/json"),
            };
            if (!string.IsNullOrEmpty(LocalKey)) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", LocalKey);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            // A laptop without a strong graphics card can take many minutes to read a large company context.
            timeout.CancelAfter(TimeSpan.FromMinutes(30));
            using var response = await http.SendAsync(message, timeout.Token).ConfigureAwait(false);
            if (key is not null && !restored && response.IsSuccessStatusCode)
            {
                await promptCache!.SaveAsync(key, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Debug.WriteLine($"Local prewarm failed: {e.Message}");
        }
    }

    // One attempt

    private Task<LlmReply> OnceAsync(ChatRequest request, TimeSpan timeout, Action<string>? onText, CancellationToken cancellationToken) =>
        Provider == AIProvider.Claude
            ? ClaudeOnceAsync(request, timeout, onText, cancellationToken)
            : LocalOnceAsync(request, timeout, onText, cancellationToken);

    private IAnthropicClient MakeAnthropicClient(TimeSpan timeout)
    {
        if (string.IsNullOrEmpty(AnthropicKey)) throw LlmException.NoApiKey();
        IAnthropicClient client = new AnthropicClient
        {
            ApiKey = AnthropicKey,
            // The app does its own retries (see RunAsync), so a slow live
            // answer is never held up by the SDK waiting to try again.
            MaxRetries = 0,
            Timeout = timeout,
            HttpClient = http,
        };
        if (anthropicBaseUrl is not null) client = client.WithOptions(o => o with { BaseUrl = anthropicBaseUrl });
        return client;
    }

    private async Task<LlmReply> ClaudeOnceAsync(ChatRequest request, TimeSpan timeout, Action<string>? onText, CancellationToken cancellationToken)
    {
        var client = MakeAnthropicClient(timeout);
        var reply = new LlmReply { Model = request.Model };
        var clock = Stopwatch.StartNew();
        try
        {
            await foreach (var e in client.Beta.Messages.CreateStreaming(ClaudeRequest.Params(request), cancellationToken).ConfigureAwait(false))
            {
                if (e.TryPickStart(out var start))
                {
                    var usage = start.Message.Usage;
                    reply.InputTokens = usage.InputTokens;
                    reply.CacheReadTokens = usage.CacheReadInputTokens;
                    reply.CacheWriteTokens = usage.CacheCreationInputTokens;
                }
                else if (e.TryPickContentBlockDelta(out var delta) && delta.Delta.TryPickText(out var text))
                {
                    reply.FirstTextAfter ??= clock.Elapsed;
                    reply.Text += text.Text;
                    onText?.Invoke(text.Text);
                }
                else if (e.TryPickDelta(out var messageDelta))
                {
                    reply.OutputTokens = messageDelta.Usage.OutputTokens;
                    if (messageDelta.Delta.StopReason is { } reason) reply.StopReason = ClaudeRequest.Raw(reason);
                }
            }
        }
        catch (AnthropicApiException e)
        {
            var status = (int)e.StatusCode;
            throw new LlmException(ApiErrorText.Message(status, ClaudeRequest.ErrorBody(e.Message)), status);
        }
        catch (Exception e) when (e is HttpRequestException or AnthropicIOException or IOException)
        {
            throw LlmException.CannotReach(e.Message);
        }
        catch (Exception e) when (e is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw LlmException.CannotReach("the request timed out.");
        }
        if (reply.StopReason == "refusal") throw LlmException.RefusedByModel();
        return reply;
    }

    private async Task<LlmReply> LocalOnceAsync(ChatRequest request, TimeSpan timeout, Action<string>? onText, CancellationToken cancellationToken)
    {
        if (localReady is not null)
        {
            try
            {
                await localReady(cancellationToken).ConfigureAwait(false);
            }
            catch (LocalModelException e)
            {
                throw new LlmException(e.Message);
            }
        }
        var endpoint = OpenAICompatibleApi.Endpoint(LocalBaseUrl) ?? throw LlmException.BadServerAddress(LocalBaseUrl);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        var token = timeoutSource.Token;

        // Undertone's own server (llama.cpp) can hold an explanation to its JSON shape exactly.
        var body = OpenAICompatibleApi.Body(request, structuredOutput: Provider == AIProvider.BuiltIn);
        using var message = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(Json.Encode(body), Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrEmpty(LocalKey)) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", LocalKey);

        var clock = Stopwatch.StartNew();
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException || (e is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw Provider == AIProvider.BuiltIn
                ? new LlmException($"Undertone's AI model did not reply ({e.Message}). It may still be busy with an earlier request.")
                : LlmException.CannotReach($"{e.Message} Is the local model server running at {LocalBaseUrl}?");
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (status != 200)
            {
                var errorBody = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                throw new LlmException(ApiErrorText.Message(status, errorBody.Length > 20_000 ? errorBody[..20_000] : errorBody), status);
            }

            var parser = new SseLineParser();
            var reply = new LlmReply { Model = request.Model };
            using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } line)
            {
                if (parser.Feed(line) is not { } sse) continue;
                foreach (var delta in OpenAIStreamDecoder.Decode(sse))
                {
                    switch (delta)
                    {
                        case StreamDelta.Text text:
                            reply.FirstTextAfter ??= clock.Elapsed;
                            reply.Text += text.Value;
                            onText?.Invoke(text.Value);
                            break;
                        case StreamDelta.Usage usage:
                            reply.InputTokens = usage.Value.InputTokens ?? reply.InputTokens;
                            reply.OutputTokens = usage.Value.OutputTokens ?? reply.OutputTokens;
                            break;
                        case StreamDelta.Stop stop:
                            if (stop.Reason is not null) reply.StopReason = stop.Reason;
                            break;
                        case StreamDelta.Error error:
                            throw new LlmException(error.Message);
                    }
                }
            }
            return reply;
        }
    }
}

/// <summary>Turns a ChatRequest into the Anthropic SDK's request, matching AnthropicApi.Body field for field.</summary>
public static class ClaudeRequest
{
    public static MessageCreateParams Params(ChatRequest request, bool prewarm = false)
    {
        var system = new List<BetaTextBlockParam> { new() { Text = request.Instructions } };
        if (!string.IsNullOrEmpty(request.Context))
        {
            system.Add(new BetaTextBlockParam { Text = request.Context, CacheControl = new BetaCacheControlEphemeral() });
        }

        var fallback = AnthropicApi.UsesFallback(request);
        BetaOutputConfig? outputConfig = null;
        if (request.Effort is { } effort && ModelCapabilities.SupportsEffort(request.Model))
        {
            outputConfig = new BetaOutputConfig { Effort = ParseEffort(effort) };
        }
        if (!prewarm && request.JsonSchema is JsonObject schema && ModelCapabilities.SupportsStructuredOutput(request.Model))
        {
            outputConfig ??= new BetaOutputConfig();
            outputConfig = outputConfig with
            {
                Format = new BetaJsonOutputFormat
                {
                    Schema = schema.ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value)),
                },
            };
        }

        var parameters = new MessageCreateParams
        {
            Model = request.Model,
            MaxTokens = prewarm ? 0 : request.MaxTokens,
            System = system,
            Messages = [new BetaUserMessageParam { Content = prewarm ? "warmup" : request.User }],
        };
        // Optional fields are only set when used: a field set to null is sent as null.
        if (outputConfig is not null) parameters = parameters with { OutputConfig = outputConfig };
        if (request.FastMode && ModelCapabilities.SupportsFastMode(request.Model)) parameters = parameters with { Speed = Speed.Fast };
        if (fallback) parameters = parameters with { Fallbacks = new Default(), Betas = [AnthropicApi.FallbackBeta] };
        return parameters;
    }

    private static Effort ParseEffort(string value) => value.ToLowerInvariant() switch
    {
        "low" => Effort.Low,
        "medium" => Effort.Medium,
        "xhigh" => Effort.Xhigh,
        "max" => Effort.Max,
        _ => Effort.High,
    };

    /// <summary>The wire value of an SDK enum ("end_turn", "refusal"...).</summary>
    internal static string? Raw(object value)
    {
        var text = value.ToString() ?? "";
        return text.Length >= 2 && text[0] == '"' && text[^1] == '"' ? JsonSerializer.Deserialize<string>(text) : text;
    }

    /// <summary>The JSON error body inside an SDK exception message, if any.</summary>
    internal static string ErrorBody(string message)
    {
        var start = message.IndexOf('{');
        var end = message.LastIndexOf('}');
        return start >= 0 && end > start ? message[start..(end + 1)] : "";
    }
}
