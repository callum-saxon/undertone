import UndertoneCore
import Foundation

enum LLMError: LocalizedError {
    case noAPIKey
    case badServerAddress(String)
    case http(status: Int, message: String)
    case stream(String)
    case refused
    case cannotReachServer(String)
    case builtInModel(String)

    var errorDescription: String? {
        switch self {
        case .noAPIKey:
            return "No Claude API key yet. Add one in Settings, under AI."
        case .badServerAddress(let address):
            return "The local model address \"\(address)\" is not valid. Check it in Settings, under AI."
        case .http(_, let message):
            return message
        case .stream(let message):
            return message
        case .refused:
            return "Claude declined this one (a safety filter can be strict on some topics). Try asking it another way, or pick another model in Settings."
        case .cannotReachServer(let detail):
            return "Could not reach the AI service: \(detail)"
        case .builtInModel(let message):
            return message
        }
    }
}

/// Optional Claude features that this account could not use. Remembered
/// until the app quits, so a refused feature is not tried on every call.
final class FeatureBlocks: @unchecked Sendable {
    static let shared = FeatureBlocks()
    private let lock = NSLock()
    private var until: [String: Date] = [:]

    func isBlocked(_ feature: String) -> Bool {
        lock.lock(); defer { lock.unlock() }
        guard let date = until[feature] else { return false }
        return date > Date()
    }

    func block(_ feature: String, for seconds: TimeInterval = .greatestFiniteMagnitude) {
        lock.lock(); defer { lock.unlock() }
        until[feature] = seconds == .greatestFiniteMagnitude ? .distantFuture : Date().addingTimeInterval(seconds)
    }
}

/// What came back from a model.
struct LLMReply: Sendable {
    var text: String = ""
    var stopReason: String?
    var inputTokens: Int?
    var outputTokens: Int?
    var cacheReadTokens: Int?
    var cacheWriteTokens: Int?
    /// Seconds from sending to the first word.
    var firstTextAfter: TimeInterval?
    var model: String = ""

    /// The text without any <think> block a local model wrote.
    var visibleText: String { ModelText.visible(text) }
}

/// Talks to Claude (Anthropic Messages API), Undertone's own model or a
/// local model server (both in the OpenAI chat format), always streaming so
/// words appear as they arrive.
struct LLMClient: Sendable {
    var provider: AIProvider
    var anthropicKey: String?
    var localBaseURL: String
    var localKey: String?
    /// For Undertone's own model: waits until its server has loaded the model.
    var localReady: (@Sendable () async throws -> Void)? = nil
    /// For Undertone's own model: saves its reading of the company context for later meetings.
    var promptCache: LocalModelServer? = nil

    /// Sends a request and streams the reply. `onText` gets each new piece of
    /// text on the main thread.
    func run(
        _ original: ChatRequest,
        timeout: TimeInterval = 60,
        onText: (@MainActor (String) -> Void)? = nil
    ) async throws -> LLMReply {
        var request = original
        let blocks = FeatureBlocks.shared
        if provider == .claude {
            if blocks.isBlocked("fast") { request.fastMode = false }
            if blocks.isBlocked("fallbacks") { request.refusalFallback = false }
            if blocks.isBlocked("schema:\(request.model)") { request.jsonSchema = nil }
        }

        var attempts = 0
        while true {
            attempts += 1
            do {
                return try await once(request, timeout: timeout, onText: onText)
            } catch LLMError.http(let status, let message) {
                guard attempts <= 3 else { throw LLMError.http(status: status, message: message) }
                if provider == .claude {
                    // Fast mode is a newer option with its own rate limits and
                    // is not on every account: drop it, try at normal speed.
                    if request.fastMode && ModelCapabilities.supportsFastMode(request.model)
                        && [400, 403, 404, 429].contains(status) {
                        request.fastMode = false
                        blocks.block("fast", for: status == 429 ? 120 : .greatestFiniteMagnitude)
                        continue
                    }
                    if request.jsonSchema != nil && status == 400 {
                        request.jsonSchema = nil
                        blocks.block("schema:\(request.model)")
                        continue
                    }
                    if request.refusalFallback && ModelCapabilities.supportsRefusalFallback(request.model)
                        && [400, 403].contains(status) {
                        request.refusalFallback = false
                        blocks.block("fallbacks")
                        continue
                    }
                }
                // Busy or briefly down: one quick retry.
                if [429, 500, 502, 503, 529].contains(status) && attempts <= 2 {
                    try? await Task.sleep(for: .milliseconds(800))
                    continue
                }
                throw LLMError.http(status: status, message: message)
            }
        }
    }

    /// Fills Claude's prompt cache with the instructions and company context,
    /// so the first real question in a meeting is answered faster. Costs a
    /// cache write and returns no text.
    func prewarm(_ original: ChatRequest) async {
        if provider != .claude {
            await localPrewarm(original)
            return
        }
        guard let key = anthropicKey, !key.isEmpty else { return }
        var request = original
        if FeatureBlocks.shared.isBlocked("fast") { request.fastMode = false }
        if FeatureBlocks.shared.isBlocked("fallbacks") { request.refusalFallback = false }
        var urlRequest = URLRequest(url: AnthropicAPI.endpoint, timeoutInterval: 30)
        urlRequest.httpMethod = "POST"
        for (field, value) in AnthropicAPI.headers(apiKey: key, for: request) {
            urlRequest.setValue(value, forHTTPHeaderField: field)
        }
        urlRequest.httpBody = AnthropicAPI.body(for: request, stream: false, prewarm: true).encoded()
        _ = try? await URLSession.shared.data(for: urlRequest)
    }

