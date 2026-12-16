import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
#if canImport(Glibc)
import Glibc
#elseif canImport(Darwin)
import Darwin
#endif

/// "2.5 GB" or "190 MB", as the Windows app writes sizes.
public enum ByteSize {
    public static func text(_ bytes: Int64) -> String {
        bytes >= 1_000_000_000
            ? String(format: "%.1f GB", Double(bytes) / 1e9)
            : String(format: "%.0f MB", Double(bytes) / 1e6)
    }

    /// True when the file is there and has the size it should.
    public static func isComplete(_ path: String, bytes: Int64) -> Bool {
        guard let attributes = try? FileManager.default.attributesOfItem(atPath: path),
              let size = attributes[.size] as? NSNumber else { return false }
        return size.int64Value == bytes
    }
}

/// A model Undertone can run itself, with llama.cpp, on this computer.
public struct BuiltInModel: Sendable, Equatable, Identifiable {
    public let id: String
    public let name: String
    public let fileName: String
    public let url: URL
    public let bytes: Int64
    /// How much text the model reads at once (prompt and reply together).
    public let contextTokens: Int
    public let about: String
    /// How the server stores what it has read: q8_0 halves the memory, f16 suits tiny models.
    public let cacheType: String

    public var sizeText: String { ByteSize.text(bytes) }
}

/// The models on offer for Undertone's own AI. They are open models (Apache
/// 2.0), downloaded once and run on this computer, so no account, key or
/// internet connection is needed during meetings and nothing leaves the
/// computer. The same list as the Windows app's BuiltInModels.
public enum BuiltInModels {
    public static let defaultID = "qwen3-4b-instruct-2507"
    public static let testID = "stories-260k"

    public static let all: [BuiltInModel] = [
        BuiltInModel(
            id: defaultID, name: "Standard: Qwen3 4B", fileName: "Qwen3-4B-Instruct-2507-Q4_K_M.gguf",
            url: hub("unsloth/Qwen3-4B-Instruct-2507-GGUF", "Qwen3-4B-Instruct-2507-Q4_K_M.gguf"),
            bytes: 2_497_281_120, contextTokens: 32_768,
            about: "Recommended. Runs on most laptops with 16 GB of memory.", cacheType: "q8_0"),
        BuiltInModel(
            id: "qwen3-30b-a3b-instruct-2507", name: "Large: Qwen3 30B-A3B", fileName: "Qwen3-30B-A3B-Instruct-2507-Q4_K_M.gguf",
            url: hub("unsloth/Qwen3-30B-A3B-Instruct-2507-GGUF", "Qwen3-30B-A3B-Instruct-2507-Q4_K_M.gguf"),
            bytes: 18_556_686_752, contextTokens: 32_768,
            about: "Better answers and notes, about as quick. Needs 32 GB of memory or more.", cacheType: "q8_0"),
        BuiltInModel(
            id: testID, name: "Tiny (for testing)", fileName: "stories260K.gguf",
            url: hub("ggml-org/models", "tinyllamas/stories260K.gguf"),
            bytes: 1_185_376, contextTokens: 2_048,
            about: "Used by the self-tests. Writes nonsense.", cacheType: "f16"),
    ]

    /// The model with this id, or the default one.
    public static func find(_ id: String?) -> BuiltInModel {
        all.first { $0.id == id } ?? all.first { $0.id == defaultID }!
    }

    public static func path(for model: BuiltInModel, in folder: URL) -> URL {
        folder.appendingPathComponent(model.fileName)
    }

    public static func isInstalled(_ model: BuiltInModel, in folder: URL) -> Bool {
        ByteSize.isComplete(path(for: model, in: folder).path, bytes: model.bytes)
    }

    private static func hub(_ repository: String, _ file: String) -> URL {
        URL(string: "https://huggingface.co/\(repository)/resolve/main/\(file)")!
    }
}

public struct LocalModelError: LocalizedError, Sendable {
    public let message: String
    public init(_ message: String) { self.message = message }
    public var errorDescription: String? { message }
}

