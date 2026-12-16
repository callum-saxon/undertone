import Foundation

/// Who is speaking. Online meetings get two channels: your microphone ("Me")
/// and the computer's audio ("Them"). In-person meetings have one microphone
/// that hears everyone ("Room").
public enum Speaker: String, Codable, Sendable, CaseIterable {
    case me
    case them
    case room

    public var label: String {
        switch self {
        case .me: return "Me"
        case .them: return "Them"
        case .room: return "Room"
        }
    }

    /// True when this speaker is someone other than the app's user.
    /// "Room" counts, because in person the microphone hears other people too.
    public var isOtherPeople: Bool { self != .me }
}

/// One finished phrase of speech.
public struct Segment: Codable, Sendable, Equatable, Identifiable {
    public var id: UUID
    public var speaker: Speaker
    /// Seconds from the start of the meeting.
    public var start: TimeInterval
    public var end: TimeInterval
    public var text: String
    /// Which voice spoke, when voices are told apart: 1, 2, 3… within the
    /// speaker's channel ("Them" on a call, "Room" in person). Missing otherwise.
    public var voice: Int?

    public init(id: UUID = UUID(), speaker: Speaker, start: TimeInterval, end: TimeInterval, text: String, voice: Int? = nil) {
        self.id = id
        self.speaker = speaker
        self.start = start
        self.end = max(end, start)
        self.text = text
        self.voice = voice
    }

    public var wordCount: Int { TextTools.words(in: text).count }

    /// True when the two came from the same person, as far as the app can tell.
    public func sameVoice(as other: Segment) -> Bool { speaker == other.speaker && voice == other.voice }
}

/// The running transcript of one meeting, kept in time order.
public struct Transcript: Sendable, Equatable {
    public private(set) var segments: [Segment] = []

    public init(segments: [Segment] = []) {
        self.segments = segments.sorted { $0.start < $1.start }
    }

    /// Adds a segment in time order. Two channels finish phrases at slightly
    /// different times, so a new segment is not always the latest one.
    public mutating func append(_ segment: Segment) {
        let trimmed = segment.text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        var s = segment
        s.text = trimmed
        if let last = segments.last, last.start > s.start {
            let index = segments.firstIndex { $0.start > s.start } ?? segments.endIndex
            segments.insert(s, at: index)
        } else {
            segments.append(s)
        }
    }

    /// Removes segments, for example a phrase the microphone heard from the
    /// speakers (an echo of what the other people said).
    public mutating func removeAll(where shouldRemove: (Segment) -> Bool) {
        segments.removeAll(where: shouldRemove)
    }

    /// Changes segments in place, for example to label whose voice each one is. Times must not change.
    public mutating func update(_ change: (Segment) -> Segment) {
        segments = segments.map(change)
    }

    public var isEmpty: Bool { segments.isEmpty }
    public var wordCount: Int { segments.reduce(0) { $0 + $1.wordCount } }
    public var duration: TimeInterval { segments.last?.end ?? 0 }

    /// Segments that end within the last `seconds` before `now`.
    public func tail(seconds: TimeInterval, now: TimeInterval) -> [Segment] {
        segments.filter { $0.end >= now - seconds }
    }

    /// Segments that started at or after `time`.
    public func since(_ time: TimeInterval) -> [Segment] {
        segments.filter { $0.start >= time }
    }

    /// The last `count` segments.
    public func last(_ count: Int) -> [Segment] {
        Array(segments.suffix(count))
    }
}

/// Turns segments into text for people (Markdown) and for the model (plain lines).
public enum TranscriptFormatter {
    /// "4:05" or "1:02:03".
    public static func clock(_ seconds: TimeInterval) -> String {
        let total = max(0, Int(seconds.rounded(.down)))
        let h = total / 3600
        let m = (total % 3600) / 60
        let s = total % 60
        if h > 0 {
            return String(format: "%d:%02d:%02d", h, m, s)
        }
        return String(format: "%d:%02d", m, s)
    }

    /// One line per segment, for prompts: "[4:05] Them: text".
    public static func lines(_ segments: [Segment], names: SpeakerNames = .init()) -> String {
        segments
            .map { "[\(clock($0.start))] \(names.name(for: $0)): \($0.text)" }
            .joined(separator: "\n")
    }

    /// A readable Markdown transcript. Back-to-back phrases from the same
    /// speaker are joined into one paragraph.
    public static func markdown(
        title: String,
        startedAt: Date,
        duration: TimeInterval,
        segments: [Segment],
        names: SpeakerNames = .init(),
        timeZone: TimeZone = .current
    ) -> String {
        var out = "# \(title)\n\n"
        out += "\(DateText.long(startedAt, timeZone: timeZone)) · \(clock(duration))\n\n"
        if segments.isEmpty {
            out += "_No speech was transcribed._\n"
            return out
        }
        for group in merged(segments) {
            out += "**\(names.name(for: group))** [\(clock(group.start))]  \n\(group.text)\n\n"
        }
        return out
    }

