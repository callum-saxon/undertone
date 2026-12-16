import XCTest
import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
@testable import UndertoneCore

/// Undertone's own model (llama.cpp's server), voice prints (sherpa-onnx) and
/// the meeting record kept in the company context. The server and voice
/// tests need the real programs: set UNDERTONE_LLAMA_SERVER to a llama-server
/// and UNDERTONE_SHERPA_LIB to the folder with libsherpa-onnx-c-api (CI does).
/// The small models are downloaded into UNDERTONE_MODEL_CACHE.
final class LocalModelTests: XCTestCase {
    static let repoRoot = URL(fileURLWithPath: #filePath)
        .deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()

    static var modelFolder: URL {
        let path = ProcessInfo.processInfo.environment["UNDERTONE_MODEL_CACHE"].flatMap { $0.isEmpty ? nil : $0 }
            ?? NSTemporaryDirectory() + "undertone-models"
        return URL(fileURLWithPath: path, isDirectory: true)
    }

    /// Downloads a small test file once.
    static func fetch(_ url: URL, to file: URL, bytes: Int64) throws -> URL {
        if ByteSize.isComplete(file.path, bytes: bytes) { return file }
        try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        try Self.get(URLRequest(url: url, timeoutInterval: 300)).write(to: file)
        return file
    }

    /// The body of a reply, waiting for it (test code only).
    static func get(_ request: URLRequest) throws -> Data {
        final class Box: @unchecked Sendable { var result: Result<Data, Error> = .failure(LocalModelError("No reply")) }
        let box = Box()
        let done = DispatchSemaphore(value: 0)
        URLSession.shared.dataTask(with: request) { data, _, error in
            box.result = data.map { .success($0) } ?? .failure(error ?? LocalModelError("No data"))
            done.signal()
        }.resume()
        done.wait()
        return try box.result.get()
    }

    func testTheModelListMatchesWindows() {
        XCTAssertEqual(BuiltInModels.find(nil).id, BuiltInModels.defaultID)
        XCTAssertEqual(UndertoneSettings().builtInModel, BuiltInModels.defaultID)
        XCTAssertEqual(BuiltInModels.find(BuiltInModels.defaultID).bytes, 2_497_281_120)
        XCTAssertEqual(BuiltInModels.find(BuiltInModels.testID).cacheType, "f16")
        XCTAssertEqual(BuiltInModels.find(BuiltInModels.defaultID).sizeText, "2.5 GB")
        XCTAssertEqual(ByteSize.text(26_530_589), "27 MB")
    }

    func testServerOptions() {
        let model = BuiltInModels.find(nil)
        let server = LocalModelServer(executable: "llama-server", modelPath: "/models/m.gguf", model: model,
                                      logFile: URL(fileURLWithPath: NSTemporaryDirectory() + "undertone-test.log"))
        let args = server.arguments()
        XCTAssertEqual(args[args.firstIndex(of: "--host")! + 1], "127.0.0.1")
        XCTAssertEqual(args[args.firstIndex(of: "--ctx-size")! + 1], "32768")
        XCTAssertEqual(args[args.firstIndex(of: "--port")! + 1], String(server.port))
        XCTAssertEqual(args[args.firstIndex(of: "--parallel")! + 1], "1")
        let small = server.arguments(memoryBytes: 16_000_000_000)
        let big = server.arguments(memoryBytes: 32_000_000_000)
        XCTAssertEqual(small[small.firstIndex(of: "--cache-type-k")! + 1], "q8_0")
        XCTAssertEqual(big[big.firstIndex(of: "--cache-type-v")! + 1], "f16")
        XCTAssertEqual(LocalModelServer.cacheType(for: BuiltInModels.find(BuiltInModels.testID), memoryBytes: 8_000_000_000), "f16")
        XCTAssertEqual(args[args.firstIndex(of: "--slot-save-path")! + 1], "/models/cache")
        XCTAssertFalse(args.contains("--device"))
        XCTAssertEqual(server.arguments(withoutGPU: true).last, "none")
        XCTAssertTrue(server.baseURL.hasPrefix("http://127.0.0.1:"))
        XCTAssertGreaterThan(server.port, 0)
    }

    func testTheTinyModelAnswers() async throws {
        guard let executable = LocalModelServer.findExecutable(in: nil) else {
            throw XCTSkip("Set UNDERTONE_LLAMA_SERVER to run this.")
        }
        let tiny = BuiltInModels.find(BuiltInModels.testID)
        let modelFile = try Self.fetch(tiny.url, to: BuiltInModels.path(for: tiny, in: Self.modelFolder), bytes: tiny.bytes)
        let log = URL(fileURLWithPath: NSTemporaryDirectory() + "undertone-llama-\(UUID().uuidString).log")
        let server = LocalModelServer(executable: executable, modelPath: modelFile.path, model: tiny, logFile: log)
        defer { server.close() }

        try await server.waitReady()
        XCTAssertTrue(server.isRunning)
        try await server.waitReady()  // a second call reuses the running server

        var settings = UndertoneSettings()
        settings.provider = .builtIn
        settings.builtInModel = tiny.id
        let factory = RequestFactory(settings: settings, library: ContextLibrary(documents: [
            ContextDocument(path: "a.md", text: "Acme makes medicines."),
        ]))
        var request = factory.explain(earlier: [], new: [Segment(speaker: .them, start: 0, end: 3, text: "The 16S results are in.")],
                                      alreadyExplained: [])
        request.maxTokens = 200
        var urlRequest = URLRequest(url: OpenAICompatibleAPI.endpoint(baseURL: server.baseURL)!, timeoutInterval: 120)
        urlRequest.httpMethod = "POST"
        urlRequest.setValue("application/json", forHTTPHeaderField: "Content-Type")
        urlRequest.httpBody = OpenAICompatibleAPI.body(for: request, stream: false, structuredOutput: true).encoded()
        let reply = try Self.get(urlRequest)

        // The tiny model writes nonsense, but held to the schema it is JSON with cards.
        let outer = try JSONSerialization.jsonObject(with: reply) as? [String: Any]
        let message = ((outer?["choices"] as? [[String: Any]])?.first?["message"] as? [String: Any])?["content"] as? String
        let content = try XCTUnwrap(message)
        let inner = try JSONSerialization.jsonObject(with: Data(content.utf8)) as? [String: Any]
        XCTAssertNotNil(inner?["cards"])
        XCTAssertTrue(try String(contentsOf: log, encoding: .utf8).contains("Ready after"))

        server.stop()
        XCTAssertFalse(server.isRunning)
    }

    func testReadingsAreNamedByModelAndContext() {
        var settings = UndertoneSettings()
        settings.provider = .builtIn
        func prewarm(_ text: String) -> ChatRequest {
            RequestFactory(settings: settings, library: ContextLibrary(documents: [ContextDocument(path: "a.md", text: text)])).answerPrewarm()!
        }
        let key = LocalModelServer.promptKey(modelID: "m", request: prewarm("Acme makes medicines."))
        XCTAssertTrue(key.hasPrefix("context-") && key.count == 24, key)
        XCTAssertEqual(key, LocalModelServer.promptKey(modelID: "m", request: prewarm("Acme makes medicines.")))
        XCTAssertNotEqual(key, LocalModelServer.promptKey(modelID: "m", request: prewarm("Acme makes vaccines.")))
        XCTAssertNotEqual(key, LocalModelServer.promptKey(modelID: "other", request: prewarm("Acme makes medicines.")))
        // The transcript and question come after the context, so they do not change the name.
        let answer = RequestFactory(settings: settings, library: ContextLibrary(documents: [
            ContextDocument(path: "a.md", text: "Acme makes medicines."),
        ])).answer(recent: [Segment(speaker: .them, start: 0, end: 3, text: "What does Acme do?")], question: "What does Acme do?")
        XCTAssertEqual(key, LocalModelServer.promptKey(modelID: "m", request: answer))
    }

    func testAReadingOfTheContextIsSavedAndLoadedInTheNextMeeting() async throws {
        guard let executable = LocalModelServer.findExecutable(in: nil) else {
            throw XCTSkip("Set UNDERTONE_LLAMA_SERVER to run this.")
        }
        let tiny = BuiltInModels.find(BuiltInModels.testID)
        let modelFile = try Self.fetch(tiny.url, to: BuiltInModels.path(for: tiny, in: Self.modelFolder), bytes: tiny.bytes)
        let folder = URL(fileURLWithPath: NSTemporaryDirectory() + "undertone-llama-\(UUID().uuidString)", isDirectory: true)
        let cache = folder.appendingPathComponent("cache", isDirectory: true)
        var settings = UndertoneSettings()
        settings.provider = .builtIn
        settings.builtInModel = tiny.id
        settings.builtInContextCharacters = 2_000
        let factory = RequestFactory(settings: settings, library: ContextLibrary(documents: [
            ContextDocument(path: "a.md", text: "Acme makes medicines and vaccines."),
        ]))
        var prewarm = try XCTUnwrap(factory.answerPrewarm())
        prewarm.maxTokens = 1

        let first = LocalModelServer(executable: executable, modelPath: modelFile.path, model: tiny,
                                     logFile: folder.appendingPathComponent("first.log"), promptCacheFolder: cache)
        let key = first.key(for: prewarm)
        XCTAssertFalse(first.hasSaved(key))
        try await first.waitReady()
        var urlRequest = URLRequest(url: OpenAICompatibleAPI.endpoint(baseURL: first.baseURL)!, timeoutInterval: 120)
        urlRequest.httpMethod = "POST"
        urlRequest.setValue("application/json", forHTTPHeaderField: "Content-Type")
        urlRequest.httpBody = OpenAICompatibleAPI.body(for: prewarm, stream: false).encoded()
        _ = try Self.get(urlRequest)
        await first.save(key)
        XCTAssertTrue(first.hasSaved(key))
        first.close()

        // A new server, as in the next meeting, loads the saved reading instead of reading again.
        let secondLog = folder.appendingPathComponent("second.log")
        let second = LocalModelServer(executable: executable, modelPath: modelFile.path, model: tiny, logFile: secondLog, promptCacheFolder: cache)
        defer { second.close() }
        try await second.waitReady()
        let restored = await second.restore(key)
        XCTAssertTrue(restored)
        XCTAssertTrue(try String(contentsOf: secondLog, encoding: .utf8).contains("Loaded the saved reading"))

        // Only the newest few readings are kept.
        for i in 0...LocalModelServer.savedReadingsKept { await second.save(String(format: "context-%016d", i)) }
        let saved = try FileManager.default.contentsOfDirectory(atPath: cache.path).filter { $0.hasSuffix(".bin") }
        XCTAssertEqual(saved.count, LocalModelServer.savedReadingsKept)
        let missing = await second.restore("context-ffffffffffffffff")
        XCTAssertFalse(missing)
    }

    func testAMissingModelFileGivesAPlainMessage() async throws {
        guard let executable = LocalModelServer.findExecutable(in: nil) else {
            throw XCTSkip("Set UNDERTONE_LLAMA_SERVER to run this.")
        }
        let log = URL(fileURLWithPath: NSTemporaryDirectory() + "undertone-llama-\(UUID().uuidString).log")
        let server = LocalModelServer(executable: executable, modelPath: "/no/such/model.gguf",
                                      model: BuiltInModels.find(BuiltInModels.testID), logFile: log)
        defer { server.close() }
        do {
            try await server.waitReady()
            XCTFail("It should not start without a model.")
        } catch {
            XCTAssertTrue(error.localizedDescription.contains("stopped while loading"), error.localizedDescription)
        }
    }

    func testVoicePrintsTellTwoVoicesApart() throws {
        guard let folder = ProcessInfo.processInfo.environment["UNDERTONE_SHERPA_LIB"], !folder.isEmpty else {
            throw XCTSkip("Set UNDERTONE_SHERPA_LIB to run this.")
        }
        let model = try Self.fetch(VoiceModels.url, to: VoiceModels.path(in: Self.modelFolder), bytes: VoiceModels.bytes)
        let printer = try SherpaVoicePrinter(modelPath: model.path, libraryFolder: URL(fileURLWithPath: folder))
        defer { printer.close() }
        let speech = try Self.readWav(Self.repoRoot.appendingPathComponent("shared/test-audio/jfk.wav"))
        // The same recording played faster sounds like someone else (higher and quicker).
        let other = Resample.linear(speech, from: 16_000 * 1.35, to: 16_000)
        let a1 = try XCTUnwrap(printer.print(Array(speech[0..<48_000])))
        let a2 = try XCTUnwrap(printer.print(Array(speech[64_000..<112_000])))
        let b = try XCTUnwrap(printer.print(Array(other[0..<48_000])))
        XCTAssertEqual(a1.count, printer.dimensions)
        XCTAssertNil(printer.print([Float](repeating: 0, count: 4_000)))
        XCTAssertGreaterThan(Self.cosine(a1, a2), Self.cosine(a1, b))

        // The clusterer keeps the two apart.
        var clusterer = VoiceClusterer()
        XCTAssertEqual(clusterer.assign(a1, seconds: 3), 1)
        XCTAssertEqual(clusterer.assign(b, seconds: 3), 2)
        XCTAssertEqual(clusterer.assign(a2, seconds: 3), 1)
    }

    func testMeetingsAreAddedToTheCompanyContextOnce() throws {
        let root = URL(fileURLWithPath: NSTemporaryDirectory()).appendingPathComponent("undertone-journal-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: root) }
        var settings = UndertoneSettings()
        settings.userName = "Alex Morgan"
        var record = MeetingRecord(id: UUID(), title: "Bridging study plan", startedAt: Date(timeIntervalSince1970: 1_797_000_000),
                                   endedAt: nil, mode: .online,
                                   segments: [Segment(speaker: .them, start: 1, end: 4, text: "When does it start?", voice: 2)],
                                   cards: [])
        let first = try ContextJournalStore.save(in: root, record: record, notes: "# Bridging study plan\n\n## Summary\nAgreed.", settings: settings)
        XCTAssertTrue(FileManager.default.fileExists(atPath: root.appendingPathComponent("Undertone/README.md").path))
        let text = try String(contentsOf: first, encoding: .utf8)
        XCTAssertTrue(text.contains(ContextJournal.idLine(record.id)))
        XCTAssertTrue(text.contains("**Speaker 2**"))

        // Written again with a new title: the old file is replaced.
        record.title = "Japan timeline"
        let second = try ContextJournalStore.save(in: root, record: record, notes: "## Summary\nMoved to spring.", settings: settings)
        let files = try FileManager.default.contentsOfDirectory(atPath: root.appendingPathComponent("Undertone/Meetings").path)
        XCTAssertEqual(files, [second.lastPathComponent])
        XCTAssertTrue(second.lastPathComponent.contains("Japan timeline"))

        // Notes only.
        var brief = settings
        brief.addTranscriptsToContext = false
        let notesOnly = try ContextJournalStore.save(in: root, record: record, notes: "## Summary\nMoved.", settings: brief)
        XCTAssertFalse(try String(contentsOf: notesOnly, encoding: .utf8).contains("## Transcript"))

        // Read back, the meeting is in the journal, not in the notes sent whole.
        let library = ContextLibrary(documents: [
            ContextDocument(path: "Undertone/Meetings/\(notesOnly.lastPathComponent)", text: "Moved."),
            ContextDocument(path: "company.md", text: "Acme."),
        ])
        XCTAssertEqual(library.notes.map(\.path), ["company.md"])
        XCTAssertEqual(library.journal.count, 1)
    }

    func testResampling() {
        XCTAssertEqual(Resample.linear([0, 1, 2, 3], from: 16_000, to: 16_000), [0, 1, 2, 3])
        XCTAssertEqual(Resample.linear([0, 2, 4, 6], from: 32_000, to: 16_000), [0, 4])
        XCTAssertEqual(Resample.linear([0, 2], from: 8_000, to: 16_000), [0, 1, 2, 2])
        XCTAssertEqual(Resample.linear([], from: 8_000, to: 16_000), [])
    }

    /// 16 kHz mono samples from a 16-bit WAV file.
    static func readWav(_ url: URL) throws -> [Float] {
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

    static func cosine(_ a: [Float], _ b: [Float]) -> Double {
        var dot = 0.0, la = 0.0, lb = 0.0
        for (x, y) in zip(a, b) {
            dot += Double(x * y)
            la += Double(x * x)
            lb += Double(y * y)
        }
        return dot / (la.squareRoot() * lb.squareRoot())
    }
}
