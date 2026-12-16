import Foundation

/// One file of company context (notes, glossary, facts about you).
public struct ContextDocument: Sendable, Equatable {
    /// Path relative to the context folder, e.g. "notes/company.md".
    public var path: String
    public var text: String

    public init(path: String, text: String) {
        self.path = path
        self.text = text
    }
}

/// A piece of a document, used when the context is too big to send whole.
public struct ContextChunk: Sendable, Equatable {
    public var path: String
    public var index: Int
    public var text: String
}

/// All the company context the app can use. Small libraries are sent
/// whole (and cached by Claude, so each later question is quick and cheap).
/// Large libraries, or small local models, get only the most relevant pieces.
public struct ContextLibrary: Sendable, Equatable {
    /// Every file, the meeting record included.
    public private(set) var documents: [ContextDocument]
    /// The company notes: everything except Undertone's record of past
    /// meetings. These are what is sent (and cached) with each request.
    public private(set) var notes: [ContextDocument]
    /// Undertone's record of past meetings, searched per question.
    public private(set) var journal: [ContextDocument]

    /// Files the loader reads as text. PDFs are read by the Mac app.
    public static let textExtensions: Set<String> = ["md", "markdown", "txt", "text"]

    /// The folder, inside the context folder, where Undertone keeps its own
    /// record of past meetings (see ContextJournal).
    public static let journalFolder = "Undertone"

    public static func isJournal(_ path: String) -> Bool { path.hasPrefix(journalFolder + "/") }

    public init(documents: [ContextDocument]) {
        // Sorted so the prompt is byte-for-byte the same every time, which is
        // what lets Claude's prompt cache work.
        self.documents = documents
            .filter { !$0.text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }
            .sorted { $0.path < $1.path }
        notes = self.documents.filter { !Self.isJournal($0.path) }
        journal = self.documents.filter { Self.isJournal($0.path) }
    }

    public var isEmpty: Bool { notes.isEmpty }
    /// Characters in the company notes (not counting past meetings).
    public var totalCharacters: Int { notes.reduce(0) { $0 + $1.text.count } }
    public var journalCharacters: Int { journal.reduce(0) { $0 + $1.text.count } }
    /// A rough token count (about four characters per token in English).
    public var estimatedTokens: Int { totalCharacters / 4 }

    /// Loads every text file under `folder`, skipping hidden files, README
    /// files and files over `maxFileBytes`. `extraReaders` maps a file extension to a reader
    /// for other formats (the Mac app adds one for PDF).
    public static func load(
        from folder: URL,
        maxFileBytes: Int = 2_000_000,
        extraReaders: [String: @Sendable (URL) -> String?] = [:]
    ) -> ContextLibrary {
        let fm = FileManager.default
        guard let enumerator = fm.enumerator(
            at: folder,
            includingPropertiesForKeys: [.isRegularFileKey, .fileSizeKey],
            options: [.skipsHiddenFiles]
        ) else { return ContextLibrary(documents: []) }

        let base = folder.resolvingSymlinksInPath().standardizedFileURL.path
        var docs: [ContextDocument] = []
        for case let url as URL in enumerator {
            let values = try? url.resourceValues(forKeys: [.isRegularFileKey, .fileSizeKey])
            guard values?.isRegularFile == true else { continue }
            if let size = values?.fileSize, size > maxFileBytes { continue }
            // A README explains the folder to people; it is not context.
            if url.deletingPathExtension().lastPathComponent.lowercased() == "readme" { continue }
            let ext = url.pathExtension.lowercased()
            var text: String?
            if textExtensions.contains(ext) {
                text = try? String(contentsOf: url, encoding: .utf8)
            } else if let reader = extraReaders[ext] {
                text = reader(url)
            }
            // Files saved on Windows end lines with \r\n; read them the same way.
            guard let body = text?.replacingOccurrences(of: "\r\n", with: "\n") else { continue }
            var relative = url.resolvingSymlinksInPath().standardizedFileURL.path
            if relative.hasPrefix(base) {
                relative = String(relative.dropFirst(base.count))
                while relative.hasPrefix("/") { relative.removeFirst() }
            }
            docs.append(ContextDocument(path: relative, text: stripFrontMatter(body)))
        }
        return ContextLibrary(documents: docs)
    }

    /// Removes a YAML front-matter block ("---" ... "---") from the top of a note.
    public static func stripFrontMatter(_ text: String) -> String {
        guard text.hasPrefix("---\n") || text.hasPrefix("---\r\n") else { return text }
        let lines = text.components(separatedBy: "\n")
        guard let end = lines.dropFirst().firstIndex(where: { $0.trimmingCharacters(in: .whitespaces) == "---" }) else {
            return text
        }
        return lines[(end + 1)...].joined(separator: "\n").trimmingCharacters(in: .newlines)
    }

    /// Every document, wrapped in tags so the model can say which file a fact came from.
    public func fullText() -> String {
        notes.map { Self.wrap(path: $0.path, text: $0.text) }.joined(separator: "\n\n")
    }

    /// The whole library when it fits in `budget` characters, otherwise the
    /// pieces most relevant to `query`, best first, until the budget is used.
    public func text(for query: String, budget: Int) -> String {
        if totalCharacters <= budget { return fullText() }
        return relevantText(for: query, budget: budget)
    }

