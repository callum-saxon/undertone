using System.Text;

namespace Undertone.Core;

/// <summary>One server-sent event: an optional event name and its data.</summary>
public sealed record SseEvent(string? Event, string Data);

/// <summary>
/// Reads a server-sent event stream one line at a time. Both the Anthropic
/// API and OpenAI-style servers put each event's data on a single "data:"
/// line, so an event is handed back as soon as its data line arrives.
/// </summary>
public sealed class SseLineParser
{
    private string? pendingEvent;

    public SseEvent? Feed(string rawLine)
    {
        var line = rawLine.EndsWith('\r') ? rawLine[..^1] : rawLine;
        if (line.Length == 0 || line.StartsWith(':'))
        {
            if (line.Length == 0) pendingEvent = null;
            return null;
        }
        if (line.StartsWith("event:", StringComparison.Ordinal))
        {
            pendingEvent = ValueAfter("event:", line);
            return null;
        }
        if (line.StartsWith("data:", StringComparison.Ordinal))
        {
            var e = new SseEvent(pendingEvent, ValueAfter("data:", line));
            pendingEvent = null;
            return e;
        }
        return null;
    }

    /// <summary>Splits a chunk of text into lines and parses each one. Handy for tests.</summary>
    public List<SseEvent> FeedText(string text)
    {
        var events = new List<SseEvent>();
        var line = new StringBuilder();
        foreach (var ch in text)
        {
            if (ch == '\n')
            {
                if (Feed(line.ToString()) is { } e) events.Add(e);
                line.Clear();
            }
            else if (ch != '\r')
            {
                line.Append(ch);
            }
        }
        if (line.Length > 0 && Feed(line.ToString()) is { } last) events.Add(last);
        return events;
    }

    private static string ValueAfter(string prefix, string line)
    {
        var v = line[prefix.Length..];
        return v.StartsWith(' ') ? v[1..] : v;
    }
}

/// <summary>What a streamed reply can tell us.</summary>
public abstract record StreamDelta
{
    public sealed record Text(string Value) : StreamDelta;
    public sealed record Usage(StreamUsage Value) : StreamDelta;
    /// <summary>The reply ended. Reason is "end_turn", "max_tokens", "refusal"...</summary>
    public sealed record Stop(string? Reason) : StreamDelta;
    public sealed record Error(string Message) : StreamDelta;
}

public sealed record StreamUsage(int? InputTokens = null, int? OutputTokens = null, int? CacheReadTokens = null, int? CacheWriteTokens = null);

/// <summary>Turns Anthropic streaming events into deltas. Only visible text is kept.</summary>
public static class AnthropicStreamDecoder
{
    public static List<StreamDelta> Decode(SseEvent e)
    {
        var json = Json.Parse(e.Data);
        if (json is null) return [];
        var type = Json.String(Json.Get(json, "type")) ?? e.Event ?? "";
        switch (type)
        {
            case "message_start":
                var usage = Json.Get(Json.Get(json, "message"), "usage");
                return
                [
                    new StreamDelta.Usage(new StreamUsage(
                        InputTokens: Json.Int(Json.Get(usage, "input_tokens")),
                        CacheReadTokens: Json.Int(Json.Get(usage, "cache_read_input_tokens")),
                        CacheWriteTokens: Json.Int(Json.Get(usage, "cache_creation_input_tokens")))),
                ];
            case "content_block_delta":
                var delta = Json.Get(json, "delta");
                if (Json.String(Json.Get(delta, "type")) == "text_delta" && Json.String(Json.Get(delta, "text")) is { } text)
                {
                    return [new StreamDelta.Text(text)];
                }
                return [];
            case "message_delta":
                var output = new List<StreamDelta>();
                if (Json.Int(Json.Get(Json.Get(json, "usage"), "output_tokens")) is { } tokens)
                {
                    output.Add(new StreamDelta.Usage(new StreamUsage(OutputTokens: tokens)));
                }
                if (Json.String(Json.Get(Json.Get(json, "delta"), "stop_reason")) is { } reason)
                {
                    output.Add(new StreamDelta.Stop(reason));
                }
                return output;
            case "error":
                var message = Json.String(Json.Get(Json.Get(json, "error"), "message")) ?? "The AI service reported an error.";
                return [new StreamDelta.Error(message)];
            default:
                return [];
        }
    }
}

/// <summary>Turns OpenAI-format streaming chunks into deltas.</summary>
public static class OpenAIStreamDecoder
{
    public static List<StreamDelta> Decode(SseEvent e)
    {
        var data = TextTools.TrimSpaces(e.Data);
        if (data == "[DONE]") return [new StreamDelta.Stop(null)];
        var json = Json.Parse(data);
        if (json is null) return [];
        var error = Json.Get(json, "error");
        if ((Json.String(Json.Get(error, "message")) ?? Json.String(error)) is { } message)
        {
            return [new StreamDelta.Error(message)];
        }
        var output = new List<StreamDelta>();
        if (Json.Get(Json.Get(json, "choices"), 0) is { } choice)
        {
            if (Json.String(Json.Get(Json.Get(choice, "delta"), "content")) is { Length: > 0 } text)
            {
                output.Add(new StreamDelta.Text(text));
            }
            if (Json.String(Json.Get(choice, "finish_reason")) is { } reason)
            {
                output.Add(new StreamDelta.Stop(reason == "length" ? "max_tokens" : reason));
            }
        }
        if (Json.Get(json, "usage") is { } usage)
        {
            output.Add(new StreamDelta.Usage(new StreamUsage(
                InputTokens: Json.Int(Json.Get(usage, "prompt_tokens")),
                OutputTokens: Json.Int(Json.Get(usage, "completion_tokens")))));
        }
        return output;
    }
}

/// <summary>Pulls a readable message out of an error response body from either API.</summary>
public static class ApiErrorText
{
    public static string Message(int status, string body)
    {
        var json = Json.Parse(body);
        var detail = json is null
            ? null
            : Json.String(Json.Get(Json.Get(json, "error"), "message")) ?? Json.String(Json.Get(json, "error")) ?? Json.String(Json.Get(json, "message"));
        return status switch
        {
            401 => "The API key was not accepted. Check it in Settings, under AI.",
            403 => detail ?? "This key is not allowed to use that model or feature.",
            404 => detail ?? "Model not found. Check the model name in Settings, under AI.",
            413 => "The request was too large. Try fewer or smaller context files.",
            429 => "Too many requests right now (rate limit). Try again in a moment.",
            >= 500 and <= 599 => $"The AI service had a problem ({status}). Try again in a moment.",
            _ => detail ?? $"The request failed ({status}).",
        };
    }
}
