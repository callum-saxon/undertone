using System.Text;

namespace Undertone.Core;

/// <summary>
/// One entry from a glossary file: a term, its other names, and a short
/// plain-English explanation.
/// </summary>
public sealed record GlossaryEntry(string Term, IReadOnlyList<string> Aliases, string Explanation, string Source)
{
    public string Id => Term.ToLowerInvariant();
}

/// <summary>
/// Glossary terms found in your context files. When someone says one of
/// these words, its explanation is shown at once, with no AI call.
/// </summary>
public sealed class Glossary
{
    private readonly List<(List<string> Words, int Entry)> index = [];

    public Glossary(IEnumerable<GlossaryEntry> entries)
    {
        Entries = entries.ToList();
        var items = new List<(List<string>, int)>();
        for (var i = 0; i < Entries.Count; i++)
        {
            foreach (var alias in Entries[i].Aliases)
            {
                var words = TextTools.Words(alias);
                if (words.Count > 0) items.Add((words, i));
            }
        }
        // Longer phrases first, so "gut microbiome" wins over "microbiome".
        index = items.OrderByDescending(item => item.Item1.Count).ToList();
    }

    public IReadOnlyList<GlossaryEntry> Entries { get; }
    public bool IsEmpty => Entries.Count == 0;

    private static readonly string[] SectionWords = ["glossary", "terms", "jargon", "acronyms"];

    /// <summary>
    /// Reads glossary entries from Markdown. Only glossary files (a name
    /// containing "glossary") and sections headed "Glossary", "Terms",
    /// "Jargon" or "Acronyms" are read, so bold words in ordinary notes never
    /// turn into cards. Accepted line shapes:
    ///   - **Term:** explanation
    ///   - **Term** - explanation   (also with an en or em dash)
    ///   - Term: explanation
    /// </summary>
    public static List<GlossaryEntry> Parse(string markdown, string source, bool wholeFileIsGlossary = false)
    {
        var entries = new List<GlossaryEntry>();
        var inGlossarySection = wholeFileIsGlossary;
        foreach (var rawLine in TextTools.SplitLines(markdown))
        {
            var line = TextTools.TrimSpaces(rawLine);
            if (line.StartsWith('#'))
            {
                var heading = line.ToLowerInvariant();
                inGlossarySection = wholeFileIsGlossary || SectionWords.Any(heading.Contains);
                continue;
            }
            if (!inGlossarySection || SplitEntry(line, allowPlain: true) is not { } split) continue;
            var (term, explanation) = split;
            var aliases = AliasesFor(term);
            if (aliases.Count == 0 || TextTools.Length(explanation) < 3) continue;
            entries.Add(new GlossaryEntry(term, aliases, explanation, source));
        }
        return entries;
    }

    /// <summary>Glossary entries in the given documents.</summary>
    public static Glossary From(IEnumerable<ContextDocument> documents)
    {
        var all = new List<GlossaryEntry>();
        var seen = new HashSet<string>();
        foreach (var doc in documents)
        {
            var isGlossaryFile = doc.Path.ToLowerInvariant().Contains("glossary");
            foreach (var entry in Parse(doc.Text, doc.Path, isGlossaryFile))
            {
                if (seen.Add(entry.Id)) all.Add(entry);
            }
        }
        return new Glossary(all);
    }

    /// <summary>
    /// Entries whose term (or another name for it) appears in <paramref name="text"/>,
    /// in the order they were said. Entries whose id is in <paramref name="excluding"/> are skipped.
    /// </summary>
    public List<GlossaryEntry> Matches(string text, IReadOnlySet<string>? excluding = null)
    {
        var words = TextTools.Words(text);
        if (words.Count == 0) return [];
        var found = new List<(int Position, int Entry)>();
        var taken = new HashSet<int>();
        var usedPositions = new HashSet<int>();
        foreach (var (phrase, entryIndex) in index)
        {
            if (taken.Contains(entryIndex)) continue;
            var entry = Entries[entryIndex];
            if (excluding?.Contains(entry.Id) == true) continue;
            if (Find(phrase, words, usedPositions) is int position)
            {
                taken.Add(entryIndex);
                found.Add((position, entryIndex));
                for (var p = position; p < position + phrase.Count; p++) usedPositions.Add(p);
            }
        }
        return found.OrderBy(f => f.Position).Select(f => Entries[f.Entry]).ToList();
    }

