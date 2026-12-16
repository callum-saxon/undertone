import Foundation

/// The three jobs the app sends to an AI model.
public enum Route: String, Codable, Sendable, CaseIterable {
    /// Answer a question asked in the meeting, fast.
    case answer
    /// Spot words you may not know and explain them in plain English.
    case explain
    /// After the meeting: summary, decisions and an action plan.
    case notes
}

/// A provider-neutral chat request. The builders below turn it into the
/// Anthropic Messages API body or the OpenAI chat format.
public struct ChatRequest: Sendable, Equatable {
    public var model: String
    /// Instructions for this job.
    public var instructions: String
    /// The big block of company context. Sent after the instructions and
    /// marked for caching, so repeat calls in a meeting are fast and cheap.
    public var context: String?
    /// The per-call part: transcript and question.
    public var user: String
    public var maxTokens: Int
    /// "low", "medium", "high"... (Claude only).
    public var effort: String?
    /// Claude Opus 5.5 fast mode.
    public var fastMode: Bool
    /// Let Anthropic retry on a sibling model if a safety filter declines.
    public var refusalFallback: Bool
    /// Ask for JSON matching this schema (Claude structured outputs).
    public var jsonSchema: JSONValue?

    public init(
        model: String,
        instructions: String,
        context: String? = nil,
        user: String,
        maxTokens: Int,
        effort: String? = nil,
        fastMode: Bool = false,
        refusalFallback: Bool = true,
        jsonSchema: JSONValue? = nil
    ) {
        self.model = model
        self.instructions = instructions
        self.context = context
        self.user = user
        self.maxTokens = maxTokens
        self.effort = effort
        self.fastMode = fastMode
        self.refusalFallback = refusalFallback
        self.jsonSchema = jsonSchema
    }
}

/// What each Claude model accepts. Request fields a model does not accept
/// are left out, so changing the model in Settings never breaks a request.
public enum ModelCapabilities {
    static func family(_ model: String) -> String { model.lowercased() }

    /// The `effort` setting exists on Claude 4.5-era Opus models and every
    /// model since; Haiku 4.5, Sonnet 4.5 and older reject it.
    public static func supportsEffort(_ model: String) -> Bool {
        let m = family(model)
        guard m.hasPrefix("claude-") else { return false }
        let old = ["claude-3", "claude-haiku-4", "claude-sonnet-4-5", "claude-sonnet-4-0", "claude-opus-4-1", "claude-opus-4-0", "claude-sonnet-4-2", "claude-opus-4-2"]
        return !old.contains { m.hasPrefix($0) }
    }

    /// Fast mode (`speed: "fast"`) without a beta flag: Claude Opus 5.5 and Claude Fable 5.2.
    public static func supportsFastMode(_ model: String) -> Bool {
        let m = family(model)
        return m == "claude-opus-5-5" || m == "claude-fable-5-2" || m == "claude-mythos-5-2"
    }

    /// Server-side refusal fallback ("fallbacks": "default"). Not on Haiku.
    public static func supportsRefusalFallback(_ model: String) -> Bool {
        let m = family(model)
        return ["claude-opus-5-5", "claude-opus-5", "claude-sonnet-5-5", "claude-fable-5", "claude-mythos-5"]
            .contains { m.hasPrefix($0) }
    }

    /// Structured JSON output (`output_config.format`).
    public static func supportsStructuredOutput(_ model: String) -> Bool {
        let m = family(model)
        return m.hasPrefix("claude-") && !m.hasPrefix("claude-3")
    }
}

/// Builds requests for the Anthropic Messages API (raw HTTP, since there is
/// no official Swift SDK).
public enum AnthropicAPI {
    public static let endpoint = URL(string: "https://api.anthropic.com/v1/messages")!
    public static let version = "2026-10-21"
    public static let fallbackBeta = "server-side-fallback-2026-07-01"

