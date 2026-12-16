import Foundation
#if canImport(Glibc)
import Glibc
#elseif canImport(Darwin)
import Darwin
#endif

/// Makes a voice print for a phrase: numbers that describe how the speaker sounds.
public protocol VoicePrinter: AnyObject, Sendable {
    /// The print for 16 kHz mono audio, or nil when the phrase is too short to tell.
    func print(_ samples: [Float]) -> [Float]?
}

/// The voice model: WeSpeaker's ResNet34, trained on thousands of speakers
/// (VoxCeleb), run by sherpa-onnx on this computer. It reads pitch, tone and
/// timbre from about a second of speech; it never stores who anyone is.
public enum VoiceModels {
    public static let fileName = "wespeaker_en_voxceleb_resnet34_LM.onnx"
    public static let bytes: Int64 = 26_530_589
    public static let url = URL(string: "https://huggingface.co/csukuangfj/speaker-embedding-models/resolve/main/\(fileName)")!

    public static func path(in folder: URL) -> URL { folder.appendingPathComponent(fileName) }

    public static func isInstalled(in folder: URL) -> Bool {
        ByteSize.isComplete(path(in: folder).path, bytes: bytes)
    }
}

/// Voice prints from sherpa-onnx's C library, loaded when first needed from
/// the folder it ships in (inside the app, beside onnxruntime). One phrase at
/// a time; safe to call from any thread. The same as the Windows app's
/// SherpaVoicePrinter, which uses sherpa-onnx's .NET package.
public final class SherpaVoicePrinter: VoicePrinter, @unchecked Sendable {
    public static let sampleRate = 16_000

    private struct Config {
        var model: UnsafePointer<CChar>?
        var numThreads: Int32
        var debug: Int32
        var provider: UnsafePointer<CChar>?
    }

    private typealias Create = @convention(c) (UnsafeRawPointer) -> OpaquePointer?
    private typealias Destroy = @convention(c) (OpaquePointer?) -> Void
    private typealias Dim = @convention(c) (OpaquePointer?) -> Int32
    private typealias CreateStream = @convention(c) (OpaquePointer?) -> OpaquePointer?
    private typealias IsReady = @convention(c) (OpaquePointer?, OpaquePointer?) -> Int32
    private typealias Compute = @convention(c) (OpaquePointer?, OpaquePointer?) -> UnsafePointer<Float>?
    private typealias DestroyEmbedding = @convention(c) (UnsafePointer<Float>?) -> Void
    private typealias AcceptWaveform = @convention(c) (OpaquePointer?, Int32, UnsafePointer<Float>?, Int32) -> Void
    private typealias InputFinished = @convention(c) (OpaquePointer?) -> Void
    private typealias DestroyStream = @convention(c) (OpaquePointer?) -> Void

    private let lock = NSLock()
    private var extractor: OpaquePointer?
    private let destroy: Destroy
    private let createStream: CreateStream
    private let isReady: IsReady
    private let compute: Compute
    private let destroyEmbedding: DestroyEmbedding
    private let acceptWaveform: AcceptWaveform
    private let inputFinished: InputFinished
    private let destroyStream: DestroyStream
    public let dimensions: Int

