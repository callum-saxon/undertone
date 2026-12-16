import AVFoundation
import CoreMedia
import Foundation
import ScreenCaptureKit

enum AudioError: LocalizedError {
    case noMicrophone
    case noDisplay
    case screenAudioDenied

    var errorDescription: String? {
        switch self {
        case .noMicrophone:
            return "No microphone was found. Plug one in or pick one in System Settings, under Sound."
        case .noDisplay:
            return "No display was found to capture computer audio from."
        case .screenAudioDenied:
            return "Undertone is not allowed to record computer audio. Allow it in System Settings, under Privacy & Security, Screen & System Audio Recording."
        }
    }
}

/// Measures how loud a buffer is, from 0 (silent) to 1 (loud), for the level bars.
enum AudioLevel {
    static func level(of buffer: AVAudioPCMBuffer) -> Float {
        let frames = Int(buffer.frameLength)
        guard frames > 0 else { return 0 }
        var sum: Float = 0
        if let data = buffer.floatChannelData {
            let samples = data[0]
            for i in 0..<frames { sum += samples[i] * samples[i] }
        } else if let data = buffer.int16ChannelData {
            let samples = data[0]
            for i in 0..<frames {
                let s = Float(samples[i]) / Float(Int16.max)
                sum += s * s
            }
        } else {
            return 0
        }
        let rms = (sum / Float(frames)).squareRoot()
        guard rms > 0 else { return 0 }
        let decibels = 20 * log10(rms)
        return min(1, max(0, (decibels + 50) / 50))
    }
}

/// Calls `report` at most `perSecond` times a second, from any thread.
final class Throttle: @unchecked Sendable {
    private let interval: CFAbsoluteTime
    private var last: CFAbsoluteTime = 0
    private let lock = NSLock()

    init(perSecond: Double) { interval = 1 / perSecond }

    func ready() -> Bool {
        lock.lock(); defer { lock.unlock() }
        let now = CFAbsoluteTimeGetCurrent()
        guard now - last >= interval else { return false }
        last = now
        return true
    }
}

/// Your microphone, through AVAudioEngine.
final class MicrophoneSource: @unchecked Sendable {
    private let engine = AVAudioEngine()
    private let throttle = Throttle(perSecond: 12)
    /// Called on an audio thread with each new buffer.
    var onBuffer: ((AVAudioPCMBuffer) -> Void)?
    /// Called on an audio thread, a few times a second, with the input level.
    var onLevel: ((Float) -> Void)?

    /// `voiceProcessing` turns on Apple's echo cancellation, which helps
    /// when the call plays through speakers instead of headphones.
    func start(voiceProcessing: Bool) throws {
        let input = engine.inputNode
        if voiceProcessing {
            try? input.setVoiceProcessingEnabled(true)
        }
        let format = input.outputFormat(forBus: 0)
        guard format.sampleRate > 0, format.channelCount > 0 else { throw AudioError.noMicrophone }
        input.installTap(onBus: 0, bufferSize: 4_096, format: format) { [weak self] buffer, _ in
            guard let self else { return }
            self.onBuffer?(buffer)
            if self.throttle.ready() { self.onLevel?(AudioLevel.level(of: buffer)) }
        }
        engine.prepare()
        try engine.start()
    }

    func stop() {
        engine.inputNode.removeTap(onBus: 0)
        engine.stop()
    }
}

/// Everything the Mac is playing (the other people on a Zoom, Teams or Meet
/// call), through ScreenCaptureKit. Needs the "Screen & System Audio
/// Recording" permission. The video it must also capture is kept tiny and
/// thrown away; nothing on screen is recorded.
final class SystemAudioSource: NSObject, SCStreamOutput, SCStreamDelegate, @unchecked Sendable {
    private var stream: SCStream?
    private let audioQueue = DispatchQueue(label: "Undertone.system-audio")
    private let videoQueue = DispatchQueue(label: "Undertone.system-video")
    private let throttle = Throttle(perSecond: 12)
    var onBuffer: ((AVAudioPCMBuffer) -> Void)?
    var onLevel: ((Float) -> Void)?
    var onStopped: ((Error) -> Void)?

    func start() async throws {
        let content: SCShareableContent
        do {
            content = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: true)
        } catch {
            throw AudioError.screenAudioDenied
        }
        guard let display = content.displays.first else { throw AudioError.noDisplay }

        let filter = SCContentFilter(display: display, excludingApplications: [], exceptingWindows: [])
        let config = SCStreamConfiguration()
        config.capturesAudio = true
        config.excludesCurrentProcessAudio = true
        config.sampleRate = 48_000
        config.channelCount = 2
        // The smallest possible picture, as rarely as possible.
        config.width = 2
        config.height = 2
        config.minimumFrameInterval = CMTime(value: 1, timescale: 1)
        config.showsCursor = false