    /// A local server reads the prompt and writes one word, which leaves the
    /// prompt in its cache. With Undertone's own model, a reading saved by an
    /// earlier meeting is loaded first, and a new reading is saved for the next.
    private func localPrewarm(_ original: ChatRequest) async {
        do {
            try await localReady?()
        } catch {
            return
        }
        guard let url = OpenAICompatibleAPI.endpoint(baseURL: localBaseURL), url.scheme != nil else { return }
        var request = original
        request.maxTokens = 1
        let key = promptCache?.key(for: request)
        var restored = false
        if let key, let promptCache { restored = await promptCache.restore(key) }
        // A laptop without a strong graphics card can take many minutes to read a large company context.
        var urlRequest = URLRequest(url: url, timeoutInterval: 1_800)
        urlRequest.httpMethod = "POST"
        for (field, value) in OpenAICompatibleAPI.headers(apiKey: localKey) {
            urlRequest.setValue(value, forHTTPHeaderField: field)
        }
        urlRequest.httpBody = OpenAICompatibleAPI.body(for: request, stream: false).encoded()
        guard let (_, response) = try? await URLSession.shared.data(for: urlRequest),
              (response as? HTTPURLResponse)?.statusCode == 200 else { return }
        if let key, let promptCache, !restored { await promptCache.save(key) }
    }

    // MARK: One attempt

    private func makeURLRequest(_ request: ChatRequest, timeout: TimeInterval) throws -> URLRequest {
        switch provider {
        case .claude:
            guard let key = anthropicKey, !key.isEmpty else { throw LLMError.noAPIKey }
            var urlRequest = URLRequest(url: AnthropicAPI.endpoint, timeoutInterval: timeout)
            urlRequest.httpMethod = "POST"
            for (field, value) in AnthropicAPI.headers(apiKey: key, for: request) {
                urlRequest.setValue(value, forHTTPHeaderField: field)
            }
            urlRequest.httpBody = AnthropicAPI.body(for: request, stream: true).encoded()
            return urlRequest
        case .local, .builtIn:
            guard let url = OpenAICompatibleAPI.endpoint(baseURL: localBaseURL), url.scheme != nil else {
                throw LLMError.badServerAddress(localBaseURL)
            }
            var urlRequest = URLRequest(url: url, timeoutInterval: timeout)
            urlRequest.httpMethod = "POST"
            for (field, value) in OpenAICompatibleAPI.headers(apiKey: localKey) {
                urlRequest.setValue(value, forHTTPHeaderField: field)
            }
            // Undertone's own server (llama.cpp) can hold an explanation to its JSON shape exactly.
            urlRequest.httpBody = OpenAICompatibleAPI.body(for: request, stream: true, structuredOutput: provider == .builtIn).encoded()
            return urlRequest
        }
    }

    private func once(
        _ request: ChatRequest,
        timeout: TimeInterval,
        onText: (@MainActor (String) -> Void)?
    ) async throws -> LLMReply {
        if let localReady {
            do {
                try await localReady()
            } catch {
                throw LLMError.builtInModel(error.localizedDescription)
            }
        }
        let urlRequest = try makeURLRequest(request, timeout: timeout)
        let sentAt = Date()

        let connection: (URLSession.AsyncBytes, URLResponse)
        do {
            connection = try await URLSession.shared.bytes(for: urlRequest)
        } catch {
            if provider == .builtIn {
                throw LLMError.builtInModel("Undertone's AI model did not reply (\(error.localizedDescription)). It may still be busy with an earlier request.")
            }
            if provider == .local {
                throw LLMError.cannotReachServer("\(error.localizedDescription) Is the local model server running at \(localBaseURL)?")
            }
            throw LLMError.cannotReachServer(error.localizedDescription)
        }

        let (bytes, response) = connection
        let status = (response as? HTTPURLResponse)?.statusCode ?? 0
        guard status == 200 else {
            var body = ""
            for try await line in bytes.lines {
                body += line
                if body.count > 20_000 { break }
            }
            throw LLMError.http(status: status, message: APIErrorText.message(status: status, body: body))
        }

        var parser = SSELineParser()
        var reply = LLMReply()
        reply.model = request.model
        for try await line in bytes.lines {
            guard let event = parser.feed(line: line) else { continue }
            let deltas = provider == .claude
                ? AnthropicStreamDecoder.decode(event)
                : OpenAIStreamDecoder.decode(event)
            for delta in deltas {
                switch delta {
                case .text(let text):
                    if reply.firstTextAfter == nil { reply.firstTextAfter = Date().timeIntervalSince(sentAt) }
                    reply.text += text
                    if let onText { await onText(text) }
                case .usage(let usage):
                    reply.inputTokens = usage.inputTokens ?? reply.inputTokens
                    reply.outputTokens = usage.outputTokens ?? reply.outputTokens
                    reply.cacheReadTokens = usage.cacheReadTokens ?? reply.cacheReadTokens
                    reply.cacheWriteTokens = usage.cacheWriteTokens ?? reply.cacheWriteTokens
                case .stop(let reason):
                    if let reason { reply.stopReason = reason }
                case .error(let message):
                    throw LLMError.stream(message)
                }
            }
        }
        if reply.stopReason == "refusal" { throw LLMError.refused }
        return reply
    }
}
