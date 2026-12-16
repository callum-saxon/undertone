using System.Text;
using System.Text.RegularExpressions;
using Undertone.Core;

namespace Undertone.Engine.Speech;

/// <summary>
/// Cleans up what the speech model writes. Whisper sometimes writes things
/// nobody said: "[BLANK_AUDIO]", "(music)", "Thank you." on a cough, or the
/// same words over and over. This removes them.
/// </summary>
public static partial class SpeechFilter
{
    /// <summary>Lines Whisper is known to invent on noise or quiet.</summary>
    private static readonly HashSet<string> Phantoms =
    [
        "thank you", "thank you very much", "thank you so much", "thanks", "thanks for watching",
        "thank you for watching", "please subscribe", "like and subscribe", "you", "bye", "the end",
    ];

    [GeneratedRegex(@"\[[^\]]*\]|\([^)]*\)|\*[^*]*\*|♪+")]
    private static partial Regex Bracketed();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    /// <summary>
    /// The cleaned text, or null when nothing real was said.
    /// </summary>
    /// <param name="raw">What the model wrote.</param>
    /// <param name="speechSeconds">How long the audio sounded like speech.</param>
    /// <param name="probability">The model's average confidence, 0 to 1.</param>
    /// <param name="prompt">The prompt the model was given, which it sometimes reads back.</param>
    public static string? Clean(string raw, double speechSeconds, float probability, string prompt = "")
    {
        var text = Bracketed().Replace(raw, " ");
        text = Spaces().Replace(text, " ").Trim().TrimStart('-', '>', ' ');
        if (!text.Any(char.IsLetterOrDigit)) return null;
        text = CollapseRepeats(text);

        var key = Normalize(text);
        if (key.Contains("amara org", StringComparison.Ordinal) || key.StartsWith("subtitles by", StringComparison.Ordinal)
            || key.StartsWith("transcribed by", StringComparison.Ordinal))
        {
            return null;
        }
        if (Phantoms.Contains(key) && (speechSeconds < 1.0 || probability < 0.55)) return null;
        if (key.Length >= 12 && prompt.Length > 0 && Normalize(prompt).Contains(key, StringComparison.Ordinal)) return null;
        return text;
    }

    /// <summary>"we can we can we can we can do it" becomes "we can do it".</summary>
    public static string CollapseRepeats(string text)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var keys = words.Select(Normalize).ToArray();
        var kept = new List<string>(words.Length);
        var i = 0;
        while (i < words.Length)
        {
            var collapsed = false;
            for (var n = 1; n <= 6 && i + 3 * n <= words.Length; n++)
            {
                var copies = 1;
                while (i + (copies + 1) * n <= words.Length && SameWords(keys, i, i + copies * n, n)) copies++;
                if (copies >= 3)
                {
                    // Keep the last copy: it carries the closing punctuation.
                    kept.AddRange(words[(i + (copies - 1) * n)..(i + copies * n)]);
                    i += copies * n;
                    collapsed = true;
                    break;
                }
            }
            if (!collapsed) kept.Add(words[i++]);
        }
        return string.Join(' ', kept);
    }

    private static bool SameWords(string[] keys, int a, int b, int count)
    {
        for (var k = 0; k < count; k++)
        {
            if (keys[a + k].Length == 0 || keys[a + k] != keys[b + k]) return false;
        }
        return true;
    }

    /// <summary>Lower case, letters, digits and single spaces only.</summary>
    public static string Normalize(string text)
    {
        var builder = new StringBuilder(text.Length);
        var space = false;
        foreach (var c in text.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                if (space && builder.Length > 0) builder.Append(' ');
                builder.Append(c);
                space = false;
            }
            else
            {
                space = true;
            }
        }
        return builder.ToString();
    }

    /// <summary>
    /// A short prompt for the speech model with the company name and glossary
    /// terms, so it spells them the way your files do (Whisper reads about
    /// 220 tokens of prompt, so this stays short).
    /// </summary>
    public static string Prompt(string company, Glossary glossary, int limit = 600)
    {
        var terms = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(company) && seen.Add(company.Trim())) terms.Add(company.Trim());
        foreach (var entry in glossary.Entries)
        {
            if (seen.Add(entry.Term)) terms.Add(entry.Term);
        }
        var start = string.IsNullOrWhiteSpace(company) ? "A work meeting." : $"A meeting at {company.Trim()}.";
        if (terms.Count == 0) return start;
        var builder = new StringBuilder(start).Append(" Words used: ");
        var first = true;
        foreach (var term in terms)
        {
            var piece = first ? term : ", " + term;
            if (builder.Length + piece.Length + 1 > limit) break;
            builder.Append(piece);
            first = false;
        }
        return builder.Append('.').ToString();
    }

    /// <summary>The language code for the model: "en" for English-only models, else from the locale.</summary>
    public static string Language(SpeechModel model, string localeIdentifier)
    {
        if (model.EnglishOnly) return "en";
        var code = localeIdentifier.Split('-', '_')[0].ToLowerInvariant();
        return code.Length is 2 or 3 ? code : "auto";
    }
}
