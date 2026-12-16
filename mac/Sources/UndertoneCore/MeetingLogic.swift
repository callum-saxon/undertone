import Foundation

/// Builds the AI requests for a meeting from your settings, your context
/// files and the transcript so far.
public struct RequestFactory: Sendable {
    public var settings: UndertoneSettings
    public var profile: UserProfile
    public var library: ContextLibrary

    public init(settings: UndertoneSettings, library: ContextLibrary) {
        self.settings = settings
        self.profile = UserProfile(settings: settings)
        self.library = library
    }

    /// How many characters of context to send, and whether the whole library fits.
    var contextBudget: Int {
        switch settings.provider {
        case .claude: return settings.claudeContextCharacters
        case .builtIn: return settings.builtInContextCharacters
        case .local: return settings.localContextCharacters
        }
    }

    var isClaude: Bool { settings.provider == .claude }

    /// How much of past meetings to add to an answer (it is not cached, so kept small for local models).
    var journalBudget: Int { isClaude ? 20_000 : 4_000 }

    /// True when the whole library is sent on every call, so the prompt is
    /// identical each time and can be cached (and pre-warmed).
    public var sendsWholeLibrary: Bool { library.totalCharacters <= contextBudget }

    func context(for query: String) -> String? {
        guard !library.isEmpty else { return nil }
        return Prompts.contextBlock(library.text(for: query, budget: contextBudget), profile: profile)
    }

    func effort(_ value: String) -> String? {
        isClaude ? value : nil
    }

    func earlier(for query: String) -> String? {
        let text = library.journalText(for: query, budget: journalBudget)
        return text.isEmpty ? nil : text
    }

    public func answer(recent: [Segment], question: String?) -> ChatRequest {
        let transcript = TranscriptFormatter.lines(recent)
        let query = (question ?? "") + " " + TranscriptFormatter.lines(Array(recent.suffix(4)))
        return ChatRequest(
            model: settings.model(for: .answer),
            instructions: Prompts.answerInstructions(profile),
            context: context(for: query),
            user: Prompts.answerUser(transcript: transcript, question: question, profile: profile, earlier: earlier(for: query)),
            // A local model can run on; the reply only needs a few lines.
            maxTokens: isClaude ? 2_000 : 400,
            effort: effort(settings.answerEffort),
            fastMode: isClaude && settings.fastAnswers
        )
    }

    /// The same request as `answer`, minus the transcript, used to fill the
    /// prompt cache (Claude's, or a local model's) when the meeting starts.
    public func answerPrewarm() -> ChatRequest? {
        guard sendsWholeLibrary, !library.isEmpty else { return nil }
        return answer(recent: [], question: nil)
    }

    public func explain(earlier: [Segment], new: [Segment], alreadyExplained: [String]) -> ChatRequest {
        let newText = TranscriptFormatter.lines(new)
        return ChatRequest(
            model: settings.model(for: .explain),
            instructions: Prompts.explainInstructions(profile),
            context: context(for: newText),
            user: Prompts.explainUser(
                earlier: TextTools.keepEnd(TranscriptFormatter.lines(earlier), limit: 1_500),
                new: newText,
                alreadyExplained: alreadyExplained
            ),
            maxTokens: isClaude ? 2_000 : 800,
            effort: effort("low"),
            refusalFallback: true,
            jsonSchema: Prompts.explainSchema
        )
    }

    public func notes(transcript: Transcript, startedAt: Date, mode: MeetingMode, timeZone: TimeZone = .current) -> ChatRequest {
        var lines = TranscriptFormatter.lines(TranscriptFormatter.merged(transcript.segments))
        if settings.provider == .builtIn {
            // Undertone's own model reads about 32,000 tokens: keep the end of very long meetings.
            lines = TextTools.keepEnd(lines, limit: 64_000)
        } else if settings.provider == .local {
            // Small local models: keep the end of very long meetings.
            lines = TextTools.keepEnd(lines, limit: max(20_000, settings.localContextCharacters * 2))
        }
        return ChatRequest(
            model: settings.model(for: .notes),
            instructions: Prompts.notesInstructions(profile),
            context: context(for: lines),
            user: Prompts.notesUser(transcript: lines, startedAt: startedAt, duration: transcript.duration, mode: mode, timeZone: timeZone),
            maxTokens: isClaude ? 16_000 : 4_000,
            effort: effort(settings.notesEffort)
        )
    }
}