/// Runs Undertone's own model: llama.cpp's llama-server, shipped inside the
/// app, started on this computer and reachable only from it (127.0.0.1). It
/// speaks the same OpenAI chat format as Ollama or LM Studio, so the rest of
/// the app talks to it like any local model server.
///
/// The server keeps the start of recent prompts (the company context) ready,
/// so after the first question of a meeting, later ones only need the new
/// part of the transcript read. Its reading of the context is also saved to
/// disk (see `save(_:)`), so later meetings start from it in a second instead
/// of reading the context again. The same jobs as the Windows app's
/// LocalModelServer.
public final class LocalModelServer: @unchecked Sendable {
    public let executable: String
    public let modelPath: String
    public let model: BuiltInModel
    public let logFile: URL
    /// Where readings of the context are saved; "cache" beside the model by default.
    public let promptCacheFolder: URL
    public let port: Int
    /// How many saved readings to keep (each is a few hundred MB).
    public static let savedReadingsKept = 2
    public var baseURL: String { "http://127.0.0.1:\(port)/v1" }
    public var modelID: String { model.id }

    private let lock = NSLock()
    private var process: Process?
    private var log: FileHandle?
    private var starting: Task<Void, Error>?
    private var loading = false
    private var cpuOnly = false
    /// Saved readings already in the running server's memory.
    private var loaded: Set<String> = []

    public init(executable: String, modelPath: String, model: BuiltInModel, logFile: URL, promptCacheFolder: URL? = nil) {
        self.executable = executable
        self.modelPath = modelPath
        self.model = model
        self.logFile = logFile
        self.promptCacheFolder = promptCacheFolder
            ?? URL(fileURLWithPath: modelPath).deletingLastPathComponent().appendingPathComponent("cache", isDirectory: true)
        self.port = Self.freePort()
    }

    public var isRunning: Bool {
        lock.lock(); defer { lock.unlock() }
        return process?.isRunning == true
    }

    /// The llama-server set in UNDERTONE_LLAMA_SERVER, or the one shipped in `folder`.
    public static func findExecutable(in folder: URL?) -> String? {
        if let custom = ProcessInfo.processInfo.environment["UNDERTONE_LLAMA_SERVER"], !custom.isEmpty,
           FileManager.default.isExecutableFile(atPath: custom) {
            return custom
        }
        guard let folder else { return nil }
        let shipped = folder.appendingPathComponent("llama-server").path
        return FileManager.default.isExecutableFile(atPath: shipped) ? shipped : nil
    }

    /// How the server stores what it has read. Full-size (f16) read the
    /// context about a third faster than half-size (q8_0) on an Intel Iris Xe
    /// laptop (measured 16 Dec 2026), but takes twice the memory: 4.8 GB for
    /// the standard model's 32K tokens. So full-size where there is room.
    public static func cacheType(for model: BuiltInModel, memoryBytes: UInt64) -> String {
        model.cacheType == "q8_0" && memoryBytes >= 20_000_000_000 ? "f16" : model.cacheType
    }

    /// The command-line options, kept here so they can be read and tested.
    public func arguments(withoutGPU: Bool = false, memoryBytes: UInt64 = ProcessInfo.processInfo.physicalMemory) -> [String] {
        let cacheType = Self.cacheType(for: model, memoryBytes: memoryBytes)
        var args = [
            "--model", modelPath,
            "--alias", model.id,
            "--host", "127.0.0.1",
            "--port", String(port),
            "--ctx-size", String(model.contextTokens),
            // One request at a time, so answers, explanations and notes all reuse the one
            // reading of the company context (an explanation is dropped when a question comes).
            "--parallel", "1",
            // Half-size memory for the context on computers with less memory (see cacheType(for:)).
            "--cache-type-k", cacheType, "--cache-type-v", cacheType,
            // Keeps the company context ready in memory between questions.
            "--cache-ram", "1024",
            // Lets the reading of the context be saved to disk and loaded again (save, restore).
            "--slot-save-path", promptCacheFolder.path,
            "--no-webui",
        ]
        if withoutGPU { args += ["--device", "none"] }
        return args
    }

    /// Starts the server (once) and waits until the model is loaded. Safe to
    /// call many times: later calls wait for the same start.
    public func waitReady() async throws {
        let task: Task<Void, Error> = lock.withLock {
            if let starting, loading || process?.isRunning == true { return starting }
            loading = true
            let task = Task { [self] in
                defer { lock.withLock { loading = false } }
                try await start()
            }
            starting = task
            return task
        }
        try await task.value
    }

    private func start() async throws {
        do {
            try await launchAndWait(withoutGPU: lock.withLock { cpuOnly })
        } catch let error as LocalModelError where !lock.withLock({ cpuOnly }) {
            // Some graphics drivers fail while the model loads; the processor alone always works.
            _ = error
            lock.withLock { cpuOnly = true }
            write("Trying again without the graphics card.")
            try await launchAndWait(withoutGPU: true)
        }
    }

