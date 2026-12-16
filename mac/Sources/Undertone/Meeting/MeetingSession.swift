import AVFoundation
import UndertoneCore
import Foundation

/// A card in the live panel.
struct LiveCard: Identifiable, Equatable {
    enum Kind: String, Equatable {
        /// A suggested answer to a question asked in the meeting.
        case answer
        /// A word or idea explained in plain English by the AI.
        case explainer
        /// A word explained straight from your glossary files (no AI call).
        case glossary
        /// A note from the app, such as a reminder or a problem.
        case notice
    }

    enum Status: Equatable {
        case streaming
        case done
        case failed(String)
    }

    let id = UUID()
    var kind: Kind
    /// The question (answers), the term (explainers) or a short heading.
    var title: String
    var body: String = ""
    /// Explainers: how the term links to the company.
    var detail: String = ""
    var status: Status = .done
    /// Seconds from the start of the meeting.
    var at: TimeInterval
    /// Answers: seconds until the first word arrived.
    var firstWordAfter: TimeInterval?
    var model: String = ""

    var answerParts: AnswerParts { AnswerParts.parse(ModelText.visible(body)) }
}

/// One meeting being recorded: audio in, transcript, live cards.
@MainActor
final class MeetingSession: ObservableObject, Identifiable {
    enum Phase: Equatable {
        case starting
        case recording
        case stopping
        case finished
        case failed(String)
    }

    let id = UUID()
    let mode: MeetingMode
    let startedAt = Date()
    let folder: URL

    @Published private(set) var phase: Phase = .starting
    @Published private(set) var transcript = Transcript()
    @Published private(set) var volatile: [Speaker: String] = [:]
    @Published private(set) var cards: [LiveCard] = []
    @Published private(set) var levels: [Speaker: Float] = [:]
    @Published private(set) var elapsed: TimeInterval = 0
    /// True when both sides of an online call go into one transcript.
    @Published private(set) var mixedAudio = false

    private let settings: UndertoneSettings
    private let factory: RequestFactory
    private let glossary: Glossary
    private let client: LLMClient
    private let detector: QuestionDetector
    /// False when the AI cannot be used (no API key, or the model is not
    /// downloaded): the transcript and glossary cards still work, but nothing
    /// is sent to an AI automatically.
    private let aiEnabled: Bool
    /// Undertone's own model or your own server: one request at a time is
    /// quickest there, and replies take longer than Claude's.
    private let localModel: Bool
    /// Tells voices apart; nil when that is turned off.
    private var voices: VoicePrinter?
    private var clusterers: [Speaker: VoiceClusterer] = [:]
    private var voicedPhrases: [Speaker: [UUID]] = [:]
    private var liveVoices: [UUID: Int] = [:]

    private let microphone = MicrophoneSource()
    private var systemAudio: SystemAudioSource?
    private var channels: [Speaker: TranscriptionChannel] = [:]
    private var mixer: TwoSourceMixer?
    /// When each channel's audio started, in meeting seconds.
    private var offsets: [Speaker: TimeInterval] = [:]

    private var timer: Timer?
    private var explainScheduler: ExplainScheduler
    private var autoAnswer = AutoAnswerPolicy()
    private var explained: Set<String> = []
    private var explainTask: Task<Void, Never>?
    private var answerTasks: [UUID: Task<Void, Never>] = [:]
    private var lastWarmCall = Date.distantPast
    private var lastSave = Date()

    var isActive: Bool { phase == .starting || phase == .recording }
    var now: TimeInterval { Date().timeIntervalSince(startedAt) }

    init(mode: MeetingMode, folder: URL, settings: UndertoneSettings, library: ContextLibrary,
         glossary: Glossary, client: LLMClient, aiEnabled: Bool, voices: VoicePrinter? = nil) {
        self.mode = mode
        self.folder = folder
        self.settings = settings
        self.factory = RequestFactory(settings: settings, library: library)
        self.glossary = glossary
        self.client = client
        self.detector = QuestionDetector(userName: settings.userName)
        self.aiEnabled = aiEnabled
        self.localModel = settings.provider.isLocal
        self.explainScheduler = localModel ? ExplainScheduler(minInterval: 45, minNewWords: 40) : ExplainScheduler()
        self.voices = settings.separateVoices ? voices : nil
    }

