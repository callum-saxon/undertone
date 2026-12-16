using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Undertone.Core;
using Undertone.Engine.AI;

namespace Undertone.Tests;

/// <summary>
/// The Claude requests go through the official Anthropic SDK. These tests
/// catch what the SDK actually sends and check it is the same body the Mac
/// app sends (AnthropicApi.Body, itself checked against the Swift output).
/// </summary>
[Collection("FeatureBlocks")]
public class LlmClientTests
{
    private static readonly ContextLibrary Library = new(ParityCases.Documents);

    private static RequestFactory Factory => new(ParityCases.Settings, Library);

    [Fact]
    public async Task SdkSendsTheSameAnswerBodyAsTheMacApp()
    {
        FeatureBlocks.Shared.Clear();
        var handler = new FakeServer(_ => FakeServer.ClaudeStream("SAY: Next spring.\n- The bridging study is planned."));
        var client = new LlmClient(AIProvider.Claude, "test-key", "", null, new HttpClient(handler));
        var request = Factory.Answer(ParityCases.Segments, "How does the timeline look?");

        var pieces = new List<string>();
        var reply = await client.RunAsync(request, TimeSpan.FromSeconds(10), pieces.Add);

        Assert.Equal("SAY: Next spring.\n- The bridging study is planned.", reply.Text);
        Assert.Equal(2, pieces.Count);
        Assert.Equal("end_turn", reply.StopReason);
        Assert.Equal(3000, reply.CacheReadTokens);
        Assert.Equal(12, reply.InputTokens);
        Assert.Equal(42, reply.OutputTokens);
        Assert.NotNull(reply.FirstTextAfter);

        var sent = Assert.Single(handler.Requests);
        Assert.Equal("https://api.anthropic.com/v1/messages", sent.Url.Split('?')[0]);
        AssertSameJson(AnthropicApi.Body(request), sent.Body);
        // SDK releases that send API version 2026-10-21 send the key as a Bearer token (the API takes either header).
        Assert.Equal("Bearer test-key", sent.Headers["authorization"]);
        Assert.Equal(AnthropicApi.Version, sent.Headers["anthropic-version"]);
        Assert.Contains(AnthropicApi.FallbackBeta, sent.Headers["anthropic-beta"]);
    }

    [Fact]
    public async Task SdkSendsTheSameExplainAndPrewarmBodies()
    {
        FeatureBlocks.Shared.Clear();
        var handler = new FakeServer(_ => FakeServer.ClaudeStream("""{"cards":[]}"""));
        var client = new LlmClient(AIProvider.Claude, "test-key", "", null, new HttpClient(handler));
        var explain = Factory.Explain([], ParityCases.Segments, []);
        await client.RunAsync(explain, TimeSpan.FromSeconds(10));
        AssertSameJson(AnthropicApi.Body(explain), handler.Requests[0].Body);

        var prewarmServer = new FakeServer(_ => FakeServer.Json("""{"id":"msg_1","type":"message","role":"assistant","model":"claude-opus-5-5","content":[],"stop_reason":"max_tokens","usage":{"input_tokens":0,"output_tokens":0}}"""));
        var prewarmClient = new LlmClient(AIProvider.Claude, "test-key", "", null, new HttpClient(prewarmServer));
        var answer = Factory.AnswerPrewarm()!;
        await prewarmClient.PrewarmAsync(answer);
        AssertSameJson(AnthropicApi.Body(answer, stream: false, prewarm: true), Assert.Single(prewarmServer.Requests).Body);
    }

    [Fact]
    public async Task FastModeIsDroppedWhenTheAccountRefusesIt()
    {
        FeatureBlocks.Shared.Clear();
        var calls = 0;
        var handler = new FakeServer(_ => ++calls == 1
            ? FakeServer.Error(HttpStatusCode.BadRequest, "speed: fast mode is not available")
            : FakeServer.ClaudeStream("SAY: Fine."));
        var client = new LlmClient(AIProvider.Claude, "test-key", "", null, new HttpClient(handler));
        var request = Factory.Answer(ParityCases.Segments, null);
        Assert.True(request.FastMode);

        var reply = await client.RunAsync(request, TimeSpan.FromSeconds(10));

        Assert.Equal("SAY: Fine.", reply.Text);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("fast", handler.Requests[0].Body["speed"]?.GetValue<string>());
        Assert.Null(handler.Requests[1].Body["speed"]);
        Assert.True(FeatureBlocks.Shared.IsBlocked("fast"));
        FeatureBlocks.Shared.Clear();
    }

    [Fact]
    public async Task RefusalAndBadKeyGivePlainMessages()
    {
        FeatureBlocks.Shared.Clear();
        var refusing = new FakeServer(_ => FakeServer.ClaudeStream("", stopReason: "refusal"));
        var client = new LlmClient(AIProvider.Claude, "test-key", "", null, new HttpClient(refusing));
        var refused = await Assert.ThrowsAsync<LlmException>(() => client.RunAsync(Factory.Answer([], "What is a phage?"), TimeSpan.FromSeconds(10)));
        Assert.True(refused.Refused);

        var badKey = new FakeServer(_ => FakeServer.Error(HttpStatusCode.Unauthorized, "invalid x-api-key"));
        var badClient = new LlmClient(AIProvider.Claude, "wrong", "", null, new HttpClient(badKey));
        var error = await Assert.ThrowsAsync<LlmException>(() => badClient.RunAsync(Factory.Answer([], null), TimeSpan.FromSeconds(10)));
        Assert.Equal(401, error.Status);
        Assert.Equal("The API key was not accepted. Check it in Settings, under AI.", error.Message);

        var noKey = new LlmClient(AIProvider.Claude, null, "", null);
        var missing = await Assert.ThrowsAsync<LlmException>(() => noKey.RunAsync(Factory.Answer([], null), TimeSpan.FromSeconds(10)));
        Assert.Contains("No Claude API key", missing.Message);
    }

