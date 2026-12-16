import Foundation

/// A "what does that mean" card.
public struct ExplainerCard: Sendable, Equatable, Codable {
    public var term: String
    public var plainEnglish: String
    public var companyLink: String

    public init(term: String, plainEnglish: String, companyLink: String = "") {
        self.term = term
        self.plainEnglish = plainEnglish
        self.companyLink = companyLink
    }
}

/// Reads explainer cards from a model reply. Claude returns clean JSON; local
/// models sometimes wrap it in prose or code fences, so this is forgiving.
public enum ExplainerParser {
    public static func parse(_ reply: String) -> [ExplainerCard] {
        guard let json = firstJSON(in: reply) else { return [] }
        let items: [JSONValue]
        if let cards = json["cards"]?.arrayValue {
            items = cards
        } else if let array = json.arrayValue {
            items = array
        } else {
            return []
        }
        return items.compactMap { item in
            let term = (item["term"]?.stringValue ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            let plain = (item["plain_english"]?.stringValue ?? item["explanation"]?.stringValue ?? "")
                .trimmingCharacters(in: .whitespacesAndNewlines)
            let link = (item["company_link"]?.stringValue ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            guard !term.isEmpty, !plain.isEmpty else { return nil }
            return ExplainerCard(term: term, plainEnglish: plain, companyLink: link)
        }
    }

    /// The first JSON object or array found in the text.
    static func firstJSON(in text: String) -> JSONValue? {
        if let whole = JSONValue.parse(text.trimmingCharacters(in: .whitespacesAndNewlines)) { return whole }
        let chars = Array(text)
        for (i, ch) in chars.enumerated() where ch == "{" || ch == "[" {
            let close: Character = ch == "{" ? "}" : "]"
            var depth = 0
            var inString = false
            var escaped = false
            for j in i..<chars.count {
                let c = chars[j]
                if inString {
                    if escaped { escaped = false }
                    else if c == "\\" { escaped = true }
                    else if c == "\"" { inString = false }
                    continue
                }
                if c == "\"" { inString = true }
                else if c == ch { depth += 1 }
                else if c == close {
                    depth -= 1
                    if depth == 0 {
                        if let value = JSONValue.parse(String(chars[i...j])) { return value }
                        break
                    }
                }
            }
        }
        return nil
    }
}

/// A live answer split into the line to say and the supporting points, so the
/// panel can show the SAY line large while the rest streams in.
public struct AnswerParts: Sendable, Equatable {
    public var say: String
    public var points: [String]
    public var check: String?

    public static func parse(_ text: String) -> AnswerParts {
        var say = ""
        var points: [String] = []
        var check: String?
        var loose: [String] = []
        for raw in text.components(separatedBy: .newlines) {
            let line = raw.trimmingCharacters(in: .whitespaces)
            if line.isEmpty { continue }
            let upper = line.uppercased()
            if upper.hasPrefix("SAY:") {
                say = String(line.dropFirst(4)).trimmingCharacters(in: .whitespaces)
            } else if upper.hasPrefix("CHECK:") {
                check = String(line.dropFirst(6)).trimmingCharacters(in: .whitespaces)
            } else if line.hasPrefix("- ") || line.hasPrefix("* ") || line.hasPrefix("• ") {
                points.append(String(line.dropFirst(2)).trimmingCharacters(in: .whitespaces))
            } else if say.isEmpty && points.isEmpty {
                loose.append(line)
            } else if let last = points.indices.last {
                points[last] += " " + line
            } else {
                say += " " + line
            }
        }
        if say.isEmpty { say = loose.joined(separator: " ") }
        return AnswerParts(say: MarkdownText.stripInline(say), points: points.map(MarkdownText.stripInline), check: check.map(MarkdownText.stripInline))
    }
}

/// Simple Markdown, read into blocks for display in the notes window.
public enum MarkdownBlock: Sendable, Equatable {
    case heading(level: Int, text: String)
    case bullet(text: String, indent: Int)
    case task(text: String, done: Bool, indent: Int)
    case numbered(number: String, text: String)
    case paragraph(String)
    case rule
}

public enum MarkdownText {
    public static func blocks(_ markdown: String) -> [MarkdownBlock] {
        var blocks: [MarkdownBlock] = []
        var paragraph: [String] = []
        func flush() {
            if !paragraph.isEmpty {
                blocks.append(.paragraph(paragraph.joined(separator: " ")))
                paragraph = []
            }
        }
        for raw in markdown.components(separatedBy: .newlines) {
            let indentCount = raw.prefix { $0 == " " }.count / 2
            let line = raw.trimmingCharacters(in: .whitespaces)
            if line.isEmpty { flush(); continue }
            if line == "---" || line == "***" { flush(); blocks.append(.rule); continue }
            if line.hasPrefix("#") {
                let level = line.prefix { $0 == "#" }.count
                let text = line.dropFirst(level).trimmingCharacters(in: .whitespaces)
                if level <= 6, !text.isEmpty { flush(); blocks.append(.heading(level: level, text: text)); continue }
            }
            if let task = taskItem(line) {
                flush()
                blocks.append(.task(text: task.text, done: task.done, indent: indentCount))
                continue
            }
            if line.hasPrefix("- ") || line.hasPrefix("* ") || line.hasPrefix("• ") {
                flush()
                blocks.append(.bullet(text: String(line.dropFirst(2)), indent: indentCount))
                continue
            }
            if let dot = line.firstIndex(of: "."), dot > line.startIndex,
               line[..<dot].allSatisfy(\.isNumber), line[line.index(after: dot)...].hasPrefix(" ") {
                flush()
                blocks.append(.numbered(number: String(line[..<dot]), text: line[line.index(after: dot)...].trimmingCharacters(in: .whitespaces)))
                continue
            }
            paragraph.append(line)
        }
        flush()
        return blocks
    }

    /// "- [ ] text" or "- [x] text".
    static func taskItem(_ line: String) -> (text: String, done: Bool)? {
        for bullet in ["- ", "* "] where line.hasPrefix(bullet) {
            let rest = line.dropFirst(bullet.count)
            for (box, done) in [("[ ] ", false), ("[x] ", true), ("[X] ", true)] where rest.hasPrefix(box) {
                return (String(rest.dropFirst(box.count)), done)
            }
        }
        return nil
    }

    /// Removes **bold**, *italic* and `code` marks, for plain display.
    public static func stripInline(_ text: String) -> String {
        text.replacingOccurrences(of: "**", with: "")
            .replacingOccurrences(of: "__", with: "")
            .replacingOccurrences(of: "`", with: "")
    }
}

/// Names for meeting folders and titles.
public enum MeetingNaming {
    /// The first "# Title" line of the notes.
    public static func title(fromNotes markdown: String) -> String? {
        for raw in markdown.components(separatedBy: .newlines) {
            let line = raw.trimmingCharacters(in: .whitespaces)
            if line.hasPrefix("# ") {
                let title = MarkdownText.stripInline(String(line.dropFirst(2))).trimmingCharacters(in: .whitespaces)
                return title.isEmpty ? nil : title
            }
        }
        return nil
    }

    /// A safe folder name: "2026-12-16 10.15 Pipeline review".
    public static func folderName(startedAt: Date, title: String?, timeZone: TimeZone = .current) -> String {
        let stamp = DateText.folderStamp(startedAt, timeZone: timeZone)
        guard let title, !title.isEmpty else { return "\(stamp) Meeting" }
        return "\(stamp) \(sanitize(title))"
    }

    public static func sanitize(_ text: String, maxLength: Int = 60) -> String {
        let banned = CharacterSet(charactersIn: "/\\:*?\"<>|\n\r\t")
        var cleaned = String(text.unicodeScalars.map { banned.contains($0) ? " " : Character($0) })
        while cleaned.contains("  ") { cleaned = cleaned.replacingOccurrences(of: "  ", with: " ") }
        cleaned = cleaned.trimmingCharacters(in: CharacterSet(charactersIn: " ."))
        if cleaned.count > maxLength { cleaned = String(cleaned.prefix(maxLength)).trimmingCharacters(in: .whitespaces) }
        return cleaned.isEmpty ? "Meeting" : cleaned
    }
}

/// Some local models (Qwen, DeepSeek) write their reasoning inside
/// <think>...</think> before the answer. Only the answer is shown.
public enum ModelText {
    public static func visible(_ text: String) -> String {
        var out = text
        while let open = out.range(of: "<think>") {
            if let close = out.range(of: "</think>", range: open.upperBound..<out.endIndex) {
                out.removeSubrange(open.lowerBound..<close.upperBound)
            } else {
                // Still thinking: hide everything from <think> on.
                out.removeSubrange(open.lowerBound..<out.endIndex)
            }
        }
        // A stray closing tag (the opening one was in the template).
        if let close = out.range(of: "</think>") {
            out.removeSubrange(out.startIndex..<close.upperBound)
        }
        return out.trimmingCharacters(in: .whitespacesAndNewlines)
    }
}