    public func relevantText(for query: String, budget: Int) -> String {
        Self.pick(rankedChunks(for: query), budget: budget)
    }

    /// The parts of past meetings most relevant to `query`, up to `budget`
    /// characters, or "" when nothing matches.
    public func journalText(for query: String, budget: Int) -> String {
        if journal.isEmpty || budget <= 0 { return "" }
        let queryTerms = Set(Self.terms(query))
        if queryTerms.isEmpty { return "" }
        let ranked = Self.rank(Self.split(journal, size: 1_200), queryTerms: queryTerms, onlyMatches: true)
        return Self.pick(ranked, budget: budget)
    }

    private static func pick(_ ranked: [ContextChunk], budget: Int) -> String {
        var used = 0
        var picked: [ContextChunk] = []
        for chunk in ranked {
            let cost = chunk.text.count + chunk.path.count + 40
            if used + cost > budget { continue }
            picked.append(chunk)
            used += cost
            if used >= budget - 200 { break }
        }
        // Put picked pieces back in file order so they read naturally.
        picked.sort { ($0.path, $0.index) < ($1.path, $1.index) }
        return picked.map { wrap(path: "\($0.path) (part \($0.index + 1))", text: $0.text) }
            .joined(separator: "\n\n")
    }

    /// Splits documents into pieces of about `size` characters, on paragraph breaks.
    public func chunks(size: Int = 1_200) -> [ContextChunk] { Self.split(notes, size: size) }

    private static func split(_ documents: [ContextDocument], size: Int) -> [ContextChunk] {
        var result: [ContextChunk] = []
        for doc in documents {
            var current = ""
            var index = 0
            for paragraph in doc.text.components(separatedBy: "\n\n") {
                if !current.isEmpty, current.count + paragraph.count > size {
                    result.append(ContextChunk(path: doc.path, index: index, text: current))
                    index += 1
                    current = ""
                }
                current += (current.isEmpty ? "" : "\n\n") + paragraph
            }
            if !current.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                result.append(ContextChunk(path: doc.path, index: index, text: current))
            }
        }
        return result
    }

    /// Chunks ranked by BM25, a standard keyword-relevance score.
    public func rankedChunks(for query: String, chunkSize: Int = 1_200) -> [ContextChunk] {
        Self.rank(chunks(size: chunkSize), queryTerms: Set(Self.terms(query)), onlyMatches: false)
    }

    /// - Parameter onlyMatches: leave out chunks that share no word with the query.
    private static func rank(_ all: [ContextChunk], queryTerms: Set<String>, onlyMatches: Bool) -> [ContextChunk] {
        guard !all.isEmpty, !queryTerms.isEmpty else { return onlyMatches ? [] : all }

        let tokenized = all.map { terms($0.text + " " + $0.path) }
        let avgLength = Double(tokenized.reduce(0) { $0 + $1.count }) / Double(all.count)
        var documentFrequency: [String: Int] = [:]
        for tokens in tokenized {
            for term in Set(tokens) where queryTerms.contains(term) {
                documentFrequency[term, default: 0] += 1
            }
        }
        let n = Double(all.count)
        let k1 = 1.2
        let b = 0.75
        var scored: [(score: Double, order: Int)] = []
        for (i, tokens) in tokenized.enumerated() {
            var counts: [String: Int] = [:]
            for t in tokens where queryTerms.contains(t) { counts[t, default: 0] += 1 }
            var score = 0.0
            // Sorted, so the sum (and so the ranking) is the same on every run and platform.
            for (term, tf) in counts.sorted(by: { $0.key < $1.key }) {
                let df = Double(documentFrequency[term] ?? 0)
                let idf = log(1 + (n - df + 0.5) / (df + 0.5))
                let length = Double(tokens.count)
                let denom = Double(tf) + k1 * (1 - b + b * length / max(avgLength, 1))
                score += idf * Double(tf) * (k1 + 1) / denom
            }
            scored.append((score, i))
        }
        return scored
            .filter { !onlyMatches || $0.score > 0 }
            .sorted { $0.score == $1.score ? $0.order < $1.order : $0.score > $1.score }
            .map { all[$0.order] }
    }

    static func wrap(path: String, text: String) -> String {
        "<document path=\"\(path)\">\n\(text.trimmingCharacters(in: .whitespacesAndNewlines))\n</document>"
    }

    private static let stopWords: Set<String> = [
        "the", "a", "an", "and", "or", "of", "to", "in", "on", "for", "with", "is", "are", "was", "were",
        "be", "been", "it", "its", "this", "that", "these", "those", "as", "at", "by", "from", "we", "you",
        "they", "i", "he", "she", "our", "your", "their", "so", "but", "if", "then", "than", "not", "no",
        "do", "does", "did", "have", "has", "had", "can", "could", "would", "should", "will", "just",
        "about", "what", "which", "who", "how", "why", "when", "where", "there", "here", "into", "out",
        "up", "down", "over", "more", "most", "some", "any", "all", "also", "very", "yeah", "um", "uh",
        "like", "know", "think", "really", "okay", "ok", "right", "well", "get", "got",
    ]

    static func terms(_ text: String) -> [String] {
        TextTools.words(in: text).filter { $0.count >= 2 && !stopWords.contains($0) }
    }
}