    /// The JSON body. With `prewarm`, the body only writes the prompt cache
    /// (`max_tokens: 0`) so the first real question in a meeting is fast.
    public static func body(for request: ChatRequest, stream: Bool = true, prewarm: Bool = false) -> JSONValue {
        var system: [JSONValue] = [
            ["type": "text", "text": .string(request.instructions)],
        ]
        if let context = request.context, !context.isEmpty {
            system.append([
                "type": "text",
                "text": .string(context),
                "cache_control": ["type": "ephemeral"],
            ])
        }

        var body: [String: JSONValue] = [
            "model": .string(request.model),
            "max_tokens": .int(prewarm ? 0 : request.maxTokens),
            "system": .array(system),
            "messages": [
                ["role": "user", "content": .string(prewarm ? "warmup" : request.user)],
            ],
        ]
        if stream && !prewarm { body["stream"] = true }

        var outputConfig: [String: JSONValue] = [:]
        if let effort = request.effort, ModelCapabilities.supportsEffort(request.model) {
            outputConfig["effort"] = .string(effort)
        }
        if !prewarm, let schema = request.jsonSchema, ModelCapabilities.supportsStructuredOutput(request.model) {
            outputConfig["format"] = ["type": "json_schema", "schema": schema]
        }
        if !outputConfig.isEmpty { body["output_config"] = .object(outputConfig) }

        if request.fastMode && ModelCapabilities.supportsFastMode(request.model) {
            body["speed"] = "fast"
        }
        if usesFallback(request) {
            body["fallbacks"] = "default"
        }
        return .object(body)
    }

    public static func headers(apiKey: String, for request: ChatRequest) -> [String: String] {
        var headers = [
            "content-type": "application/json",
            "x-api-key": apiKey,
            "anthropic-version": version,
        ]
        if usesFallback(request) { headers["anthropic-beta"] = fallbackBeta }
        return headers
    }

    static func usesFallback(_ request: ChatRequest) -> Bool {
        request.refusalFallback && ModelCapabilities.supportsRefusalFallback(request.model)
    }
}

/// Builds requests for servers that speak the OpenAI chat format
/// (Ollama, LM Studio, llama.cpp server, vLLM, and many others).
public enum OpenAICompatibleAPI {
    /// "http://localhost:11434/v1" becomes ".../v1/chat/completions".
    public static func endpoint(baseURL: String) -> URL? {
        var base = baseURL.trimmingCharacters(in: .whitespacesAndNewlines)
        while base.hasSuffix("/") { base.removeLast() }
        if base.hasSuffix("/chat/completions") { return URL(string: base) }
        return URL(string: base + "/chat/completions")
    }

    /// - Parameter structuredOutput: ask the server to hold the reply to the JSON schema
    ///   (llama.cpp, which runs Undertone's own model, does this exactly).
    public static func body(for request: ChatRequest, stream: Bool = true, structuredOutput: Bool = false) -> JSONValue {
        // The company context goes first: local servers reuse the work done on
        // the start of a prompt, and answers and explanations share this part.
        var system = request.instructions
        if let context = request.context, !context.isEmpty {
            system = context + "\n\n" + request.instructions
        }
        var user = request.user
        if request.jsonSchema != nil {
            user += "\n\nReply with JSON only, no other text."
        }
        var body: [String: JSONValue] = [
            "model": .string(request.model),
            "max_tokens": .int(request.maxTokens),
            "stream": .bool(stream),
            "messages": [
                ["role": "system", "content": .string(system)],
                ["role": "user", "content": .string(user)],
            ],
        ]
        if structuredOutput, let schema = request.jsonSchema {
            body["response_format"] = ["type": "json_schema", "json_schema": ["name": "reply", "schema": schema]]
        }
        return .object(body)
    }

    public static func headers(apiKey: String?) -> [String: String] {
        var headers = ["content-type": "application/json"]
        if let key = apiKey, !key.isEmpty { headers["authorization"] = "Bearer \(key)" }
        return headers
    }
}