    // MARK: Start

    /// Sets the voice model before the meeting starts (it loads while the windows open).
    func useVoices(_ printer: VoicePrinter?) {
        guard phase == .starting else { return }
        voices = settings.separateVoices ? printer : nil
    }

    func start() async {
        do {
            try await startAudioAndSpeech()
            phase = .recording
            startTimer()
            warmUp()
            if settings.reminderToTellPeople {
                addNotice("Recording. Let everyone know you are taking notes.")
            }
        } catch {
            await stopEverything()
            phase = .failed(error.localizedDescription)
        }
    }

    private func startAudioAndSpeech() async throws {
        guard await Permissions.requestMicrophone() else {
            throw SessionError.microphoneDenied
        }
        let locale = try await SpeechSetup.resolveLocale(settings.localeIdentifier)
        try await SpeechSetup.installAssets(for: locale)

        let vocabulary = Self.vocabulary(from: glossary, company: settings.company)
        let audioFolder = settings.saveAudio ? folder : nil
        let micSpeaker = mode.microphoneSpeaker

        let micChannel = try await makeChannel(micSpeaker, locale: locale, vocabulary: vocabulary, audioFolder: audioFolder)
        channels[micSpeaker] = micChannel

        // Online: a second speech model for the other people on the call.
        var themChannel: TranscriptionChannel?
        if mode == .online {
            do {
                themChannel = try await makeChannel(.them, locale: locale, vocabulary: vocabulary, audioFolder: audioFolder)
                channels[.them] = themChannel
            } catch {
                // This Mac will not run two speech models: fall back to one
                // transcript for both sides.
                mixedAudio = true
            }
        }

        // Microphone
        let micLevelSpeaker = micSpeaker
        microphone.onLevel = { [weak self] level in
            DispatchQueue.main.async { MainActor.assumeIsolated { self?.levels[micLevelSpeaker] = level } }
        }
        if mixedAudio, let mixer = TwoSourceMixer(sampleRate: micChannel.format.sampleRate) {
            mixer.output = { [micChannel] buffer in micChannel.append(buffer) }
            self.mixer = mixer
            microphone.onBuffer = { [mixer] buffer in mixer.push(buffer, source: 0) }
        } else {
            microphone.onBuffer = { [micChannel] buffer in micChannel.append(buffer) }
        }
        try microphone.start(voiceProcessing: settings.voiceProcessing)
        offsets[micSpeaker] = now

        // Computer audio
        guard mode == .online else { return }
        let system = SystemAudioSource()
        system.onLevel = { [weak self] level in
            DispatchQueue.main.async { MainActor.assumeIsolated { self?.levels[.them] = level } }
        }
        if let mixer {
            system.onBuffer = { [mixer] buffer in mixer.push(buffer, source: 1) }
        } else if let themChannel {
            system.onBuffer = { [themChannel] buffer in themChannel.append(buffer) }
        }
        system.onStopped = { [weak self] error in
            DispatchQueue.main.async {
                MainActor.assumeIsolated {
                    self?.addNotice("Computer audio stopped: \(error.localizedDescription) Only your microphone is being recorded now.")
                }
            }
        }
        do {
            try await system.start()
            systemAudio = system
            offsets[.them] = now
            if mixedAudio {
                addNotice("This Mac can run one speech model at a time, so both sides of the call share one transcript.")
            }
        } catch {
            if let themChannel { await themChannel.cancel() }
            channels[.them] = nil
            mixer = nil
            microphone.onBuffer = { [micChannel] buffer in micChannel.append(buffer) }
            addNotice("Only your microphone is being recorded. \(error.localizedDescription)")
        }
    }

