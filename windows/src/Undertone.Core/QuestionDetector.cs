namespace Undertone.Core;

/// <summary>
/// Decides whether something said in the meeting is a question worth
/// answering for you. It is deliberately simple and fast: it runs on every
/// finished phrase, before any AI call.
/// </summary>
public sealed class QuestionDetector(string userName = "")
{
    /// <summary>Your name, so "Alex, what do you think?" scores higher.</summary>
    public string UserName { get; } = userName;

    private static readonly HashSet<string> QuestionWords =
        ["what", "whats", "why", "how", "when", "where", "who", "whos", "which", "whose"];

    /// <summary>Openers that make a question without a question word.</summary>
    private static readonly string[][] QuestionOpeners =
    [
        ["can", "you"], ["could", "you"], ["would", "you"], ["will", "you"], ["do", "you"],
        ["did", "you"], ["have", "you"], ["are", "you"], ["is", "there"], ["are", "there"],
        ["is", "it"], ["is", "that"], ["does", "it"], ["does", "that"], ["does", "anyone"],
        ["has", "anyone"], ["should", "we"], ["shall", "we"], ["can", "we"], ["could", "we"],
        ["do", "we"], ["is", "this"], ["are", "we"], ["any", "thoughts"], ["any", "questions"],
    ];

    /// <summary>Phrases that ask for an answer even without a question mark.</summary>
    private static readonly string[][] RequestPhrases =
    [
        ["tell", "us"], ["tell", "me"], ["walk", "us", "through"], ["walk", "me", "through"],
        ["explain"], ["thoughts", "on"], ["your", "view"], ["your", "take"], ["what", "do", "you", "think"],
        ["help", "me", "understand"], ["can", "someone"], ["remind", "me"], ["remind", "us"],
        ["talk", "us", "through"], ["how", "would", "you"], ["what", "would", "you"],
    ];

    /// <summary>Short tag questions that rarely need an answer ("right?", "you know?").</summary>
    private static readonly string[][] TagEndings =
    [
        ["right"], ["yeah"], ["ok"], ["okay"], ["you", "know"], ["isn", "t", "it"], ["don", "t", "you", "think"],
        ["agreed"], ["yes"], ["no"], ["eh"], ["huh"],
    ];

    /// <summary>A score from 0 to 1. Above about 0.5 is treated as a question.</summary>
    public double Score(string text)
    {
        var trimmed = text.Trim();
        var words = TextTools.Words(trimmed);
        if (words.Count < 3) return 0;

        var score = 0.0;
        var endsWithQuestionMark = trimmed.EndsWith('?');
        if (endsWithQuestionMark) score += 0.6;

        // "Alex, can you..." is read like "Can you...".
        var opening = StartsWithUserName(words) ? words.Skip(1).ToList() : words;
        if (opening.Count > 0 && QuestionWords.Contains(opening[0])) score += 0.5;
        if (QuestionOpeners.Any(o => StartsWith(opening, o))) score += 0.5;
        if (RequestPhrases.Any(p => Contains(words, p))) score += 0.35;
        if (AddressesUser(trimmed)) score += 0.25;

        // "...this works, right?" is usually not a real question.
        if (endsWithQuestionMark && words.Count <= 8
            && TagEndings.Any(t => EndsWith(words, t))
            && !(opening.Count > 0 && QuestionWords.Contains(opening[0])))
        {
            score -= 0.5;
        }
        return Math.Min(1, Math.Max(0, score));
    }

    public bool IsQuestion(string text, double threshold = 0.5) => Score(text) >= threshold;

    /// <summary>True when the phrase uses your first name.</summary>
    public bool AddressesUser(string text)
    {
        var name = FirstName();
        return TextTools.Length(name) >= 2 && TextTools.Words(text).Contains(name);
    }

    private string FirstName() => TextTools.Words(UserName).FirstOrDefault() ?? "";

    private bool StartsWithUserName(List<string> words)
    {
        var name = FirstName();
        return TextTools.Length(name) >= 2 && words.Count > 0 && words[0] == name;
    }

    private static bool StartsWith(List<string> words, string[] prefix) =>
        words.Count >= prefix.Length && prefix.Select((p, i) => words[i] == p).All(x => x);

    private static bool EndsWith(List<string> words, string[] suffix) =>
        words.Count >= suffix.Length && suffix.Select((s, i) => words[words.Count - suffix.Length + i] == s).All(x => x);

    internal static bool Contains(List<string> words, string[] phrase)
    {
        if (phrase.Length == 0 || words.Count < phrase.Length) return false;
        for (var i = 0; i <= words.Count - phrase.Length; i++)
        {
            if (words[i] != phrase[0]) continue;
            var match = true;
            for (var k = 1; k < phrase.Length; k++)
            {
                if (words[i + k] != phrase[k]) { match = false; break; }
            }
            if (match) return true;
        }
        return false;
    }
}