        let stream = SCStream(filter: filter, configuration: config, delegate: self)
        try stream.addStreamOutput(self, type: .audio, sampleHandlerQueue: audioQueue)
        try stream.addStreamOutput(self, type: .screen, sampleHandlerQueue: videoQueue)
        try await stream.startCapture()
        self.stream = stream
    }

    func stop() async {
        guard let stream else { return }
        self.stream = nil
        try? await stream.stopCapture()
    }

    func stream(_ stream: SCStream, didOutputSampleBuffer sampleBuffer: CMSampleBuffer, of type: SCStreamOutputType) {
        guard type == .audio, sampleBuffer.isValid, let buffer = sampleBuffer.pcmBufferCopy() else { return }
        onBuffer?(buffer)
        if throttle.ready() { onLevel?(AudioLevel.level(of: buffer)) }
    }

    func stream(_ stream: SCStream, didStopWithError error: Error) {
        onStopped?(error)
    }
}

extension CMSampleBuffer {
    /// Copies the audio in this sample buffer into a new PCM buffer.
    func pcmBufferCopy() -> AVAudioPCMBuffer? {
        guard let description = formatDescription else { return nil }
        let format = AVAudioFormat(cmAudioFormatDescription: description)
        let frames = AVAudioFrameCount(numSamples)
        guard frames > 0, let buffer = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: frames) else { return nil }
        buffer.frameLength = frames
        let status = CMSampleBufferCopyPCMDataIntoAudioBufferList(
            self, at: 0, frameCount: Int32(frames), into: buffer.mutableAudioBufferList
        )
        return status == noErr ? buffer : nil
    }
}

/// Converts audio to the format the speech model wants (usually 16 kHz mono).
/// Adapted from Apple's SpeechAnalyzer sample code.
final class BufferConverter {
    enum Failure: Error {
        case cannotCreateConverter
        case cannotCreateBuffer
        case conversionFailed(NSError?)
    }

    private var converter: AVAudioConverter?

    func convert(_ buffer: AVAudioPCMBuffer, to format: AVAudioFormat) throws -> AVAudioPCMBuffer {
        let inputFormat = buffer.format
        if inputFormat == format { return buffer }
        if converter == nil || converter?.inputFormat != inputFormat || converter?.outputFormat != format {
            converter = AVAudioConverter(from: inputFormat, to: format)
            converter?.primeMethod = .none
            converter?.downmix = true
        }
        guard let converter else { throw Failure.cannotCreateConverter }

        let ratio = converter.outputFormat.sampleRate / converter.inputFormat.sampleRate
        let capacity = AVAudioFrameCount((Double(buffer.frameLength) * ratio).rounded(.up)) + 1
        guard let output = AVAudioPCMBuffer(pcmFormat: converter.outputFormat, frameCapacity: capacity) else {
            throw Failure.cannotCreateBuffer
        }
        var error: NSError?
        var consumed = false
        let status = converter.convert(to: output, error: &error) { _, inputStatus in
            defer { consumed = true }
            inputStatus.pointee = consumed ? .noDataNow : .haveData
            return consumed ? nil : buffer
        }
        guard status != .error else { throw Failure.conversionFailed(error) }
        return output
    }
}

/// Optionally keeps a copy of the audio (Settings, Meetings, "Keep audio").
final class AudioFileWriter: @unchecked Sendable {
    private var file: AVAudioFile?
    private let lock = NSLock()
    let url: URL

    init?(folder: URL, name: String, format: AVAudioFormat) {
        let aac: [String: Any] = [
            AVFormatIDKey: kAudioFormatMPEG4AAC,
            AVSampleRateKey: format.sampleRate,
            AVNumberOfChannelsKey: format.channelCount,
        ]
        let m4a = folder.appendingPathComponent("\(name).m4a")
        if let f = try? AVAudioFile(forWriting: m4a, settings: aac, commonFormat: format.commonFormat, interleaved: format.isInterleaved) {
            file = f
            url = m4a
            return
        }
        let caf = folder.appendingPathComponent("\(name).caf")
        guard let f = try? AVAudioFile(forWriting: caf, settings: format.settings, commonFormat: format.commonFormat, interleaved: format.isInterleaved) else {
            return nil
        }
        file = f
        url = caf
    }

    func write(_ buffer: AVAudioPCMBuffer) {
        lock.lock(); defer { lock.unlock() }
        try? file?.write(from: buffer)
    }

    func close() {
        lock.lock(); defer { lock.unlock() }
        file = nil
    }
}