    /// Joins consecutive segments from the same speaker when the gap between
    /// them is under `maxGap` seconds.
    public static func merged(_ segments: [Segment], maxGap: TimeInterval = 4) -> [Segment] {
        var result: [Segment] = []
        for s in segments {
            if var last = result.last, last.sameVoice(as: s), s.start - last.end <= maxGap {
                last.text += " " + s.text
                last.end = max(last.end, s.end)
                result[result.count - 1] = last
            } else {
                result.append(s)
            }
        }
        return result
    }
}

/// Display names for the speakers, e.g. "Alex" instead of "Me".
public struct SpeakerNames: Sendable, Equatable {
    public var me: String
    public var them: String
    public var room: String

    public init(me: String = "Me", them: String = "Them", room: String = "Room") {
        self.me = me.isEmpty ? "Me" : me
        self.them = them.isEmpty ? "Them" : them
        self.room = room.isEmpty ? "Room" : room
    }

    public func name(for speaker: Speaker) -> String {
        switch speaker {
        case .me: return me
        case .them: return them
        case .room: return room
        }
    }

    /// "Speaker 2" when the voice is known, otherwise the channel's name.
    public func name(for segment: Segment) -> String {
        if let voice = segment.voice, segment.speaker != .me { return "Speaker \(voice)" }
        return name(for: segment.speaker)
    }
}

/// Without headphones, your microphone also hears the other people through
/// the speakers, so the same words show up twice: once as "Them" and once as
/// "Me". This spots the copy on the "Me" side so it can be dropped.
public enum EchoFilter {
    /// True when `mine` looks like a copy of something said on the other
    /// channel within `window` seconds.
    public static func isLikelyEcho(_ mine: Segment, others: [Segment], window: TimeInterval = 6) -> Bool {
        let mineWords = TextTools.words(in: mine.text)
        guard mineWords.count >= 3 else { return false }
        let mineSet = Set(mineWords)
        for other in others where other.speaker != mine.speaker {
            guard other.end >= mine.start - window, other.start <= mine.end + window else { continue }
            let otherSet = Set(TextTools.words(in: other.text))
            guard !otherSet.isEmpty else { continue }
            let shared = mineSet.intersection(otherSet).count
            let containment = Double(shared) / Double(min(mineSet.count, otherSet.count))
            let jaccard = Double(shared) / Double(mineSet.union(otherSet).count)
            if jaccard >= 0.6 || (containment >= 0.8 && shared >= 3) {
                return true
            }
        }
        return false
    }
}

/// Small text helpers shared by the rest of the core.
public enum TextTools {
    /// Lowercased words made of letters and digits. "In-silico" gives ["in", "silico"].
    public static func words(in text: String) -> [String] {
        var words: [String] = []
        var current = ""
        for scalar in text.lowercased().unicodeScalars {
            if CharacterSet.alphanumerics.contains(scalar) {
                current.unicodeScalars.append(scalar)
            } else if !current.isEmpty {
                words.append(current)
                current = ""
            }
        }
        if !current.isEmpty { words.append(current) }
        return words
    }

    /// Cuts text to at most `limit` characters, at a word break where possible.
    public static func clip(_ text: String, to limit: Int) -> String {
        guard text.count > limit else { return text }
        let cut = text.prefix(limit)
        if let space = cut.lastIndex(of: " ") {
            return String(cut[..<space]) + "…"
        }
        return String(cut) + "…"
    }

    /// Keeps only the last `limit` characters, starting at a line break where possible.
    public static func keepEnd(_ text: String, limit: Int) -> String {
        guard text.count > limit else { return text }
        let tail = text.suffix(limit)
        if let newline = tail.firstIndex(of: "\n") {
            return String(tail[tail.index(after: newline)...])
        }
        return String(tail)
    }
}

/// Date text used in files and headings.
public enum DateText {
    public static func long(_ date: Date, timeZone: TimeZone = .current) -> String {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_GB")
        f.timeZone = timeZone
        f.dateFormat = "EEEE d MMMM yyyy, HH:mm"
        return f.string(from: date)
    }

    /// "2026-12-16 10.15", safe in a folder name.
    public static func folderStamp(_ date: Date, timeZone: TimeZone = .current) -> String {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.timeZone = timeZone
        f.dateFormat = "yyyy-MM-dd HH.mm"
        return f.string(from: date)
    }
}
