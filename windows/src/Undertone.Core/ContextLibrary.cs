namespace Undertone.Core;

/// <summary>One file of company context (notes, glossary, facts about you).</summary>
/// <param name="Path">Path relative to the context folder, always with "/", e.g. "notes/company.md".</param>
public sealed record ContextDocument(string Path, string Text);

/// <summary>A piece of a document, used when the context is too big to send whole.</summary>
public sealed record ContextChunk(string Path, int Index, string Text);

/// <summary>
/// All the company context the app can use. Small libraries are sent
/// whole (and cached by Claude, so each later question is quick and cheap).
/// Large libraries, or small local models, get only the most relevant pieces.
/// </summary>
public sealed class ContextLibrary
{
    /// <summary>Files the loader reads as text. PDF and Word files are read by the Windows app.</summary>
    public static readonly IReadOnlySet<string> TextExtensions = new HashSet<string> { "md", "markdown", "txt", "text" };

    /// <summary>
    /// The folder, inside the context folder, where Undertone keeps its own
    /// record of past meetings (see ContextJournal).
    /// </summary>
    public const string JournalFolder = "Undertone";

    public static bool IsJournal(string path) => path.StartsWith(JournalFolder + "/", StringComparison.Ordinal);

    public ContextLibrary(IEnumerable<ContextDocument> documents)
    {
        // Sorted so the prompt is byte-for-byte the same every time, which is
        // what lets Claude's prompt cache work.
        Documents = documents
            .Where(d => d.Text.Trim().Length > 0)
            .OrderBy(d => d.Path, StringComparer.Ordinal)
            .ToList();
        Notes = Documents.Where(d => !IsJournal(d.Path)).ToList();
        Journal = Documents.Where(d => IsJournal(d.Path)).ToList();
    }

    /// <summary>Every file, the meeting record included.</summary>
    public IReadOnlyList<ContextDocument> Documents { get; }
    /// <summary>
    /// The company notes: everything except Undertone's record of past
    /// meetings. These are what is sent (and cached) with each request.
    /// </summary>
    public IReadOnlyList<ContextDocument> Notes { get; }
    /// <summary>Undertone's record of past meetings, searched per question.</summary>
    public IReadOnlyList<ContextDocument> Journal { get; }

    public bool IsEmpty => Notes.Count == 0;
    /// <summary>Characters in the company notes (not counting past meetings).</summary>
    public int TotalCharacters => Notes.Sum(d => TextTools.Length(d.Text));
    public int JournalCharacters => Journal.Sum(d => TextTools.Length(d.Text));
    /// <summary>A rough token count (about four characters per token in English).</summary>
    public int EstimatedTokens => TotalCharacters / 4;

