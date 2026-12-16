import AVFoundation
import CoreMedia
import UndertoneCore
import Foundation
import Speech

/// A phrase from one channel. Volatile phrases are early guesses that the
/// speech model keeps improving; a final phrase will not change again.
struct SpeechPiece: Sendable {
    var speaker: Speaker
    var text: String
    var isFinal: Bool
    /// Seconds from the start of this channel's audio.
    var start: TimeInterval
    var end: TimeInterval
    /// Final phrases, when voices are told apart: how this speaker sounds.
    var print: [Float]? = nil
    /// How much speech the print was made from.
    var speechSeconds: Double = 0
}

enum SpeechSetupError: LocalizedError {
    case unsupportedLanguage(String)
    case noAudioFormat

    var errorDescription: String? {
        switch self {
        case .unsupportedLanguage(let id):
            return "The speech model does not support the language \(id). Pick another in Settings, under Meetings."
        case .noAudioFormat:
            return "The speech model is not installed yet. Open Settings and press Download speech model."
        }
    }
}

/// Which of Apple's on-device speech models to use.
enum SpeechEngine: Sendable {
    /// SpeechTranscriber: the newer, more accurate model for long
    /// conversations (Apple silicon Macs).
    case conversation
    /// DictationTranscriber: the model behind system dictation, for Macs
    /// where the newer one is not available.
    case dictation

    static var best: SpeechEngine { SpeechTranscriber.isAvailable ? .conversation : .dictation }

    var name: String {
        switch self {
        case .conversation: return "Apple speech model (SpeechTranscriber)"
        case .dictation: return "Apple dictation model (DictationTranscriber)"
        }
    }

    /// A new speech module for this engine.
    func module(locale: Locale) -> any SpeechModule {
        switch self {
        case .conversation: return SpeechTranscriber(locale: locale, preset: .progressiveTranscription)
        case .dictation: return DictationTranscriber(locale: locale, preset: .progressiveLongDictation)
        }
    }
}

/// Finding and installing Apple's on-device speech model.
enum SpeechSetup {
    /// The closest language the speech model supports, for example en-GB.
    static func resolveLocale(_ identifier: String, engine: SpeechEngine = .best) async throws -> Locale {
        let wanted = Locale(identifier: identifier)
        let match: Locale?
        switch engine {
        case .conversation: match = await SpeechTranscriber.supportedLocale(equivalentTo: wanted)
        case .dictation: match = await DictationTranscriber.supportedLocale(equivalentTo: wanted)
        }
        guard let match else { throw SpeechSetupError.unsupportedLanguage(identifier) }
        return match
    }

    static func isInstalled(_ locale: Locale, engine: SpeechEngine = .best) async -> Bool {
        let installed: [Locale]
        switch engine {
        case .conversation: installed = await SpeechTranscriber.installedLocales
        case .dictation: installed = await DictationTranscriber.installedLocales
        }
        let wanted = locale.identifier(.bcp47)
        return installed.contains { $0.identifier(.bcp47) == wanted }
    }

    /// Downloads the speech model for a language if it is missing. Returns
    /// at once when it is already installed. `progress` gets 0...1.
    static func installAssets(for locale: Locale, engine: SpeechEngine = .best,
                              progress: (@MainActor (Double) -> Void)? = nil) async throws {
        let module = engine.module(locale: locale)
        guard let request = try await AssetInventory.assetInstallationRequest(supporting: [module]) else {
            return
        }
        let tracker = request.progress
        let poller = Task { @MainActor in
            while !Task.isCancelled {
                progress?(tracker.fractionCompleted)
                try? await Task.sleep(for: .milliseconds(400))
            }
        }
        defer { poller.cancel() }
        try await request.downloadAndInstall()
        await progress?(1)
    }
}

/// One stream of audio turned into text by Apple's on-device speech model
/// (SpeechAnalyzer, macOS 26). Online meetings use two: your microphone
/// ("Me") and the computer's sound ("Them"). Nothing leaves the Mac here.
final class TranscriptionChannel: @unchecked Sendable {
    let speaker: Speaker
    /// The format the speech model wants (usually 16 kHz mono).
    let format: AVAudioFormat

    private let analyzer: SpeechAnalyzer
    private let input: AsyncStream<AnalyzerInput>.Continuation
    private let converter = BufferConverter()
    private let lock = NSLock()
    private var resultsFinished = false
    private var isClosed = false
    private var writer: AudioFileWriter?
    /// For voice prints: the last two minutes of audio, and the frame number of its first sample.
    private let voices: VoicePrinter?
    private var history: [Float] = []
    private var historyStart = 0