/// Decides when to look for new words to explain: every `minInterval`
/// seconds, and only when enough new speech has arrived.
public struct ExplainScheduler: Sendable {
    public var minInterval: TimeInterval
    public var minNewWords: Int
    public private(set) var lastRun: TimeInterval = -Double.greatestFiniteMagnitude
    /// Segments starting before this time have been looked at already.
    public private(set) var coveredUntil: TimeInterval = -1

    public init(minInterval: TimeInterval = 20, minNewWords: Int = 25) {
        self.minInterval = minInterval
        self.minNewWords = minNewWords
    }

    public func newSegments(in transcript: Transcript) -> [Segment] {
        transcript.segments.filter { $0.start > coveredUntil }
    }

    public func shouldRun(now: TimeInterval, transcript: Transcript) -> Bool {
        guard now - lastRun >= minInterval else { return false }
        return newSegments(in: transcript).reduce(0) { $0 + $1.wordCount } >= minNewWords
    }

    public mutating func markRun(now: TimeInterval, covering segments: [Segment]) {
        lastRun = now
        if let last = segments.map(\.start).max() { coveredUntil = max(coveredUntil, last) }
    }
}

/// Decides whether a finished phrase should get an automatic answer.
public struct AutoAnswerPolicy: Sendable {
    public var cooldown: TimeInterval
    public var threshold: Double
    public private(set) var lastAnswered: TimeInterval = -Double.greatestFiniteMagnitude
    private var answered: Set<String> = []

    public init(cooldown: TimeInterval = 20, threshold: Double = 0.6) {
        self.cooldown = cooldown
        self.threshold = threshold
    }

    public mutating func shouldAnswer(_ segment: Segment, detector: QuestionDetector, now: TimeInterval) -> Bool {
        guard segment.speaker.isOtherPeople else { return false }
        guard now - lastAnswered >= cooldown else { return false }
        let key = TextTools.words(in: segment.text).joined(separator: " ")
        guard !answered.contains(key) else { return false }
        let score = detector.score(segment.text) + (detector.addressesUser(segment.text) ? 0.1 : 0)
        guard score >= threshold else { return false }
        answered.insert(key)
        lastAnswered = now
        return true
    }

    /// Call when an answer was asked for by hand, so an automatic one does not follow straight after.
    public mutating func noteManualAnswer(now: TimeInterval) {
        lastAnswered = now
    }
}

/// A card saved with the meeting.
public struct SavedCard: Codable, Sendable, Equatable {
    public var kind: String
    public var title: String
    public var body: String
    /// Seconds from the start of the meeting.
    public var at: TimeInterval

    public init(kind: String, title: String, body: String, at: TimeInterval) {
        self.kind = kind
        self.title = title
        self.body = body
        self.at = at
    }
}

/// Everything saved about one meeting (meeting.json).
public struct MeetingRecord: Codable, Sendable, Equatable {
    public var id: UUID
    public var title: String
    public var startedAt: Date
    public var endedAt: Date?
    public var mode: MeetingMode
    public var segments: [Segment]
    public var cards: [SavedCard]
    public var notesModel: String?

    public init(id: UUID = UUID(), title: String, startedAt: Date, endedAt: Date? = nil, mode: MeetingMode,
                segments: [Segment] = [], cards: [SavedCard] = [], notesModel: String? = nil) {
        self.id = id
        self.title = title
        self.startedAt = startedAt
        self.endedAt = endedAt
        self.mode = mode
        self.segments = segments
        self.cards = cards
        self.notesModel = notesModel
    }

    public var duration: TimeInterval {
        guard let endedAt else { return segments.last?.end ?? 0 }
        return endedAt.timeIntervalSince(startedAt)
    }

    public static func decode(_ data: Data) throws -> MeetingRecord {
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        return try decoder.decode(MeetingRecord.self, from: data)
    }

    public func encoded() throws -> Data {
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        return try encoder.encode(self)
    }
}