    private func launchAndWait(withoutGPU: Bool) async throws {
        stop()
        let started = Process()
        started.executableURL = URL(fileURLWithPath: executable)
        started.arguments = arguments(withoutGPU: withoutGPU)
        started.currentDirectoryURL = URL(fileURLWithPath: executable).deletingLastPathComponent()
        try? FileManager.default.createDirectory(at: promptCacheFolder, withIntermediateDirectories: true)
        try lock.withLock {
            if log == nil {
                try? FileManager.default.createDirectory(at: logFile.deletingLastPathComponent(), withIntermediateDirectories: true)
                _ = FileManager.default.createFile(atPath: logFile.path, contents: nil)
                log = try? FileHandle(forWritingTo: logFile)
            }
            if let log {
                started.standardOutput = log
                started.standardError = log
            } else {
                started.standardOutput = FileHandle.nullDevice
                started.standardError = FileHandle.nullDevice
            }
            writeLocked("Starting \(model.name) on port \(port)\(withoutGPU ? " (processor only)" : "").")
            do {
                try started.run()
            } catch {
                throw LocalModelError("The model server could not start: \(error.localizedDescription)")
            }
            process = started
        }

        // Loading 2.5 GB from disk takes seconds on an SSD and longer on a slow disk.
        let clock = Date()
        let health = URL(string: "http://127.0.0.1:\(port)/health")!
        while Date().timeIntervalSince(clock) < 300 {
            if !started.isRunning {
                throw LocalModelError("Undertone's AI model stopped while loading (code \(started.terminationStatus)). \(hint())")
            }
            if await Self.isHealthy(health) {
                write(String(format: "Ready after %.1f s.", Date().timeIntervalSince(clock)))
                return
            }
            try? await Task.sleep(nanoseconds: 250_000_000)
        }
        stop()
        throw LocalModelError("Undertone's AI model took more than five minutes to load. " + hint())
    }

    private static func isHealthy(_ url: URL) async -> Bool {
        var request = URLRequest(url: url, timeoutInterval: 5)
        request.httpMethod = "GET"
        return await withCheckedContinuation { continuation in
            URLSession.shared.dataTask(with: request) { _, response, _ in
                continuation.resume(returning: (response as? HTTPURLResponse)?.statusCode == 200)
            }.resume()
        }
    }

    private func hint() -> String {
        let memory = Int64(ProcessInfo.processInfo.physicalMemory)
        let needed = model.bytes + 2_500_000_000
        return memory > 0 && memory < needed
            ? "This computer has \(ByteSize.text(memory)) of memory and the model needs about \(ByteSize.text(needed)). Close other apps, or use Claude in Settings, under AI."
            : "Details are in \(logFile.path)."
    }

    private func write(_ line: String) {
        lock.withLock { writeLocked(line) }
    }

    private func writeLocked(_ line: String) {
        let formatter = DateFormatter()
        formatter.dateFormat = "HH:mm:ss"
        log?.write(Data("\(formatter.string(from: Date())) \(line)\n".utf8))
    }

    /// Ends the server. The next request starts it again.
    public func stop() {
        let old: Process? = lock.withLock {
            let old = process
            process = nil
            loaded.removeAll()
            return old
        }
        guard let old, old.isRunning else { return }
        old.terminate()
        let deadline = Date().addingTimeInterval(5)
        while old.isRunning && Date() < deadline { usleep(50_000) }
        if old.isRunning { kill(old.processIdentifier, SIGKILL) }
    }

    // MARK: Saved readings of the company context

    /// Names the reading of a request's opening (the company context and the
    /// instructions, which come first in every request to this server), so a
    /// reading saved in one meeting is found again in the next while neither
    /// the context nor the model has changed.
    public func key(for request: ChatRequest) -> String { Self.promptKey(modelID: model.id, request: request) }

    public static func promptKey(modelID: String, request: ChatRequest) -> String {
        let system = OpenAICompatibleAPI.body(for: request, stream: false)["messages"]?[0]?["content"]?.stringValue ?? ""
        // FNV-1a, 64 bits: enough to tell readings apart, and the same on macOS and Linux.
        var hash: UInt64 = 0xcbf2_9ce4_8422_2325
        for byte in (modelID + "\n" + system).utf8 {
            hash ^= UInt64(byte)
            hash &*= 0x0000_0100_0000_01b3
        }
        return "context-" + String(format: "%016llx", hash)
    }

