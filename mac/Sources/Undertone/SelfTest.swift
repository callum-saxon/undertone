import AVFoundation
import UndertoneCore
import Foundation
import Speech

/// Checks the app can run, without opening windows:
///
///     Undertone --self-test
///         Settings, the bundled context files, the glossary and the AI
///         request format.
///     Undertone --self-test-speech <audio file> --expect "word,word" [--locale en-US]
///         Transcribes an audio file with Apple's on-device speech model.
///         Exit code 2 means the speech model could not run on this machine.
///     Undertone --self-test-ai --model <tiny .gguf> [--voice-model <.onnx> --wav <16 kHz wav>]
///         Starts the llama.cpp server shipped in the app with a tiny model and
///         asks it something; with a voice model, makes voice prints with the
///         sherpa-onnx library shipped in the app.
///     Undertone --self-test-claude
///         With ANTHROPIC_API_KEY set: asks Claude a meeting question using the
///         real prompts and context, twice, and reports speed and caching.
enum SelfTest {
    static func isRequested(_ args: [String]) -> Bool {
        args.contains { $0.hasPrefix("--self-test") }
    }

    static func runAndExit(_ args: [String]) -> Never {
        Task.detached {
            let code = await run(args)
            exit(code)
        }
        dispatchMain()
    }

    static func run(_ args: [String]) async -> Int32 {
        if let index = args.firstIndex(of: "--self-test-speech") {
            return await speech(args, index: index)
        }
        if args.contains("--self-test-claude") {
            return await claude()
        }
        if args.contains("--self-test-ai") {
            return await builtInAI(args)
        }
        return basic()
    }

    private static func value(after flag: String, in args: [String]) -> String? {
        guard let i = args.firstIndex(of: flag), i + 1 < args.count else { return nil }
        return args[i + 1]
    }

    // MARK: Basic

    private static func basic() -> Int32 {
        var failures: [String] = []
        func check(_ ok: Bool, _ what: String) {
            print(ok ? "  ok    \(what)" : "  FAIL  \(what)")
            if !ok { failures.append(what) }
        }
        print("Undertone self-test")

        let info = Bundle.main.infoDictionary ?? [:]
        check(info["NSMicrophoneUsageDescription"] is String, "Info.plist explains microphone use")
        check(info["NSAudioCaptureUsageDescription"] is String, "Info.plist explains computer audio use")
        check((info["LSUIElement"] as? Bool) == true, "Runs as a menu bar app (LSUIElement)")

        var settings = UndertoneSettings()
        check(settings.provider == .builtIn, "Undertone's own model is the default AI")
        check(AppModel.llamaServer != nil, "Undertone's own model server is inside the app")
        check(AppModel.sherpaFolder != nil, "The voice model's library is inside the app")
        settings.provider = .claude
        let roundTrip = (try? JSONDecoder().decode(UndertoneSettings.self, from: JSONEncoder().encode(settings))) == settings
        check(roundTrip, "Settings save and load")

        guard let starter = AppPaths.starterContext else {
            check(false, "Starter context files are bundled")
            return finish(failures)
        }
        let library = ContextStore.load(from: starter)
        let glossary = Glossary.from(documents: library.notes)
        check(library.documents.count >= 4, "Starter context: \(library.documents.count) files, about \(library.estimatedTokens) tokens")
        check(glossary.entries.count >= 50, "Glossary: \(glossary.entries.count) terms")
        let heard = glossary.matches(in: "Churn is up, so we need the SOW signed before the proof of concept").map(\.term)
        check(heard.count >= 2, "Glossary spots words in speech: \(heard.joined(separator: ", "))")

        let factory = RequestFactory(settings: settings, library: library)
        let question = Segment(speaker: .them, start: 1, end: 4, text: "When does the proof of concept end, and who owns the launch?")
        let answer = factory.answer(recent: [question], question: question.text)
        let body = AnthropicAPI.body(for: answer).encodedString()
        check(body.contains("\"cache_control\""), "Company context is marked for caching")
        check(body.contains("\"speed\":\"fast\""), "Answers ask for fast mode")
        check(body.contains("\"effort\":\"low\""), "Answers use low effort")
        check(!body.contains("temperature"), "No sampling settings (not accepted by current models)")
        check(factory.answerPrewarm() != nil, "Context is small enough to pre-warm the cache")
        let explain = AnthropicAPI.body(for: factory.explain(earlier: [], new: [question], alreadyExplained: [])).encodedString()
        check(explain.contains("json_schema"), "Explanations ask for structured JSON")
        check(KeyNames.describe(settings.shortcut(for: .toggleRecording)) == "⌃⌥R", "Default record shortcut is ⌃⌥R")

        print("  info  Speech engine on this Mac: \(SpeechEngine.best.name)")
        return finish(failures)
    }

    // MARK: Undertone's own AI and voices

