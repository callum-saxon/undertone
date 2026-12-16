import Foundation

/// One entry from a glossary file: a term, its other names, and a short
/// plain-English explanation.
public struct GlossaryEntry: Sendable, Equatable, Identifiable {
    public var id: String { term.lowercased() }
    public var term: String
    public var aliases: [String]
    public var explanation: String
    /// The file the entry came from, for showing where it was found.
    public var source: String

    public init(term: String, aliases: [String], explanation: String, source: String) {
        self.term = term
        self.aliases = aliases
        self.explanation = explanation
        self.source = source
    }
}

/// Glossary terms found in your context files. When someone says one of
/// these words, its explanation is shown at once, with no AI call.
public struct Glossary: Sendable {
    public private(set) var entries: [GlossaryEntry]
    private var index: [(words: [String], entry: Int)] = []

    public init(entries: [GlossaryEntry]) {
        self.entries = entries
        for (i, entry) in entries.enumerated() {
            for alias in entry.aliases {
                let words = TextTools.words(in: alias)
                if !words.isEmpty { index.append((words, i)) }
            }
        }
        // Longer phrases first, so "gut microbiome" wins over "microbiome".
        index.sort { $0.words.count > $1.words.count }
    }

    public var isEmpty: Bool { entries.isEmpty }

    /// Reads glossary entries from Markdown. Only glossary files (a name
    /// containing "glossary") and sections headed "Glossary", "Terms",
    /// "Jargon" or "Acronyms" are read, so bold words in ordinary notes never
    /// turn into cards. Accepted line shapes:
    ///   - **Term:** explanation
    ///   - **Term** - explanation   (also with an en or em dash)
    ///   - Term: explanation
    public static func parse(markdown: String, source: String, wholeFileIsGlossary: Bool = false) -> [GlossaryEntry] {
        var entries: [GlossaryEntry] = []
        var inGlossarySection = wholeFileIsGlossary
        for rawLine in markdown.components(separatedBy: .newlines) {
            let line = rawLine.trimmingCharacters(in: .whitespaces)
            if line.hasPrefix("#") {
                let heading = line.lowercased()
                inGlossarySection = wholeFileIsGlossary
                    || ["glossary", "terms", "jargon", "acronyms"].contains { heading.contains($0) }
                continue
            }
            guard inGlossarySection, let (term, explanation) = splitEntry(line, allowPlain: true) else { continue }
            let aliases = aliasesFor(term)
            guard !aliases.isEmpty, explanation.count >= 3 else { continue }
            entries.append(GlossaryEntry(term: term, aliases: aliases, explanation: explanation, source: source))
        }
        return entries
    }

    /// Glossary entries in the given documents.
    public static func from(documents: [ContextDocument]) -> Glossary {
        var all: [GlossaryEntry] = []
        var seen = Set<String>()
        for doc in documents {
            let isGlossaryFile = doc.path.lowercased().contains("glossary")
            for entry in parse(markdown: doc.text, source: doc.path, wholeFileIsGlossary: isGlossaryFile)
            where !seen.contains(entry.id) {
                seen.insert(entry.id)
                all.append(entry)
            }
        }
        return Glossary(entries: all)
    }

    /// Entries whose term (or another name for it) appears in `text`, in the
    /// order they were said. Entries whose id is in `excluding` are skipped.
    public func matches(in text: String, excluding: Set<String> = []) -> [GlossaryEntry] {
        let words = TextTools.words(in: text)
        guard !words.isEmpty else { return [] }
        var found: [(position: Int, entry: Int)] = []
        var taken = Set<Int>()
        var usedPositions = Set<Int>()
        for item in index where !taken.contains(item.entry) {
            let entry = entries[item.entry]
            if excluding.contains(entry.id) { continue }
            if let position = Self.find(item.words, in: words, avoiding: usedPositions) {
                taken.insert(item.entry)
                found.append((position, item.entry))
                for p in position..<(position + item.words.count) { usedPositions.insert(p) }
            }
        }
        return found.sorted { $0.position < $1.position }.map { entries[$0.entry] }
    }