    private func file(for key: String) -> URL { promptCacheFolder.appendingPathComponent(key + ".bin") }

    /// True when a reading with this key is saved on disk.
    public func hasSaved(_ key: String) -> Bool { FileManager.default.fileExists(atPath: file(for: key).path) }

    /// Loads a saved reading into the running server. True when the server
    /// now holds it (loaded now or earlier); false when there is none or it
    /// could not be loaded (the context is then read as usual).
    public func restore(_ key: String) async -> Bool {
        if lock.withLock({ loaded.contains(key) }) { return true }
        guard hasSaved(key) else { return false }
        let clock = Date()
        guard await slot("restore", key) else { return false }
        lock.withLock { _ = loaded.insert(key) }
        try? FileManager.default.setAttributes([.modificationDate: Date()], ofItemAtPath: file(for: key).path)
        write(String(format: "Loaded the saved reading of the company context in %.1f s.", Date().timeIntervalSince(clock)))
        return true
    }

    /// Saves the server's reading of the last prompt, and removes all but the newest few readings.
    public func save(_ key: String) async {
        guard await slot("save", key) else { return }
        lock.withLock { _ = loaded.insert(key) }
        write("Saved the reading of the company context, so the next meeting starts from it.")
        let files = (try? FileManager.default.contentsOfDirectory(at: promptCacheFolder, includingPropertiesForKeys: [.contentModificationDateKey]))?
            .filter { $0.lastPathComponent.hasPrefix("context-") && $0.pathExtension == "bin" } ?? []
        let newestFirst = files.sorted {
            let a = (try? $0.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate) ?? .distantPast
            let b = (try? $1.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate) ?? .distantPast
            return a > b
        }
        for old in newestFirst.dropFirst(Self.savedReadingsKept) { try? FileManager.default.removeItem(at: old) }
    }

    private func slot(_ action: String, _ key: String) async -> Bool {
        var request = URLRequest(url: URL(string: "http://127.0.0.1:\(port)/slots/0?action=\(action)")!, timeoutInterval: 120)
        request.httpMethod = "POST"
        request.setValue("application/json", forHTTPHeaderField: "content-type")
        request.httpBody = JSONValue.object(["filename": .string(key + ".bin")]).encoded()
        let (status, body): (Int, String) = await withCheckedContinuation { continuation in
            URLSession.shared.dataTask(with: request) { data, response, error in
                let status = (response as? HTTPURLResponse)?.statusCode ?? 0
                let text = data.map { String(decoding: $0, as: UTF8.self) } ?? error?.localizedDescription ?? ""
                continuation.resume(returning: (status, text))
            }.resume()
        }
        if status == 200 { return true }
        write("Could not \(action) the reading of the context: \(status) \(body)")
        return false
    }

    /// Ends the server and closes its log.
    public func close() {
        stop()
        lock.withLock {
            try? log?.close()
            log = nil
        }
    }

    deinit {
        if process?.isRunning == true { process?.terminate() }
    }

    /// A port nothing else is using on this computer.
    static func freePort() -> Int {
        #if canImport(Glibc)
        let fd = socket(AF_INET, Int32(SOCK_STREAM.rawValue), 0)
        #else
        let fd = socket(AF_INET, SOCK_STREAM, 0)
        #endif
        let fallback = 18_000 + Int.random(in: 0..<2_000)
        guard fd >= 0 else { return fallback }
        #if canImport(Glibc)
        defer { _ = Glibc.close(fd) }
        #else
        defer { _ = Darwin.close(fd) }
        #endif
        var address = sockaddr_in()
        address.sin_family = sa_family_t(AF_INET)
        address.sin_port = 0
        address.sin_addr.s_addr = inet_addr("127.0.0.1")
        #if canImport(Darwin)
        address.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        #endif
        var length = socklen_t(MemoryLayout<sockaddr_in>.size)
        let bound = withUnsafeMutablePointer(to: &address) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(fd, $0, length) }
        }
        guard bound == 0 else { return fallback }
        let named = withUnsafeMutablePointer(to: &address) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { getsockname(fd, $0, &length) }
        }
        guard named == 0 else { return fallback }
        return Int(UInt16(bigEndian: address.sin_port))
    }
}