    // Parsing helpers

    private static readonly string[] Bullets = ["- ", "* ", "• "];
    private static readonly string[] Separators = [":", "—", "–", "-"];

    internal static (string Term, string Explanation)? SplitEntry(string line, bool allowPlain)
    {
        var body = line;
        foreach (var bullet in Bullets)
        {
            if (body.StartsWith(bullet, StringComparison.Ordinal)) body = body[bullet.Length..];
        }
        if (body.StartsWith("**", StringComparison.Ordinal))
        {
            var afterOpen = body[2..];
            var close = afterOpen.IndexOf("**", StringComparison.Ordinal);
            if (close < 0) return null;
            var term = TextTools.TrimSpaces(afterOpen[..close]);
            var rest = TextTools.TrimSpaces(afterOpen[(close + 2)..]);
            if (term.EndsWith(':')) term = term[..^1];
            foreach (var sep in Separators)
            {
                if (rest.StartsWith(sep, StringComparison.Ordinal))
                {
                    rest = TextTools.TrimSpaces(rest[sep.Length..]);
                    break;
                }
            }
            term = TextTools.TrimSpaces(term);
            if (term.Length == 0 || rest.Length == 0) return null;
            return (term, rest);
        }
        if (!allowPlain || !(line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))) return null;
        var colon = body.IndexOf(':');
        if (colon < 0) return null;
        var plainTerm = TextTools.TrimSpaces(body[..colon]);
        var plainRest = TextTools.TrimSpaces(body[(colon + 1)..]);
        if (plainTerm.Length == 0 || plainTerm.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 6 || plainRest.Length == 0) return null;
        return (plainTerm, plainRest);
    }

    /// <summary>
    /// "Antibody-drug conjugate (ADC)" gives ["Antibody-drug conjugate", "ADC"].
    /// "Payload / linker" gives both words.
    /// </summary>
    internal static List<string> AliasesFor(string term)
    {
        var parts = new List<string>();
        var outside = new StringBuilder();
        var inside = new StringBuilder();
        var depth = 0;
        foreach (var ch in term)
        {
            if (ch == '(') { depth++; continue; }
            if (ch == ')')
            {
                depth = Math.Max(0, depth - 1);
                if (depth == 0) { parts.Add(inside.ToString()); inside.Clear(); }
                continue;
            }
            if (depth > 0) inside.Append(ch); else outside.Append(ch);
        }

        static IEnumerable<string> Pieces(string text) =>
            text.Split(" / ").SelectMany(p => p.Split(',')).Select(TextTools.TrimSpaces);

        var aliases = Pieces(outside.ToString()).Concat(parts.SelectMany(Pieces)).Where(IsUsefulAlias).ToList();
        // Keep the whole term too when it is not just one of the pieces.
        var whole = TextTools.TrimSpaces(outside.ToString());
        if (aliases.Count == 0 && IsUsefulAlias(whole)) aliases.Add(whole);
        var seen = new HashSet<string>();
        return aliases.Where(a => seen.Add(a.ToLowerInvariant())).ToList();
    }

    internal static bool IsUsefulAlias(string alias)
    {
        if (TextTools.Words(alias).Count == 0) return false;
        var letters = alias.EnumerateRunes().Count(TextTools.IsLetter);
        return letters >= 2 && TextTools.Length(alias) >= 2;
    }

    internal static int? Find(List<string> phrase, List<string> words, HashSet<int> used)
    {
        if (words.Count < phrase.Count) return null;
        for (var start = 0; start <= words.Count - phrase.Count; start++)
        {
            var ok = true;
            for (var offset = 0; offset < phrase.Count; offset++)
            {
                var position = start + offset;
                if (used.Contains(position) || !SameWord(words[position], phrase[offset])) { ok = false; break; }
            }
            if (ok) return start;
        }
        return null;
    }

    /// <summary>Matches simple plurals: "adcs" for "adc", "bacteria" stays as is.</summary>
    internal static bool SameWord(string spoken, string term)
    {
        if (spoken == term) return true;
        if (spoken == term + "s" || spoken == term + "es") return true;
        return term.EndsWith('y') && spoken == term[..^1] + "ies";
    }
}