    private init(speaker: Speaker, format: AVAudioFormat, analyzer: SpeechAnalyzer,
                 input: AsyncStream<AnalyzerInput>.Continuation, writer: AudioFileWriter?, voices: VoicePrinter?) {
        self.speaker = speaker
        self.format = format
        self.analyzer = analyzer
        self.input = input
        self.writer = writer
        self.voices = voices
    }

    /// Sets up the speech model and starts listening for audio.
    /// - Parameters:
    ///   - vocabulary: words to listen out for (glossary terms, names).
    ///   - audioFolder: when set, a copy of the audio is saved there.
    ///   - voices: when set, each final phrase gets a voice print.
    ///   - onPiece: called on a background thread for every phrase.
    ///   - onError: called on a background thread if the model stops.
    static func make(
        speaker: Speaker,
        locale: Locale,
        vocabulary: [String],
        audioFolder: URL?,
        voices: VoicePrinter? = nil,
        onPiece: @escaping @Sendable (SpeechPiece) -> Void,
        onError: @escaping @Sendable (Error) -> Void
    ) async throws -> TranscriptionChannel {
        let engine = SpeechEngine.best
        let module = engine.module(locale: locale)
        let analyzer = SpeechAnalyzer(modules: [module])
        guard let format = await SpeechAnalyzer.bestAvailableAudioFormat(compatibleWith: [module]) else {
            throw SpeechSetupError.noAudioFormat
        }

        if !vocabulary.isEmpty {
            let context = AnalysisContext()
            context.contextualStrings[.general] = Array(vocabulary.prefix(100))
            try? await analyzer.setContext(context)
        }
        // Load the model now, so the first words are not delayed.
        try await analyzer.prepareToAnalyze(in: format)

        let (stream, continuation) = AsyncStream.makeStream(of: AnalyzerInput.self)
        let writer = audioFolder.flatMap {
            AudioFileWriter(folder: $0, name: "audio-\(speaker.rawValue)", format: format)
        }
        let channel = TranscriptionChannel(speaker: speaker, format: format, analyzer: analyzer,
                                           input: continuation, writer: writer, voices: voices)
        let voicePrint: @Sendable (TimeInterval, TimeInterval) -> ([Float]?, Double) = { [weak channel] start, end in
            channel?.voicePrint(from: start, to: end) ?? (nil, 0)
        }

        @Sendable func emit(_ text: AttributedString, isFinal: Bool, range: CMTimeRange) {
            let plain = String(text.characters).trimmingCharacters(in: .whitespacesAndNewlines)
            let start = range.start.isNumeric ? range.start.seconds : 0
            let end = range.end.isNumeric ? range.end.seconds : start
            var piece = SpeechPiece(speaker: speaker, text: plain, isFinal: isFinal, start: start, end: end)
            if isFinal && !plain.isEmpty && voices != nil {
                (piece.print, piece.speechSeconds) = voicePrint(start, end)
            }
            onPiece(piece)
        }

        Task.detached(priority: .userInitiated) { [weak channel] in
            do {
                if let transcriber = module as? SpeechTranscriber {
                    for try await result in transcriber.results {
                        emit(result.text, isFinal: result.isFinal, range: result.range)
                    }
                } else if let transcriber = module as? DictationTranscriber {
                    for try await result in transcriber.results {
                        emit(result.text, isFinal: result.isFinal, range: result.range)
                    }
                }
            } catch is CancellationError {
                // Stopped on purpose.
            } catch {
                onError(error)
            }
            channel?.markResultsFinished()
        }

        try await analyzer.start(inputSequence: stream)
        return channel
    }

    /// Feeds audio in any format. Safe to call from an audio thread.
    func append(_ buffer: AVAudioPCMBuffer) {
        lock.lock()
        let closed = isClosed
        lock.unlock()
        guard !closed, buffer.frameLength > 0 else { return }
        guard let converted = try? converter.convert(buffer, to: format) else { return }
        writer?.write(converted)
        if voices != nil { remember(converted) }
        input.yield(AnalyzerInput(buffer: converted))
    }

    /// Keeps the recent audio, so a voice print can be made when a phrase is final.
    private func remember(_ buffer: AVAudioPCMBuffer) {
        guard let samples = buffer.floatChannelData?[0] else { return }
        let count = Int(buffer.frameLength)
        let rate = Int(format.sampleRate)
        lock.lock(); defer { lock.unlock() }
        history.append(contentsOf: UnsafeBufferPointer(start: samples, count: count))
        if history.count > rate * 120 {
            let drop = history.count - rate * 90
            history.removeFirst(drop)
            historyStart += drop
        }
    }