    [Fact]
    public async Task LocalModelsStreamInTheOpenAIFormat()
    {
        var handler = new FakeServer(_ => FakeServer.Sse(
            """{"choices":[{"delta":{"content":"<think>hmm</think>SAY: "},"finish_reason":null}]}""",
            """{"choices":[{"delta":{"content":"Local answer."},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":5}}""",
            "[DONE]"));
        var settings = ParityCases.LocalSettings;
        var client = new LlmClient(AIProvider.Local, null, "http://192.168.1.20:11434/v1/", "local-key", new HttpClient(handler));
        var request = new RequestFactory(settings, Library).Answer(ParityCases.Segments, "When?");

        var reply = await client.RunAsync(request, TimeSpan.FromSeconds(10));

        Assert.Equal("SAY: Local answer.", reply.VisibleText);
        Assert.Equal("stop", reply.StopReason);
        Assert.Equal(5, reply.OutputTokens);
        var sent = Assert.Single(handler.Requests);
        Assert.Equal("http://192.168.1.20:11434/v1/chat/completions", sent.Url);
        Assert.Equal("Bearer local-key", sent.Headers["authorization"]);
        AssertSameJson(OpenAICompatibleApi.Body(request), sent.Body);
    }

    [Fact]
    public async Task LocalServerThatIsNotRunningSaysSo()
    {
        var client = new LlmClient(AIProvider.Local, null, "http://127.0.0.1:9/v1", null);
        var error = await Assert.ThrowsAsync<LlmException>(() => client.RunAsync(Factory.Answer([], null), TimeSpan.FromSeconds(5)));
        Assert.Contains("Is the local model server running", error.Message);

        var bad = new LlmClient(AIProvider.Local, null, "not a url", null);
        var badError = await Assert.ThrowsAsync<LlmException>(() => bad.RunAsync(Factory.Answer([], null), TimeSpan.FromSeconds(5)));
        Assert.Contains("is not valid", badError.Message);
    }

    internal static void AssertSameJson(JsonNode expected, JsonNode actual) =>
        Assert.True(ParityTests.JsonSame(expected, actual),
            $"Request bodies differ.\nExpected: {Json.Encode(expected)}\nActual:   {Json.Encode(actual)}");
}

/// <summary>An HTTP handler that records requests and answers with canned responses.</summary>
internal sealed class FakeServer(Func<FakeServer.Captured, HttpResponseMessage> respond) : HttpMessageHandler
{
    public sealed record Captured(string Url, JsonNode Body, Dictionary<string, string> Headers);

    public List<Captured> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var text = request.Content is null ? "{}" : await request.Content.ReadAsStringAsync(cancellationToken);
        var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
            .GroupBy(h => h.Key.ToLowerInvariant())
            .ToDictionary(g => g.Key, g => string.Join(",", g.SelectMany(h => h.Value)));
        var captured = new Captured(request.RequestUri!.ToString(), JsonNode.Parse(text)!, headers);
        lock (Requests) Requests.Add(captured);
        return respond(captured);
    }

    public static HttpResponseMessage Sse(params string[] data)
    {
        var body = new StringBuilder();
        foreach (var d in data) body.Append("data: ").Append(d).Append("\n\n");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body.ToString(), Encoding.UTF8, "text/event-stream") };
    }

    public static HttpResponseMessage ClaudeStream(string text, string stopReason = "end_turn")
    {
        var events = new List<(string Name, string Data)>
        {
            ("message_start", """{"type":"message_start","message":{"id":"msg_1","type":"message","role":"assistant","model":"claude-opus-5-5","content":[],"stop_reason":null,"usage":{"input_tokens":12,"output_tokens":1,"cache_read_input_tokens":3000,"cache_creation_input_tokens":0}}}"""),
            ("content_block_start", """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}"""),
        };
        foreach (var piece in SplitInTwo(text))
        {
            events.Add(("content_block_delta", new JsonObject
            {
                ["type"] = "content_block_delta",
                ["index"] = 0,
                ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = piece },
            }.ToJsonString()));
        }
        events.Add(("content_block_stop", """{"type":"content_block_stop","index":0}"""));
        events.Add(("message_delta", $$$"""{"type":"message_delta","delta":{"stop_reason":"{{{stopReason}}}","stop_sequence":null},"usage":{"output_tokens":42}}"""));
        events.Add(("message_stop", """{"type":"message_stop"}"""));
        var body = new StringBuilder();
        foreach (var (name, data) in events) body.Append($"event: {name}\ndata: {data}\n\n");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body.ToString(), Encoding.UTF8, "text/event-stream") };
    }

    private static IEnumerable<string> SplitInTwo(string text)
    {
        if (text.Length == 0) yield break;
        var cut = text.IndexOf('\n');
        if (cut <= 0) { yield return text; yield break; }
        yield return text[..cut];
        yield return text[cut..];
    }

    public static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Error(HttpStatusCode status, string message) =>
        new(status)
        {
            Content = new StringContent($$$"""{"type":"error","error":{"type":"invalid_request_error","message":"{{{message}}}"}}""", Encoding.UTF8, "application/json"),
        };
}

[CollectionDefinition("FeatureBlocks", DisableParallelization = true)]
public class FeatureBlocksCollection;