    private func makeChannel(_ speaker: Speaker, locale: Locale, vocabulary: [String], audioFolder: URL?) async throws -> TranscriptionChannel {
        try await TranscriptionChannel.make(
            speaker: speaker,
            locale: locale,
            vocabulary: vocabulary,
            audioFolder: audioFolder,
            // Your own microphone in a call is always you.
            voices: speaker == .me ? nil : voices,
            onPiece: { [weak self] piece in
                // Keep the order: DispatchQueue.main runs blocks in the order sent.
                DispatchQueue.main.async { MainActor.assumeIsolated { self?.receive(piece) } }
            },
            onError: { [weak self] error in
                DispatchQueue.main.async {
                    MainActor.assumeIsolated {
                        self?.addNotice("Transcription stopped for \(speaker.label): \(error.localizedDescription)")
                    }
                }
            }
        )
    }

    /// Words the speech model should listen out for: glossary terms and the company name.
    static func vocabulary(from glossary: Glossary, company: String) -> [String] {
        var words: [String] = company.isEmpty ? [] : [company]
        for entry in glossary.entries {
            words.append(entry.term)
        }
        var seen = Set<String>()
        return words.filter { seen.insert($0.lowercased()).inserted }
    }

    // MARK: Transcript

    private func receive(_ piece: SpeechPiece) {
        guard phase == .recording || phase == .stopping else { return }
        let speaker = mixedAudio && mode == .online ? Speaker.room : piece.speaker
        guard piece.isFinal else {
            volatile[speaker] = piece.text
            return
        }
        volatile[speaker] = nil
        guard !piece.text.isEmpty else { return }

        let offset = offsets[piece.speaker] ?? 0
        var segment = Segment(speaker: speaker, start: offset + piece.start, end: offset + piece.end, text: piece.text)
        if let print = piece.print { segment = placeVoice(segment, print: print, seconds: piece.speechSeconds) }
        // Audio time can run ahead of the clock if a source skipped silence.
        let current = now
        if segment.end > current + 1 {
            let length = max(0, segment.end - segment.start)
            segment.end = current
            segment.start = max(0, current - length)
        }

        if settings.echoFilter && mode == .online && !mixedAudio {
            if segment.speaker == .me {
                let theirs = transcript.segments.filter { $0.speaker == .them }
                if EchoFilter.isLikelyEcho(segment, others: theirs) { return }
            } else if segment.speaker == .them {
                transcript.removeAll { $0.speaker == .me && EchoFilter.isLikelyEcho($0, others: [segment]) }
            }
        }

        transcript.append(segment)
        afterNewSegment(segment)
    }

    /// Works out whose voice a phrase is. Labels only appear once a second
    /// voice is heard on the channel; then the earlier phrases get theirs too.
    private func placeVoice(_ segment: Segment, print: [Float], seconds: Double) -> Segment {
        var clusterer = clusterers[segment.speaker] ?? VoiceClusterer()
        let before = clusterer.voiceCount
        let voice = clusterer.assign(print, seconds: seconds)
        clusterers[segment.speaker] = clusterer
        voicedPhrases[segment.speaker, default: []].append(segment.id)
        liveVoices[segment.id] = voice
        guard clusterer.voiceCount >= 2 else { return segment }
        if before < 2 {
            let speaker = segment.speaker
            let known = liveVoices
            transcript.update { old in
                var changed = old
                if old.speaker == speaker, let voice = known[old.id] { changed.voice = voice }
                return changed
            }
        }
        var labelled = segment
        labelled.voice = voice
        return labelled
    }

    /// With the whole meeting heard, each phrase is placed again, which fixes
    /// most early mistakes. A channel where only one voice was heard keeps
    /// its plain name.
    private func settleVoices() {
        for (speaker, clusterer) in clusterers {
            let labels = clusterer.settle()
            let ids = voicedPhrases[speaker] ?? []
            var final: [UUID: Int] = [:]
            for (id, label) in zip(ids, labels) { final[id] = label }
            let several = Set(labels).count > 1
            transcript.update { old in
                var changed = old
                if old.speaker == speaker, let voice = final[old.id] { changed.voice = several ? voice : nil }
                return changed
            }
        }
    }

