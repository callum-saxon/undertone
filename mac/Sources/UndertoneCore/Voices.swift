import Foundation

/// Tells voices apart. Each phrase gets a voice print (a speaker embedding:
/// a list of numbers that describes how someone sounds, their pitch, tone and
/// timbre) from a small model on the computer. Phrases whose prints are close
/// are grouped as one person.
///
/// During the meeting each phrase is placed at once (`assign`). When it ends,
/// `settle` looks at every phrase again with the whole meeting in view, which
/// fixes most early mistakes.
///
/// The numbers below were tuned on six recorded meetings of four people
/// each (the AMI meeting corpus), for both a room microphone and headsets.
public struct VoiceClusterer: Sendable {
    /// How alike two prints must be (cosine similarity, -1 to 1) to count as the same person.
    public let threshold: Double
    /// When settling, two voices this alike are joined into one person.
    public let mergeThreshold: Double
    public let maxVoices: Int
    /// Phrases shorter than this never start a new voice: their prints are less reliable.
    public let minSecondsForNewVoice: Double

    private var sums: [[Double]] = []
    private var phrases: [(print: [Double], weight: Double, voice: Int)] = []

    public init(threshold: Double = 0.5, maxVoices: Int = 8, minSecondsForNewVoice: Double = 1.5, mergeThreshold: Double = 0.55) {
        self.threshold = threshold
        self.mergeThreshold = mergeThreshold
        self.maxVoices = maxVoices
        self.minSecondsForNewVoice = minSecondsForNewVoice
    }

    public var voiceCount: Int { sums.count }
    public var phraseCount: Int { phrases.count }

    /// Places one phrase and returns its voice: 1, 2, 3…
    public mutating func assign(_ print: [Float], seconds: Double) -> Int {
        let p = Self.normalized(print)
        let weight = Self.weight(seconds)
        let (best, similarity) = Self.nearest(p, sums)
        let index: Int
        if best >= 0, similarity >= threshold || seconds < minSecondsForNewVoice || sums.count >= maxVoices {
            index = best
        } else {
            sums.append([Double](repeating: 0, count: p.count))
            index = sums.count - 1
        }
        Self.add(&sums[index], p, weight)
        phrases.append((p, weight, index))
        return index + 1
    }

    /// Looks at every phrase again: moves each to the voice it is closest to,
    /// joins voices that turn out to be one person, and folds voices heard for
    /// under `minVoiceSeconds` into the nearest other. Returns the voice of each
    /// phrase, in the order they were assigned, numbered by who spoke first.
    public func settle(mergeThreshold: Double? = nil, minVoiceSeconds: Double = 10, rounds: Int = 5) -> [Int] {
        if phrases.isEmpty { return [] }
        let merge = mergeThreshold ?? self.mergeThreshold
        var labels = phrases.map(\.voice)
        for _ in 0..<rounds {
            let centroids = centroids(labels)
            var changed = reassign(&labels, centroids)
            changed = mergeClosest(&labels, threshold: merge) || changed
            if !changed { break }
        }
        foldSmall(&labels, minVoiceSeconds: minVoiceSeconds)

        // Number voices 1, 2, 3… in the order they were first heard.
        var order: [Int: Int] = [:]
        var result: [Int] = []
        result.reserveCapacity(labels.count)
        for label in labels {
            if let number = order[label] {
                result.append(number)
            } else {
                let number = order.count + 1
                order[label] = number
                result.append(number)
            }
        }
        return result
    }

    private static func weight(_ seconds: Double) -> Double { min(max(seconds, 0.5), 10) }

    private func centroids(_ labels: [Int]) -> [Int: [Double]] {
        var result: [Int: [Double]] = [:]
        for i in phrases.indices {
            var sum = result[labels[i]] ?? [Double](repeating: 0, count: phrases[i].print.count)
            Self.add(&sum, phrases[i].print, phrases[i].weight)
            result[labels[i]] = sum
        }
        return result
    }

    private func reassign(_ labels: inout [Int], _ centroids: [Int: [Double]]) -> Bool {
        let keys = centroids.keys.sorted()
        let list = keys.map { centroids[$0]! }
        var changed = false
        for i in phrases.indices {
            let (best, _) = Self.nearest(phrases[i].print, list)
            if best < 0 { continue }
            let label = keys[best]
            if label != labels[i] {
                labels[i] = label
                changed = true
            }
        }
        return changed
    }