    private static func builtInAI(_ args: [String]) async -> Int32 {
        var failures: [String] = []
        func check(_ ok: Bool, _ what: String) {
            print(ok ? "  ok    \(what)" : "  FAIL  \(what)")
            if !ok { failures.append(what) }
        }
        print("Undertone built-in AI self-test")
        guard let executable = AppModel.llamaServer else {
            check(false, "llama-server is inside the app")
            return finish(failures)
        }
        if let modelFile = value(after: "--model", in: args) {
            let tiny = BuiltInModels.find(BuiltInModels.testID)
            let log = URL(fileURLWithPath: NSTemporaryDirectory()).appendingPathComponent("undertone-self-test-model.log")
            let server = LocalModelServer(executable: executable, modelPath: modelFile, model: tiny, logFile: log)
            let client = LLMClient(provider: .builtIn, anthropicKey: nil, localBaseURL: server.baseURL, localKey: nil,
                                   localReady: { try await server.waitReady() })
            let request = ChatRequest(model: tiny.id, instructions: "Tell a story.", user: "Once upon a time", maxTokens: 40)
            let started = Date()
            do {
                let reply = try await client.run(request, timeout: 180)
                print(String(format: "  info  Replied in %.1f s, including loading: \"%@\"", Date().timeIntervalSince(started),
                             TextTools.clip(reply.visibleText.replacingOccurrences(of: "\n", with: " "), to: 120)))
                check(!reply.visibleText.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty, "Undertone's own model server started and answered")
            } catch {
                check(false, "Undertone's own model server started and answered: \(error.localizedDescription)")
            }
            server.close()
            if let text = try? String(contentsOf: log, encoding: .utf8) {
                for line in text.components(separatedBy: "\n") where line.contains("Metal") || line.contains("using device")
                    || line.contains("Ready after") || line.contains("processor only") {
                    print("  info  \(line.trimmingCharacters(in: .whitespaces))")
                }
            }

            // The reading of the company context is saved after one meeting and loaded in the next.
            let cache = URL(fileURLWithPath: NSTemporaryDirectory()).appendingPathComponent("undertone-self-test-cache-\(UUID().uuidString)")
            var prewarm = request
            prewarm.context = "Bob was a gut bacterium who lived in a busy town."
            prewarm.maxTokens = 1
            let first = LocalModelServer(executable: executable, modelPath: modelFile, model: tiny,
                                         logFile: cache.appendingPathComponent("first.log"), promptCacheFolder: cache)
            let key = first.key(for: prewarm)
            await LLMClient(provider: .builtIn, anthropicKey: nil, localBaseURL: first.baseURL, localKey: nil,
                            localReady: { try await first.waitReady() }, promptCache: first).prewarm(prewarm)
            first.close()
            check(first.hasSaved(key), "The reading of the context is saved for the next meeting")
            let second = LocalModelServer(executable: executable, modelPath: modelFile, model: tiny,
                                          logFile: cache.appendingPathComponent("second.log"), promptCacheFolder: cache)
            var loaded = false
            do {
                try await second.waitReady()
                loaded = await second.restore(key)
            } catch {
                print("  info  \(error.localizedDescription)")
            }
            second.close()
            check(loaded, "The saved reading loads into a new model server")
        }
        if let voiceModel = value(after: "--voice-model", in: args), let wav = value(after: "--wav", in: args) {
            do {
                guard let library = AppModel.sherpaFolder else { throw LocalModelError("No sherpa folder in the app") }
                let printer = try SherpaVoicePrinter(modelPath: voiceModel, libraryFolder: library)
                let samples = try readWav(URL(fileURLWithPath: wav))
                let print1 = printer.print(Array(samples.prefix(48_000)))
                let print2 = printer.print(Array(samples.dropFirst(64_000).prefix(48_000)))
                check(print1?.count == printer.dimensions && print2 != nil, "Voice prints made (\(printer.dimensions) numbers each)")
                if let print1, let print2 {
                    var clusterer = VoiceClusterer()
                    let first = clusterer.assign(print1, seconds: 3)
                    let second = clusterer.assign(print2, seconds: 3)
                    check(first == second, "Two phrases from one speaker get the same voice")
                }
                printer.close()
            } catch {
                check(false, "Voice prints made: \(error.localizedDescription)")
            }
        }
        return finish(failures)
    }

    /// 16 kHz mono samples from a 16-bit WAV file.
    private static func readWav(_ url: URL) throws -> [Float] {
        let bytes = [UInt8](try Data(contentsOf: url))
        var i = 12
        while i + 8 <= bytes.count {
            let id = String(bytes: bytes[i..<i + 4], encoding: .ascii)
            let size = Int(bytes[i + 4]) | Int(bytes[i + 5]) << 8 | Int(bytes[i + 6]) << 16 | Int(bytes[i + 7]) << 24
            if id == "data" {
                let start = i + 8
                let count = min(size, bytes.count - start) / 2
                return (0..<count).map { k in
                    Float(Int16(bitPattern: UInt16(bytes[start + 2 * k]) | UInt16(bytes[start + 2 * k + 1]) << 8)) / 32_768
                }
            }
            i += 8 + size
        }
        throw LocalModelError("No audio in \(url.path)")
    }