    private func afterNewSegment(_ segment: Segment) {
        guard phase == .recording else { return }
        if settings.explainers && segment.speaker.isOtherPeople {
            for entry in glossary.matches(in: segment.text, excluding: explained).prefix(2) {
                explained.insert(entry.id)
                insert(LiveCard(kind: .glossary, title: entry.term, body: entry.explanation, at: now))
            }
        }
        if aiEnabled && settings.autoAnswer && autoAnswer.shouldAnswer(segment, detector: detector, now: now) {
            startAnswer(question: segment.text)
        }
        maybeExplain()
    }

    // MARK: Answers

    /// Answers the latest question (or the one you typed) using the company context.
    func answerNow(question typed: String? = nil) {
        guard phase == .recording || phase == .finished else { return }
        autoAnswer.noteManualAnswer(now: now)
        let question = typed?.trimmingCharacters(in: .whitespacesAndNewlines).nilIfEmpty ?? latestQuestion()
        startAnswer(question: question, typed: typed != nil)
    }

    /// The most recent thing other people said that sounds like a question.
    private func latestQuestion() -> String? {
        for (speaker, text) in volatile where speaker.isOtherPeople && detector.isQuestion(text) {
            return text
        }
        let recent = transcript.tail(seconds: 120, now: now).filter { $0.speaker.isOtherPeople }
        return recent.last { detector.isQuestion($0.text) }?.text
    }

    private func startAnswer(question: String?, typed: Bool = false) {
        var recent = transcript.tail(seconds: 240, now: now)
        if recent.count < 6 { recent = transcript.last(12) }
        for (speaker, text) in volatile where !text.isEmpty {
            recent.append(Segment(speaker: speaker, start: now, end: now, text: text + " …"))
        }
        let request = factory.answer(recent: recent, question: question)
        // On this computer an explanation would slow the answer down: the answer comes first.
        if localModel { explainTask?.cancel() }
        let title = question ?? "What was just said"
        var card = LiveCard(kind: .answer, title: typed ? "You asked: \(title)" : title, status: .streaming, at: now)
        card.model = request.model
        insert(card)
        lastWarmCall = Date()

        let id = card.id
        let client = self.client
        let timeout: TimeInterval = localModel ? 180 : 60
        answerTasks[id] = Task { [weak self] in
            do {
                let reply = try await client.run(request, timeout: timeout) { [weak self] text in
                    self?.update(id) { $0.body += text }
                }
                self?.update(id) {
                    $0.status = .done
                    $0.firstWordAfter = reply.firstTextAfter
                    if $0.body.isEmpty { $0.body = reply.text }
                }
            } catch {
                self?.update(id) { $0.status = .failed(error.localizedDescription) }
            }
            self?.answerTasks[id] = nil
        }
    }

    // MARK: Explainers

    private func maybeExplain() {
        guard aiEnabled, settings.explainers, explainTask == nil, phase == .recording else { return }
        if localModel && !answerTasks.isEmpty { return }
        guard explainScheduler.shouldRun(now: now, transcript: transcript) else { return }
        let new = explainScheduler.newSegments(in: transcript)
        explainScheduler.markRun(now: now, covering: new)
        guard let firstNew = new.first else { return }
        let earlier = Array(transcript.segments.filter { $0.start < firstNew.start }.suffix(10))
        let already = cards.filter { $0.kind == .explainer || $0.kind == .glossary }.map(\.title)
        let request = factory.explain(earlier: earlier, new: new, alreadyExplained: already)
        let client = self.client
        let timeout: TimeInterval = localModel ? 120 : 45

        explainTask = Task { [weak self] in
            let reply = try? await client.run(request, timeout: timeout)
            if Task.isCancelled {
                self?.explainTask = nil
                return
            }
            if let reply {
                self?.addExplainers(ExplainerParser.parse(reply.visibleText))
            }
            self?.explainTask = nil
        }
    }