    // MARK: - Parsing helpers

    static func splitEntry(_ line: String, allowPlain: Bool) -> (String, String)? {
        var body = line
        for bullet in ["- ", "* ", "• "] where body.hasPrefix(bullet) {
            body = String(body.dropFirst(bullet.count))
        }
        if body.hasPrefix("**") {
            let afterOpen = body.dropFirst(2)
            guard let close = afterOpen.range(of: "**") else { return nil }
            var term = String(afterOpen[..<close.lowerBound]).trimmingCharacters(in: .whitespaces)
            var rest = String(afterOpen[close.upperBound...]).trimmingCharacters(in: .whitespaces)
            if term.hasSuffix(":") { term.removeLast() }
            for sep in [":", "—", "–", "-"] where rest.hasPrefix(sep) {
                rest = String(rest.dropFirst(sep.count)).trimmingCharacters(in: .whitespaces)
                break
            }
            term = term.trimmingCharacters(in: .whitespaces)
            guard !term.isEmpty, !rest.isEmpty else { return nil }
            return (term, rest)
        }
        guard allowPlain, line.hasPrefix("- ") || line.hasPrefix("* ") else { return nil }
        guard let colon = body.firstIndex(of: ":") else { return nil }
        let term = body[..<colon].trimmingCharacters(in: .whitespaces)
        let rest = body[body.index(after: colon)...].trimmingCharacters(in: .whitespaces)
        guard !term.isEmpty, term.split(separator: " ").count <= 6, !rest.isEmpty else { return nil }
        return (term, rest)
    }

    /// "Antibody-drug conjugate (ADC)" gives ["Antibody-drug conjugate (ADC)",
    /// "Antibody-drug conjugate", "ADC"]. "Payload / linker" gives both words.
    static func aliasesFor(_ term: String) -> [String] {
        var parts: [String] = []
        var outside = ""
        var inside = ""
        var depth = 0
        for ch in term {
            if ch == "(" { depth += 1; continue }
            if ch == ")" { depth = max(0, depth - 1); if depth == 0 { parts.append(inside); inside = "" }; continue }
            if depth > 0 { inside.append(ch) } else { outside.append(ch) }
        }
        func pieces(_ text: String) -> [String] {
            text.components(separatedBy: " / ")
                .flatMap { $0.components(separatedBy: ",") }
                .map { $0.trimmingCharacters(in: .whitespaces) }
        }
        var aliases: [String] = []
        for alias in pieces(outside) + parts.flatMap(pieces) where isUsefulAlias(alias) {
            aliases.append(alias)
        }
        // Keep the whole term too when it is not just one of the pieces.
        let whole = outside.trimmingCharacters(in: .whitespaces)
        if aliases.isEmpty, isUsefulAlias(whole) { aliases.append(whole) }
        var seen = Set<String>()
        return aliases.filter { seen.insert($0.lowercased()).inserted }
    }

    static func isUsefulAlias(_ alias: String) -> Bool {
        let words = TextTools.words(in: alias)
        guard !words.isEmpty else { return false }
        let letters = alias.unicodeScalars.filter { CharacterSet.letters.contains($0) }.count
        return letters >= 2 && alias.count >= 2
    }

    static func find(_ phrase: [String], in words: [String], avoiding used: Set<Int>) -> Int? {
        guard words.count >= phrase.count else { return nil }
        outer: for start in 0...(words.count - phrase.count) {
            for (offset, target) in phrase.enumerated() {
                let position = start + offset
                if used.contains(position) || !sameWord(words[position], target) { continue outer }
            }
            return start
        }
        return nil
    }

    /// Matches simple plurals: "adcs" for "adc", "bacteria" stays as is.
    static func sameWord(_ spoken: String, _ term: String) -> Bool {
        if spoken == term { return true }
        if spoken == term + "s" || spoken == term + "es" { return true }
        if term.hasSuffix("y"), spoken == String(term.dropLast()) + "ies" { return true }
        return false
    }
}