    /// Joins the two closest voices when they are as alike as one person's phrases usually are.
    private func mergeClosest(_ labels: inout [Int], threshold: Double) -> Bool {
        let centroids = centroids(labels)
        let keys = centroids.keys.sorted()
        var bestSimilarity = -Double.infinity
        var pair = (a: -1, b: -1)
        for i in keys.indices {
            for j in (i + 1)..<max(i + 1, keys.count) {
                let similarity = Self.cosine(centroids[keys[i]]!, centroids[keys[j]]!)
                if similarity > bestSimilarity {
                    bestSimilarity = similarity
                    pair = (keys[i], keys[j])
                }
            }
        }
        if pair.a < 0 || bestSimilarity < threshold { return false }
        for i in labels.indices where labels[i] == pair.b {
            labels[i] = pair.a
        }
        return true
    }

    private func foldSmall(_ labels: inout [Int], minVoiceSeconds: Double) {
        while true {
            var seconds: [Int: Double] = [:]
            for i in labels.indices { seconds[labels[i], default: 0] += phrases[i].weight }
            if seconds.count < 2 { return }
            let smallest = seconds.min { $0.value == $1.value ? $0.key < $1.key : $0.value < $1.value }!
            if smallest.value >= minVoiceSeconds { return }
            var centroids = centroids(labels)
            centroids.removeValue(forKey: smallest.key)
            let keys = centroids.keys.sorted()
            let list = keys.map { centroids[$0]! }
            for i in labels.indices where labels[i] == smallest.key {
                let (best, _) = Self.nearest(phrases[i].print, list)
                labels[i] = keys[best]
            }
        }
    }

    // Vector maths, in doubles and in a fixed order so both apps get the same answer.

    private static func normalized(_ print: [Float]) -> [Double] {
        var v = print.map { Double($0) }
        var length = 0.0
        for x in v { length += x * x }
        length = length.squareRoot()
        if length > 0 {
            for i in v.indices { v[i] /= length }
        }
        return v
    }

    private static func add(_ sum: inout [Double], _ p: [Double], _ weight: Double) {
        for i in 0..<min(sum.count, p.count) { sum[i] += p[i] * weight }
    }

    private static func cosine(_ a: [Double], _ b: [Double]) -> Double {
        var dot = 0.0, la = 0.0, lb = 0.0
        for i in 0..<min(a.count, b.count) {
            dot += a[i] * b[i]
            la += a[i] * a[i]
            lb += b[i] * b[i]
        }
        return la == 0 || lb == 0 ? 0 : dot / (la * lb).squareRoot()
    }

    private static func nearest(_ p: [Double], _ centroids: [[Double]]) -> (index: Int, similarity: Double) {
        var best = -1
        var bestSimilarity = -Double.infinity
        for (i, c) in centroids.enumerated() {
            let similarity = cosine(p, c)
            if similarity > bestSimilarity {
                best = i
                bestSimilarity = similarity
            }
        }
        return (best, bestSimilarity)
    }
}

/// Undertone's own section of the company context: one file per meeting,
/// with its notes (and, if wanted, its transcript), so later meetings, and
/// any other system that reads the same folder, know what was said before.
public enum ContextJournal {
    public static let meetingsFolder = "Meetings"

    /// Path of a meeting's file, relative to the context folder: "Undertone/Meetings/2026-12-16 10.15 Pipeline review.md".
    public static func relativePath(startedAt: Date, title: String, timeZone: TimeZone = .current) -> String {
        "\(ContextLibrary.journalFolder)/\(meetingsFolder)/\(MeetingNaming.folderName(startedAt: startedAt, title: title, timeZone: timeZone)).md"
    }

    /// The front-matter line that ties a file to its meeting, so notes written again replace it.
    public static func idLine(_ id: UUID) -> String { "meeting-id: \(id.uuidString.lowercased())" }

