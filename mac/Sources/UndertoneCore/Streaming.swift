import Foundation

/// One server-sent event: an optional event name and its data.
public struct SSEEvent: Sendable, Equatable {
    public var event: String?
    public var data: String

    public init(event: String? = nil, data: String) {
        self.event = event
        self.data = data
    }
}

/// Reads a server-sent event stream one line at a time.
///
/// Both the Anthropic API and OpenAI-style servers put each event's data on a
/// single `data:` line, so an event is handed back as soon as its data line
/// arrives. That matters on the Mac, where the line reader used for network
/// streams skips the blank lines that normally end an event.
public struct SSELineParser: Sendable {
    private var pendingEvent: String?

    public init() {}

    public mutating func feed(line rawLine: String) -> SSEEvent? {
        var line = rawLine
        if line.hasSuffix("\r") { line.removeLast() }
        if line.isEmpty || line.hasPrefix(":") {
            if line.isEmpty { pendingEvent = nil }
            return nil
        }
        if line.hasPrefix("event:") {
            pendingEvent = Self.value(after: "event:", in: line)
            return nil
        }
        if line.hasPrefix("data:") {
            let event = SSEEvent(event: pendingEvent, data: Self.value(after: "data:", in: line))
            pendingEvent = nil
            return event
        }
        return nil
    }

    /// Splits a chunk of text into lines and parses each one. Handy for tests.
    public mutating func feed(text: String) -> [SSEEvent] {
        var events: [SSEEvent] = []
        var line = String.UnicodeScalarView()
        for scalar in text.unicodeScalars {
            if scalar == "\n" {
                if let e = feed(line: String(line)) { events.append(e) }
                line = String.UnicodeScalarView()
            } else if scalar != "\r" {
                line.append(scalar)
            }
        }
        if !line.isEmpty, let e = feed(line: String(line)) { events.append(e) }
        return events
    }

    static func value(after prefix: String, in line: String) -> String {
        var v = String(line.dropFirst(prefix.count))
        if v.hasPrefix(" ") { v.removeFirst() }
        return v
    }
}

/// What a streamed reply can tell us.
public enum StreamDelta: Sendable, Equatable {
    case text(String)
    case usage(StreamUsage)
    /// The reply ended. `stopReason` is "end_turn", "max_tokens", "refusal"...
    case stop(reason: String?)
    case error(String)
}

public struct StreamUsage: Sendable, Equatable {
    public var inputTokens: Int?
    public var outputTokens: Int?
    public var cacheReadTokens: Int?
    public var cacheWriteTokens: Int?

    public init(inputTokens: Int? = nil, outputTokens: Int? = nil, cacheReadTokens: Int? = nil, cacheWriteTokens: Int? = nil) {
        self.inputTokens = inputTokens
        self.outputTokens = outputTokens
        self.cacheReadTokens = cacheReadTokens
        self.cacheWriteTokens = cacheWriteTokens
    }
}

/// Turns Anthropic streaming events into deltas. Only visible text is kept:
/// thinking blocks and other block types are skipped.
public enum AnthropicStreamDecoder {
    public static func decode(_ event: SSEEvent) -> [StreamDelta] {
        guard let json = JSONValue.parse(event.data) else { return [] }
        let type = json["type"]?.stringValue ?? event.event ?? ""
        switch type {
        case "message_start":
            let usage = json["message"]?["usage"]
            return [.usage(StreamUsage(
                inputTokens: usage?["input_tokens"]?.intValue,
                cacheReadTokens: usage?["cache_read_input_tokens"]?.intValue,
                cacheWriteTokens: usage?["cache_creation_input_tokens"]?.intValue
            ))]
        case "content_block_delta":
            if json["delta"]?["type"]?.stringValue == "text_delta",
               let text = json["delta"]?["text"]?.stringValue {
                return [.text(text)]
            }
            return []
        case "message_delta":
            var out: [StreamDelta] = []
            if let output = json["usage"]?["output_tokens"]?.intValue {
                out.append(.usage(StreamUsage(outputTokens: output)))
            }
            if let reason = json["delta"]?["stop_reason"]?.stringValue {
                out.append(.stop(reason: reason))
            }
            return out
        case "error":
            let message = json["error"]?["message"]?.stringValue ?? "The AI service reported an error."
            return [.error(message)]
        default:
            return []
        }
    }
}

/// Turns OpenAI-format streaming chunks into deltas.
public enum OpenAIStreamDecoder {
    public static func decode(_ event: SSEEvent) -> [StreamDelta] {
        let data = event.data.trimmingCharacters(in: .whitespaces)
        if data == "[DONE]" { return [.stop(reason: nil)] }
        guard let json = JSONValue.parse(data) else { return [] }
        if let message = json["error"]?["message"]?.stringValue ?? json["error"]?.stringValue {
            return [.error(message)]
        }
        var out: [StreamDelta] = []
        if let choice = json["choices"]?[0] {
            if let text = choice["delta"]?["content"]?.stringValue, !text.isEmpty {
                out.append(.text(text))
            }
            if let reason = choice["finish_reason"]?.stringValue {
                out.append(.stop(reason: reason == "length" ? "max_tokens" : reason))
            }
        }
        if let usage = json["usage"], usage != .null {
            out.append(.usage(StreamUsage(
                inputTokens: usage["prompt_tokens"]?.intValue,
                outputTokens: usage["completion_tokens"]?.intValue
            )))
        }
        return out
    }
}

/// Pulls a readable message out of an error response body from either API.
public enum APIErrorText {
    public static func message(status: Int, body: String) -> String {
        let detail = JSONValue.parse(body).flatMap {
            $0["error"]?["message"]?.stringValue ?? $0["error"]?.stringValue ?? $0["message"]?.stringValue
        }
        switch status {
        case 401: return "The API key was not accepted. Check it in Settings, under AI."
        case 403: return detail ?? "This key is not allowed to use that model or feature."
        case 404: return detail ?? "Model not found. Check the model name in Settings, under AI."
        case 413: return "The request was too large. Try fewer or smaller context files."
        case 429: return "Too many requests right now (rate limit). Try again in a moment."
        case 500...599: return "The AI service had a problem (\(status)). Try again in a moment."
        default: return detail ?? "The request failed (\(status))."
        }
    }
}