    /// <summary>
    /// Loads every text file under <paramref name="folder"/>, skipping hidden files,
    /// README files and files over <paramref name="maxFileBytes"/>.
    /// <paramref name="extraReaders"/> maps a file extension to a reader for other
    /// formats (the Windows app adds PDF and Word).
    /// </summary>
    public static ContextLibrary Load(string folder, long maxFileBytes = 2_000_000,
        IReadOnlyDictionary<string, Func<string, string?>>? extraReaders = null)
    {
        var docs = new List<ContextDocument>();
        if (!Directory.Exists(folder)) return new ContextLibrary(docs);
        var root = System.IO.Path.GetFullPath(folder);
        foreach (var file in VisibleFiles(root))
        {
            var info = new FileInfo(file);
            if (info.Length > maxFileBytes) continue;
            // A README explains the folder to people; it is not context.
            if (System.IO.Path.GetFileNameWithoutExtension(file).Equals("readme", StringComparison.OrdinalIgnoreCase)) continue;
            var ext = System.IO.Path.GetExtension(file).TrimStart('.').ToLowerInvariant();
            string? text = null;
            try
            {
                if (TextExtensions.Contains(ext)) text = File.ReadAllText(file);
                else if (extraReaders?.TryGetValue(ext, out var reader) == true) text = reader(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            if (text is null) continue;
            // Files saved on Windows end lines with \r\n; read them the same way as on a Mac.
            text = text.Replace("\r\n", "\n");
            var relative = System.IO.Path.GetRelativePath(root, file).Replace('\\', '/');
            docs.Add(new ContextDocument(relative, StripFrontMatter(text)));
        }
        return new ContextLibrary(docs);
    }

    private static IEnumerable<string> VisibleFiles(string folder)
    {
        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateFileSystemEntries(folder).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            yield break;
        }
        foreach (var entry in entries)
        {
            var name = System.IO.Path.GetFileName(entry);
            if (name.StartsWith('.')) continue;
            FileAttributes attributes;
            try { attributes = File.GetAttributes(entry); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            if ((attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
            if ((attributes & FileAttributes.Directory) != 0)
            {
                foreach (var nested in VisibleFiles(entry)) yield return nested;
            }
            else
            {
                yield return entry;
            }
        }
    }

    /// <summary>Removes a YAML front-matter block ("---" ... "---") from the top of a note.</summary>
    public static string StripFrontMatter(string text)
    {
        if (!(text.StartsWith("---\n", StringComparison.Ordinal) || text.StartsWith("---\r\n", StringComparison.Ordinal))) return text;
        var lines = text.Split('\n');
        var end = -1;
        for (var i = 1; i < lines.Length; i++)
        {
            if (TextTools.TrimSpaces(lines[i]) == "---") { end = i; break; }
        }
        if (end < 0) return text;
        return string.Join("\n", lines.Skip(end + 1)).Trim('\n', '\r', '\u000B', '\u000C', '\u0085', '\u2028', '\u2029');
    }

    /// <summary>Every document, wrapped in tags so the model can say which file a fact came from.</summary>
    public string FullText() => string.Join("\n\n", Notes.Select(d => Wrap(d.Path, d.Text)));

    /// <summary>
    /// The whole library when it fits in <paramref name="budget"/> characters, otherwise
    /// the pieces most relevant to <paramref name="query"/>, best first, until the budget is used.
    /// </summary>
    public string Text(string query, int budget) =>
        TotalCharacters <= budget ? FullText() : RelevantText(query, budget);

    public string RelevantText(string query, int budget) => Pick(RankedChunks(query), budget);

    /// <summary>
    /// The parts of past meetings most relevant to <paramref name="query"/>, up to
    /// <paramref name="budget"/> characters, or "" when nothing matches.
    /// </summary>
    public string JournalText(string query, int budget)
    {
        if (Journal.Count == 0 || budget <= 0) return "";
        var queryTerms = Terms(query).ToHashSet();
        if (queryTerms.Count == 0) return "";
        var ranked = Rank(Split(Journal, 1_200), queryTerms, onlyMatches: true);
        return Pick(ranked, budget);
    }

    private static string Pick(IEnumerable<ContextChunk> ranked, int budget)
    {
        var used = 0;
        var picked = new List<ContextChunk>();
        foreach (var chunk in ranked)
        {
            var cost = TextTools.Length(chunk.Text) + TextTools.Length(chunk.Path) + 40;
            if (used + cost > budget) continue;
            picked.Add(chunk);
            used += cost;
            if (used >= budget - 200) break;
        }
        // Put picked pieces back in file order so they read naturally.
        return string.Join("\n\n", picked
            .OrderBy(c => c.Path, StringComparer.Ordinal).ThenBy(c => c.Index)
            .Select(c => Wrap($"{c.Path} (part {c.Index + 1})", c.Text)));
    }

    /// <summary>Splits documents into pieces of about <paramref name="size"/> characters, on paragraph breaks.</summary>
    public List<ContextChunk> Chunks(int size = 1_200) => Split(Notes, size);

    private static List<ContextChunk> Split(IEnumerable<ContextDocument> documents, int size)
    {
        var result = new List<ContextChunk>();
        foreach (var doc in documents)
        {
            var current = "";
            var index = 0;
            foreach (var paragraph in doc.Text.Split("\n\n"))
            {
                if (current.Length > 0 && TextTools.Length(current) + TextTools.Length(paragraph) > size)
                {
                    result.Add(new ContextChunk(doc.Path, index, current));
                    index++;
                    current = "";
                }
                current += (current.Length == 0 ? "" : "\n\n") + paragraph;
            }
            if (current.Trim().Length > 0) result.Add(new ContextChunk(doc.Path, index, current));
        }
        return result;
    }

    /// <summary>Chunks ranked by BM25, a standard keyword-relevance score.</summary>
    public List<ContextChunk> RankedChunks(string query, int chunkSize = 1_200) =>
        Rank(Chunks(chunkSize), Terms(query).ToHashSet(), onlyMatches: false);

    /// <param name="onlyMatches">Leave out chunks that share no word with the query.</param>
    private static List<ContextChunk> Rank(List<ContextChunk> all, HashSet<string> queryTerms, bool onlyMatches)
    {
        if (all.Count == 0 || queryTerms.Count == 0) return onlyMatches ? [] : all;

        var tokenized = all.Select(c => Terms(c.Text + " " + c.Path)).ToList();
        var avgLength = (double)tokenized.Sum(t => t.Count) / all.Count;
        var documentFrequency = new Dictionary<string, int>();
        foreach (var tokens in tokenized)
        {
            foreach (var term in tokens.ToHashSet())
            {
                if (queryTerms.Contains(term)) documentFrequency[term] = documentFrequency.GetValueOrDefault(term) + 1;
            }
        }
        double n = all.Count;
        const double k1 = 1.2;
        const double b = 0.75;
        var scored = new List<(double Score, int Order)>();
        for (var i = 0; i < tokenized.Count; i++)
        {
            var tokens = tokenized[i];
            var counts = new Dictionary<string, int>();
            foreach (var t in tokens)
            {
                if (queryTerms.Contains(t)) counts[t] = counts.GetValueOrDefault(t) + 1;
            }
            var score = 0.0;
            // Sorted, so the sum (and so the ranking) is the same on every run and platform.
            foreach (var (term, tf) in counts.OrderBy(c => c.Key, StringComparer.Ordinal))
            {
                double df = documentFrequency.GetValueOrDefault(term);
                var idf = Math.Log(1 + (n - df + 0.5) / (df + 0.5));
                double length = tokens.Count;
                var denom = tf + k1 * (1 - b + b * length / Math.Max(avgLength, 1));
                score += idf * tf * (k1 + 1) / denom;
            }
            scored.Add((score, i));
        }
        return scored
            .Where(s => !onlyMatches || s.Score > 0)
            .OrderByDescending(s => s.Score).ThenBy(s => s.Order)
            .Select(s => all[s.Order])
            .ToList();
    }

    internal static string Wrap(string path, string text) =>
        $"<document path=\"{path}\">\n{text.Trim()}\n</document>";

    private static readonly HashSet<string> StopWords =
    [
        "the", "a", "an", "and", "or", "of", "to", "in", "on", "for", "with", "is", "are", "was", "were",
        "be", "been", "it", "its", "this", "that", "these", "those", "as", "at", "by", "from", "we", "you",
        "they", "i", "he", "she", "our", "your", "their", "so", "but", "if", "then", "than", "not", "no",
        "do", "does", "did", "have", "has", "had", "can", "could", "would", "should", "will", "just",
        "about", "what", "which", "who", "how", "why", "when", "where", "there", "here", "into", "out",
        "up", "down", "over", "more", "most", "some", "any", "all", "also", "very", "yeah", "um", "uh",
        "like", "know", "think", "really", "okay", "ok", "right", "well", "get", "got",
    ];

    internal static List<string> Terms(string text) =>
        TextTools.Words(text).Where(w => TextTools.Length(w) >= 2 && !StopWords.Contains(w)).ToList();
}