    /// The voice print of the audio between two times (seconds from the start of this channel).
    private func voicePrint(from start: TimeInterval, to end: TimeInterval) -> ([Float]?, Double) {
        guard let voices else { return (nil, 0) }
        let rate = format.sampleRate
        let samples: [Float] = lock.withLock {
            let first = max(Int(start * rate) - historyStart, 0)
            let last = min(Int(end * rate) - historyStart, history.count)
            return last > first ? Array(history[first..<last]) : []
        }
        let speech = Resample.linear(samples, from: rate, to: Double(SherpaVoicePrinter.sampleRate))
        let seconds = Double(speech.count) / Double(SherpaVoicePrinter.sampleRate)
        return (voices.print(speech), seconds)
    }

    private func markResultsFinished() {
        lock.lock()
        resultsFinished = true
        lock.unlock()
    }

    private var areResultsFinished: Bool {
        lock.lock(); defer { lock.unlock() }
        return resultsFinished
    }

    /// Stops listening and waits (up to `timeout` seconds) for the last
    /// phrases to be finalised.
    func finish(timeout: TimeInterval = 8) async {
        let alreadyClosed = lock.withLock {
            let was = isClosed
            isClosed = true
            return was
        }
        guard !alreadyClosed else { return }

        input.finish()
        let analyzer = self.analyzer
        let watchdog = Task {
            try? await Task.sleep(for: .seconds(timeout))
            if !Task.isCancelled { await analyzer.cancelAndFinishNow() }
        }
        do {
            try await analyzer.finalizeAndFinishThroughEndOfInput()
        } catch {
            await analyzer.cancelAndFinishNow()
        }
        watchdog.cancel()

        // Give the last results a moment to arrive.
        var waited = 0.0
        while !areResultsFinished && waited < 3 {
            try? await Task.sleep(for: .milliseconds(100))
            waited += 0.1
        }
        writer?.close()
    }

    /// Stops at once, dropping anything not yet transcribed.
    func cancel() async {
        lock.withLock { isClosed = true }
        input.finish()
        await analyzer.cancelAndFinishNow()
        writer?.close()
    }
}

/// Mixes two audio streams into one. Used only when this Mac will not run
/// two speech models at once: then both sides of the call go into one
/// transcript, labelled "Room".
final class TwoSourceMixer: @unchecked Sendable {
    let format: AVAudioFormat
    private let lock = NSLock()
    private var queues: [[Float]] = [[], []]
    private let converters = [BufferConverter(), BufferConverter()]
    /// Called on an audio thread with each mixed buffer.
    var output: ((AVAudioPCMBuffer) -> Void)?

    init?(sampleRate: Double) {
        guard let f = AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: sampleRate, channels: 1, interleaved: false) else {
            return nil
        }
        format = f
    }

    func push(_ buffer: AVAudioPCMBuffer, source: Int) {
        guard source == 0 || source == 1,
              let mono = try? converters[source].convert(buffer, to: format),
              let samples = mono.floatChannelData?[0] else { return }
        let count = Int(mono.frameLength)
        lock.lock()
        queues[source].append(contentsOf: UnsafeBufferPointer(start: samples, count: count))
        let mixed = drain()
        lock.unlock()
        if let mixed { output?(mixed) }
    }

    /// Mixes whatever both sides have. If one side has gone quiet for half a
    /// second (no buffers at all), the other carries on alone.
    private func drain() -> AVAudioPCMBuffer? {
        let ready = min(queues[0].count, queues[1].count)
        let longest = max(queues[0].count, queues[1].count)
        let stallLimit = Int(format.sampleRate / 2)
        let frames: Int
        if ready >= Int(format.sampleRate / 10) {
            frames = ready
        } else if longest > stallLimit {
            frames = longest
        } else {
            return nil
        }
        guard let out = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: AVAudioFrameCount(frames)),
              let target = out.floatChannelData?[0] else { return nil }
        out.frameLength = AVAudioFrameCount(frames)
        for i in 0..<frames {
            let a = i < queues[0].count ? queues[0][i] : 0
            let b = i < queues[1].count ? queues[1][i] : 0
            target[i] = max(-1, min(1, a + b))
        }
        for side in 0...1 {
            queues[side].removeFirst(min(frames, queues[side].count))
        }
        return out
    }
}