    /// A short note for people and other tools that open the folder. README files are not read as context.
    public static let readMe = """
        # Undertone's meeting record

        Undertone writes one file here after each meeting: the notes, decisions and actions, and the transcript.
        It reads them back, so answers in later meetings can use what was said before.

        Point other tools that use the company context at the whole context folder, this one included, so they see the same record.
        Edit or delete any file; Undertone only adds new ones.
        """

    /// The file's text: the notes under a dated heading, then the transcript if `includeTranscript`.
    public static func markdown(record: MeetingRecord, notes: String, includeTranscript: Bool,
                                names: SpeakerNames = .init(), timeZone: TimeZone = .current) -> String {
        let body = withoutTitle(ModelText.visible(notes)).trimmingCharacters(in: .whitespacesAndNewlines)
        var output = "---\n"
        output += "written-by: Undertone\n"
        output += idLine(record.id) + "\n"
        output += "meeting: \(record.title)\n"
        output += "date: \(DateText.folderStamp(record.startedAt, timeZone: timeZone))\n"
        output += "mode: \(record.mode.displayName)\n"
        output += "---\n\n"
        output += "# \(record.title) (\(DateText.long(record.startedAt, timeZone: timeZone)))\n\n"
        output += body.isEmpty ? "_No notes were written._" : body
        output += "\n"
        if includeTranscript, !record.segments.isEmpty {
            output += "\n## Transcript\n\n"
            for group in TranscriptFormatter.merged(record.segments) {
                output += "**\(names.name(for: group))** [\(TranscriptFormatter.clock(group.start))]  \n\(group.text)\n\n"
            }
        }
        while output.hasSuffix("\n") { output.removeLast() }
        return output + "\n"
    }

    /// The notes without their first "# Title" line (the file has its own heading).
    private static func withoutTitle(_ notes: String) -> String {
        var lines = notes.replacingOccurrences(of: "\r\n", with: "\n").components(separatedBy: "\n")
        if let index = lines.firstIndex(where: { !$0.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }),
           lines[index].drop(while: { $0.isWhitespace }).hasPrefix("# ") {
            lines.remove(at: index)
        }
        return lines.joined(separator: "\n")
    }
}

/// Saves each meeting into Undertone's own section of the company context
/// (Context/Undertone/Meetings), so later meetings, and any other system that
/// reads the same folder, know what was decided and said before. The same as
/// the Windows app's ContextJournalStore.
public enum ContextJournalStore {
    /// Writes (or rewrites) the meeting's file and returns where it is.
    @discardableResult
    public static func save(in contextFolder: URL, record: MeetingRecord, notes: String, settings: UndertoneSettings,
                            timeZone: TimeZone = .current) throws -> URL {
        let files = FileManager.default
        let section = contextFolder.appendingPathComponent(ContextLibrary.journalFolder)
        let meetings = section.appendingPathComponent(ContextJournal.meetingsFolder)
        try files.createDirectory(at: meetings, withIntermediateDirectories: true)
        let readMe = section.appendingPathComponent("README.md")
        if !files.fileExists(atPath: readMe.path) {
            try (ContextJournal.readMe + "\n").write(to: readMe, atomically: true, encoding: .utf8)
        }

        let names = SpeakerNames(me: settings.userName.trimmingCharacters(in: .whitespacesAndNewlines))
        let text = ContextJournal.markdown(record: record, notes: notes, includeTranscript: settings.addTranscriptsToContext,
                                           names: names, timeZone: timeZone)
        let file = contextFolder.appendingPathComponent(
            ContextJournal.relativePath(startedAt: record.startedAt, title: record.title, timeZone: timeZone))

        // Notes written again (perhaps with a new title) replace the meeting's earlier file.
        let marker = ContextJournal.idLine(record.id)
        let existing = (try? files.contentsOfDirectory(at: meetings, includingPropertiesForKeys: nil)) ?? []
        for old in existing where old.pathExtension == "md" && old.standardizedFileURL != file.standardizedFileURL {
            guard let head = try? String(contentsOf: old, encoding: .utf8) else { continue }
            let firstLines = head.components(separatedBy: "\n").prefix(8)
            if firstLines.contains(where: { $0.trimmingCharacters(in: .whitespaces) == marker }) {
                try? files.removeItem(at: old)
            }
        }
        try text.write(to: file, atomically: true, encoding: .utf8)
        return file
    }
}