    private func addExplainers(_ found: [ExplainerCard]) {
        for item in found.prefix(3) {
            let key = item.term.lowercased()
            guard !item.term.isEmpty, !explained.contains(key) else { continue }
            explained.insert(key)
            insert(LiveCard(kind: .explainer, title: item.term, body: item.plainEnglish, detail: item.companyLink, at: now))
        }
    }

    // MARK: Cards

    private func insert(_ card: LiveCard) {
        cards.insert(card, at: 0)
        if cards.count > 80 { cards.removeLast(cards.count - 80) }
    }

    private func update(_ id: UUID, _ change: (inout LiveCard) -> Void) {
        guard let index = cards.firstIndex(where: { $0.id == id }) else { return }
        change(&cards[index])
    }

    func addNotice(_ text: String) {
        insert(LiveCard(kind: .notice, title: text, at: now))
    }

    func dismiss(_ id: UUID) {
        answerTasks[id]?.cancel()
        cards.removeAll { $0.id == id }
    }

    // MARK: Timer, warm-up and autosave

    private func startTimer() {
        let timer = Timer(timeInterval: 0.5, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { self?.tick() }
        }
        RunLoop.main.add(timer, forMode: .common)
        self.timer = timer
    }

    private func tick() {
        guard phase == .recording else { return }
        elapsed = now
        maybeExplain()
        // Claude keeps the cached company context for five minutes; refresh
        // it so a question late in a quiet meeting is still answered fast.
        if Date().timeIntervalSince(lastWarmCall) > 240 { warmUp() }
        if Date().timeIntervalSince(lastSave) > 30 {
            lastSave = Date()
            try? MeetingStore.save(record(), to: folder)
        }
    }

    private func warmUp() {
        lastWarmCall = Date()
        guard aiEnabled else { return }
        let client = self.client
        if let answer = factory.answerPrewarm() {
            Task.detached { await client.prewarm(answer) }
        }
        if settings.explainers, settings.provider == .claude, factory.sendsWholeLibrary {
            var explain = factory.explain(earlier: [], new: [], alreadyExplained: [])
            explain.jsonSchema = nil
            Task.detached { await client.prewarm(explain) }
        }
    }

    // MARK: Stop

    /// Stops recording, waits for the last words, saves the transcript and
    /// returns the record.
    func stop() async -> MeetingRecord {
        guard phase == .recording || phase == .starting else { return record() }
        phase = .stopping
        await stopEverything()
        volatile = [:]
        settleVoices()
        phase = .finished
        let saved = self.record()
        try? MeetingStore.save(saved, to: folder)
        return saved
    }

    private func stopEverything() async {
        timer?.invalidate()
        timer = nil
        microphone.stop()
        if let systemAudio { await systemAudio.stop() }
        systemAudio = nil
        // Let the speech models finish their last phrases.
        let open = Array(channels.values)
        await withTaskGroup(of: Void.self) { group in
            for channel in open {
                group.addTask { await channel.finish() }
            }
        }
        channels = [:]
        mixer = nil
        explainTask?.cancel()
        explainTask = nil
        levels = [:]
    }

    func record(title: String = "Meeting") -> MeetingRecord {
        MeetingRecord(
            id: id,
            title: title,
            startedAt: startedAt,
            endedAt: phase == .finished ? Date() : nil,
            mode: mode,
            segments: transcript.segments,
            cards: cards.filter { $0.kind != .notice }.reversed().map {
                SavedCard(kind: $0.kind.rawValue, title: $0.title,
                          body: $0.kind == .answer ? ModelText.visible($0.body) : $0.body, at: $0.at)
            }
        )
    }
}

enum SessionError: LocalizedError {
    case microphoneDenied

    var errorDescription: String? {
        switch self {
        case .microphoneDenied:
            return "Undertone is not allowed to use the microphone. Allow it in System Settings, under Privacy & Security, Microphone."
        }
    }
}

extension String {
    var nilIfEmpty: String? { isEmpty ? nil : self }
}