    private static func finish(_ failures: [String]) -> Int32 {
        if failures.isEmpty {
            print("Self-test passed.")
            return 0
        }
        print("Self-test failed: \(failures.count) check(s).")
        return 1
    }

    // MARK: Speech

    private final class Collector: @unchecked Sendable {
        private let lock = NSLock()
        private var finals: [String] = []
        func add(_ piece: SpeechPiece) {
            guard piece.isFinal, !piece.text.isEmpty else { return }
            lock.lock(); finals.append(piece.text); lock.unlock()
        }
        var text: String {
            lock.lock(); defer { lock.unlock() }
            return finals.joined(separator: " ")
        }
    }

    private static func speech(_ args: [String], index: Int) async -> Int32 {
        guard index + 1 < args.count else {
            print("Usage: --self-test-speech <audio file> --expect \"word,word\" [--locale en-US]")
            return 1
        }
        let url = URL(fileURLWithPath: args[index + 1])
        let expected = (value(after: "--expect", in: args) ?? "")
            .split(separator: ",")
            .map { $0.trimmingCharacters(in: .whitespaces).lowercased() }
            .filter { !$0.isEmpty }
        let localeID = value(after: "--locale", in: args) ?? "en-US"

        do {
            let locale = try await SpeechSetup.resolveLocale(localeID)
            print("\(SpeechEngine.best.name), \(locale.identifier). Installing it if needed…")
            try await SpeechSetup.installAssets(for: locale)
            // Two channels at once, like an online call ("Me" and "Them").
            let collector = Collector()
            let second = Collector()
            let channel = try await TranscriptionChannel.make(
                speaker: .them,
                locale: locale,
                vocabulary: ["Undertone"],
                audioFolder: nil,
                onPiece: { collector.add($0) },
                onError: { print("Speech error: \($0.localizedDescription)") }
            )
            var meChannel: TranscriptionChannel?
            do {
                meChannel = try await TranscriptionChannel.make(
                    speaker: .me, locale: locale, vocabulary: [], audioFolder: nil,
                    onPiece: { second.add($0) },
                    onError: { print("Second channel error: \($0.localizedDescription)") }
                )
            } catch {
                print("A second speech model could not start here (\(error.localizedDescription)); calls would use one mixed transcript.")
            }
            let file = try AVAudioFile(forReading: url)
            let format = file.processingFormat
            while file.framePosition < file.length {
                guard let buffer = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: 8_192) else { break }
                try file.read(into: buffer)
                if buffer.frameLength == 0 { break }
                channel.append(buffer)
                meChannel?.append(buffer)
            }
            if let meChannel {
                await meChannel.finish(timeout: 60)
                print("Second channel at the same time: \(second.text.isEmpty ? "no text" : second.text)")
            }
            await channel.finish(timeout: 60)
            let text = collector.text
            print("Transcript: \(text)")
            let lower = text.lowercased()
            let missing = expected.filter { !lower.contains($0) }
            if missing.isEmpty {
                print("Speech self-test passed.")
                return 0
            }
            print("Speech self-test failed. Missing: \(missing.joined(separator: ", "))")
            return 1
        } catch {
            print("Speech self-test could not run here: \(error.localizedDescription)")
            return 2
        }
    }

    // MARK: Claude

    private static func claude() async -> Int32 {
        guard let key = ProcessInfo.processInfo.environment["ANTHROPIC_API_KEY"], !key.isEmpty else {
            print("ANTHROPIC_API_KEY is not set; skipping the Claude check.")
            return 0
        }
        guard let starter = AppPaths.starterContext else {
            print("No starter context found.")
            return 1
        }
        let settings = UndertoneSettings()
        let library = ContextStore.load(from: starter)
        let factory = RequestFactory(settings: settings, library: library)
        let client = LLMClient(provider: .claude, anthropicKey: key, localBaseURL: settings.localBaseURL, localKey: nil)
        let segments = [
            Segment(speaker: .them, start: 0, end: 5, text: "Thanks for joining. We're reviewing the pilot with our first two customers."),
            Segment(speaker: .them, start: 6, end: 11, text: "Alex, can you explain in a sentence why churn matters for that?"),
        ]
        do {
            if let warm = factory.answerPrewarm() { await client.prewarm(warm) }
            for round in 1...2 {
                let reply = try await client.run(factory.answer(recent: segments, question: segments[1].text), timeout: 60)
                print("Answer \(round): first words after \(String(format: "%.2f", reply.firstTextAfter ?? -1)) s, cache read \(reply.cacheReadTokens ?? 0) tokens, written \(reply.cacheWriteTokens ?? 0)")
                print(reply.visibleText)
                if reply.visibleText.isEmpty { return 1 }
            }
            let explain = try await client.run(factory.explain(earlier: [], new: segments, alreadyExplained: []), timeout: 60)
            let cards = ExplainerParser.parse(explain.visibleText)
            print("Explainers: \(cards.map(\.term).joined(separator: ", "))")
            print("Claude self-test passed.")
            return 0
        } catch {
            print("Claude self-test failed: \(error.localizedDescription)")
            return 1
        }
    }
}