    /// - Parameter libraryFolder: where libsherpa-onnx-c-api and libonnxruntime are.
    public init(modelPath: String, libraryFolder: URL, threads: Int = 2) throws {
        #if os(macOS)
        let suffix = "dylib"
        #else
        let suffix = "so"
        #endif
        // onnxruntime first, so the sherpa library finds it already loaded.
        _ = dlopen(libraryFolder.appendingPathComponent("libonnxruntime.\(suffix)").path, RTLD_NOW | RTLD_GLOBAL)
        let path = libraryFolder.appendingPathComponent("libsherpa-onnx-c-api.\(suffix)").path
        guard let library = dlopen(path, RTLD_NOW | RTLD_LOCAL) else {
            let reason = dlerror().map { String(cString: $0) } ?? path
            throw LocalModelError("The voice model's library could not be loaded: \(reason)")
        }
        func symbol<T>(_ name: String, as type: T.Type) throws -> T {
            guard let pointer = dlsym(library, name) else {
                throw LocalModelError("The voice model's library has no \(name).")
            }
            return unsafeBitCast(pointer, to: type)
        }
        let create = try symbol("SherpaOnnxCreateSpeakerEmbeddingExtractor", as: Create.self)
        destroy = try symbol("SherpaOnnxDestroySpeakerEmbeddingExtractor", as: Destroy.self)
        let dim = try symbol("SherpaOnnxSpeakerEmbeddingExtractorDim", as: Dim.self)
        createStream = try symbol("SherpaOnnxSpeakerEmbeddingExtractorCreateStream", as: CreateStream.self)
        isReady = try symbol("SherpaOnnxSpeakerEmbeddingExtractorIsReady", as: IsReady.self)
        compute = try symbol("SherpaOnnxSpeakerEmbeddingExtractorComputeEmbedding", as: Compute.self)
        destroyEmbedding = try symbol("SherpaOnnxSpeakerEmbeddingExtractorDestroyEmbedding", as: DestroyEmbedding.self)
        acceptWaveform = try symbol("SherpaOnnxOnlineStreamAcceptWaveform", as: AcceptWaveform.self)
        inputFinished = try symbol("SherpaOnnxOnlineStreamInputFinished", as: InputFinished.self)
        destroyStream = try symbol("SherpaOnnxDestroyOnlineStream", as: DestroyStream.self)

        guard FileManager.default.fileExists(atPath: modelPath) else {
            throw LocalModelError("The voice model is missing: \(modelPath)")
        }
        let made: OpaquePointer? = modelPath.withCString { model in
            "cpu".withCString { provider in
                var config = Config(model: model, numThreads: Int32(threads), debug: 0, provider: provider)
                return withUnsafePointer(to: &config) { create(UnsafeRawPointer($0)) }
            }
        }
        guard let made else { throw LocalModelError("The voice model could not be read: \(modelPath)") }
        extractor = made
        dimensions = Int(dim(made))
    }

    public func print(_ samples: [Float]) -> [Float]? {
        if samples.count < Self.sampleRate / 2 { return nil }
        lock.lock(); defer { lock.unlock() }
        guard let extractor, let stream = createStream(extractor) else { return nil }
        defer { destroyStream(stream) }
        samples.withUnsafeBufferPointer { buffer in
            acceptWaveform(stream, Int32(Self.sampleRate), buffer.baseAddress, Int32(buffer.count))
        }
        inputFinished(stream)
        guard isReady(extractor, stream) != 0, let embedding = compute(extractor, stream) else { return nil }
        defer { destroyEmbedding(embedding) }
        return Array(UnsafeBufferPointer(start: embedding, count: dimensions))
    }

    /// Frees the model. Later calls to `print` return nil.
    public func close() {
        lock.lock(); defer { lock.unlock() }
        if let extractor { destroy(extractor) }
        extractor = nil
    }

    deinit { close() }
}

/// Changes the sample rate of mono audio by straight-line interpolation,
/// which is enough for voice prints.
public enum Resample {
    public static func linear(_ samples: [Float], from source: Double, to target: Double) -> [Float] {
        guard source > 0, target > 0, !samples.isEmpty else { return [] }
        if source == target { return samples }
        let count = Int(Double(samples.count) * target / source)
        let step = source / target
        var out = [Float](repeating: 0, count: count)
        for i in 0..<count {
            let position = Double(i) * step
            let left = min(Int(position), samples.count - 1)
            let right = min(left + 1, samples.count - 1)
            let fraction = Float(position - Double(left))
            out[i] = samples[left] * (1 - fraction) + samples[right] * fraction
        }
        return out
    }
}
