import Foundation

/// Decides whether something said in the meeting is a question worth
/// answering for you. It is deliberately simple and fast: it runs on every
/// finished phrase, before any AI call.
public struct QuestionDetector: Sendable {
    /// Your first name, so "Alex, what do you think?" scores higher.
    public var userName: String

    public init(userName: String = "") {
        self.userName = userName
    }

    private static let questionWords: Set<String> = [
        "what", "whats", "why", "how", "when", "where", "who", "whos", "which", "whose",
    ]

    /// Openers that make a question without a question word.
    private static let questionOpeners: [[String]] = [
        ["can", "you"], ["could", "you"], ["would", "you"], ["will", "you"], ["do", "you"],
        ["did", "you"], ["have", "you"], ["are", "you"], ["is", "there"], ["are", "there"],
        ["is", "it"], ["is", "that"], ["does", "it"], ["does", "that"], ["does", "anyone"],
        ["has", "anyone"], ["should", "we"], ["shall", "we"], ["can", "we"], ["could", "we"],
        ["do", "we"], ["is", "this"], ["are", "we"], ["any", "thoughts"], ["any", "questions"],
    ]

    /// Phrases that ask for an answer even without a question mark.
    private static let requestPhrases: [[String]] = [
        ["tell", "us"], ["tell", "me"], ["walk", "us", "through"], ["walk", "me", "through"],
        ["explain"], ["thoughts", "on"], ["your", "view"], ["your", "take"], ["what", "do", "you", "think"],
        ["help", "me", "understand"], ["can", "someone"], ["remind", "me"], ["remind", "us"],
        ["talk", "us", "through"], ["how", "would", "you"], ["what", "would", "you"],
    ]

    /// Short tag questions that rarely need an answer ("right?", "you know?").
    private static let tagEndings: [[String]] = [
        ["right"], ["yeah"], ["ok"], ["okay"], ["you", "know"], ["isn", "t", "it"], ["don", "t", "you", "think"],
        ["agreed"], ["yes"], ["no"], ["eh"], ["huh"],
    ]

    /// A score from 0 to 1. Above about 0.5 is treated as a question.
    public func score(_ text: String) -> Double {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        let words = TextTools.words(in: trimmed)
        guard words.count >= 3 else { return 0 }

        var score = 0.0
        let endsWithQuestionMark = trimmed.hasSuffix("?")
        if endsWithQuestionMark { score += 0.6 }

        // "Alex, can you..." is read like "Can you...".
        let opening = startsWithUserName(words) ? Array(words.dropFirst()) : words
        if let first = opening.first, Self.questionWords.contains(first) { score += 0.5 }
        if Self.questionOpeners.contains(where: { opening.starts(with: $0) }) { score += 0.5 }
        if Self.requestPhrases.contains(where: { Self.contains(words, phrase: $0) }) { score += 0.35 }
        if addressesUser(trimmed) { score += 0.25 }

        // "...this works, right?" is usually not a real question.
        if endsWithQuestionMark, words.count <= 8,
           Self.tagEndings.contains(where: { words.suffix($0.count).elementsEqual($0) }),
           !(opening.first.map { Self.questionWords.contains($0) } ?? false) {
            score -= 0.5
        }
        return min(1, max(0, score))
    }

    public func isQuestion(_ text: String, threshold: Double = 0.5) -> Bool {
        score(text) >= threshold
    }

    /// True when the phrase uses your first name.
    public func addressesUser(_ text: String) -> Bool {
        let name = TextTools.words(in: userName).first ?? ""
        guard name.count >= 2 else { return false }
        return TextTools.words(in: text).contains(name)
    }

    private func startsWithUserName(_ words: [String]) -> Bool {
        let name = TextTools.words(in: userName).first ?? ""
        return name.count >= 2 && words.first == name
    }

    static func contains(_ words: [String], phrase: [String]) -> Bool {
        guard !phrase.isEmpty, words.count >= phrase.count else { return false }
        for i in 0...(words.count - phrase.count) where words[i] == phrase[0] {
            if Array(words[i..<(i + phrase.count)]) == phrase { return true }
        }
        return false
    }
}
