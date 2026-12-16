import Foundation
import UndertoneCore

/// Downloads a model file (Undertone's AI model, the voice model) with
/// progress. The file only takes its real name once it is complete, so a
/// stopped download is never mistaken for a finished one.
final class ModelDownload: NSObject, URLSessionDownloadDelegate, @unchecked Sendable {
    private let destination: URL
    private let bytes: Int64
    private let what: String
    private let progress: @Sendable (Double) -> Void
    private let lock = NSLock()
    private var continuation: CheckedContinuation<Void, Error>?
    private var moveError: Error?
    private var lastReported = -1.0

    private init(destination: URL, bytes: Int64, what: String, progress: @escaping @Sendable (Double) -> Void) {
        self.destination = destination
        self.bytes = bytes
        self.what = what
        self.progress = progress
    }

    /// Downloads `url` to `file` unless it is already there. `what` names it
    /// in messages ("Undertone's AI model"); `progress` gets 0 to 1 on the main thread.
    static func fetch(_ url: URL, bytes: Int64, to file: URL, what: String,
                      progress: @escaping @MainActor (Double) -> Void = { _ in }) async throws {
        if ByteSize.isComplete(file.path, bytes: bytes) { return }
        try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        let download = ModelDownload(destination: file, bytes: bytes, what: what) { fraction in
            Task { @MainActor in progress(fraction) }
        }
        let session = URLSession(configuration: .default, delegate: download, delegateQueue: nil)
        defer { session.finishTasksAndInvalidate() }
        try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
                download.lock.withLock { download.continuation = continuation }
                session.downloadTask(with: url).resume()
            }
        } onCancel: {
            session.invalidateAndCancel()
        }
        await progress(1)
    }

    func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask, didWriteData bytesWritten: Int64,
                    totalBytesWritten: Int64, totalBytesExpectedToWrite: Int64) {
        let fraction = min(1, Double(totalBytesWritten) / Double(max(bytes, 1)))
        let report = lock.withLock { () -> Bool in
            guard fraction - lastReported >= 0.005 else { return false }
            lastReported = fraction
            return true
        }
        if report { progress(fraction) }
    }

    func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask, didFinishDownloadingTo location: URL) {
        // The temporary file is deleted when this returns, so it is checked and moved now.
        do {
            let status = (downloadTask.response as? HTTPURLResponse)?.statusCode ?? 0
            guard status == 200 else {
                throw LocalModelError("The download of \(what) failed (the server answered \(status)). Try again later.")
            }
            guard ByteSize.isComplete(location.path, bytes: bytes) else {
                throw LocalModelError("The download of \(what) was incomplete. Try again.")
            }
            let files = FileManager.default
            if files.fileExists(atPath: destination.path) { try files.removeItem(at: destination) }
            try files.moveItem(at: location, to: destination)
        } catch {
            lock.withLock { moveError = error }
        }
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        let (waiting, failure) = lock.withLock { () -> (CheckedContinuation<Void, Error>?, Error?) in
            let waiting = continuation
            continuation = nil
            return (waiting, error ?? moveError)
        }
        if let failure {
            waiting?.resume(throwing: LocalModelError("Could not download \(what): \(failure.localizedDescription)"))
        } else {
            waiting?.resume()
        }
    }
}
