namespace Undertone.Core;

/// <summary>
/// Tells voices apart. Each phrase gets a voice print (a speaker embedding:
/// a list of numbers that describes how someone sounds, their pitch, tone and
/// timbre) from a small model on the computer. Phrases whose prints are close
/// are grouped as one person.
///
/// During the meeting each phrase is placed at once (<see cref="Assign"/>).
/// When it ends, <see cref="Settle"/> looks at every phrase again with the
/// whole meeting in view, which fixes most early mistakes.
///
/// The numbers below were tuned on six recorded meetings of four people
/// each (the AMI meeting corpus), for both a room microphone and headsets.
/// </summary>
public sealed class VoiceClusterer(double threshold = 0.5, int maxVoices = 8, double minSecondsForNewVoice = 1.5, double mergeThreshold = 0.55)
{
    /// <summary>How alike two prints must be (cosine similarity, -1 to 1) to count as the same person.</summary>
    public double Threshold { get; } = threshold;
    /// <summary>When settling, two voices this alike are joined into one person.</summary>
    public double MergeThreshold { get; } = mergeThreshold;
    public int MaxVoices { get; } = maxVoices;
    /// <summary>Phrases shorter than this never start a new voice: their prints are less reliable.</summary>
    public double MinSecondsForNewVoice { get; } = minSecondsForNewVoice;

    private readonly List<double[]> sums = [];
    private readonly List<(double[] Print, double Weight, int Voice)> phrases = [];

    public int VoiceCount => sums.Count;
    public int PhraseCount => phrases.Count;

    /// <summary>Places one phrase and returns its voice: 1, 2, 3…</summary>
    public int Assign(IReadOnlyList<float> print, double seconds)
    {
        var p = Normalized(print);
        var weight = Weight(seconds);
        var (best, similarity) = Nearest(p, sums);
        int index;
        if (best >= 0 && (similarity >= Threshold || seconds < MinSecondsForNewVoice || sums.Count >= MaxVoices))
        {
            index = best;
        }
        else
        {
            sums.Add(new double[p.Length]);
            index = sums.Count - 1;
        }
        AddTo(sums[index], p, weight);
        phrases.Add((p, weight, index));
        return index + 1;
    }

    /// <summary>
    /// Looks at every phrase again: moves each to the voice it is closest to,
    /// joins voices that turn out to be one person, and folds voices heard for
    /// under <paramref name="minVoiceSeconds"/> into the nearest other. Returns
    /// the voice of each phrase, in the order they were assigned, numbered by
    /// who spoke first.
    /// </summary>
    public List<int> Settle(double? mergeThreshold = null, double minVoiceSeconds = 10, int rounds = 5)
    {
        if (phrases.Count == 0) return [];
        var merge = mergeThreshold ?? MergeThreshold;
        var labels = phrases.Select(x => x.Voice).ToArray();
        for (var round = 0; round < rounds; round++)
        {
            var centroids = Centroids(labels);
            var changed = Reassign(labels, centroids);
            changed |= MergeClosest(labels, merge);
            if (!changed) break;
        }
        FoldSmall(labels, minVoiceSeconds);

        // Number voices 1, 2, 3… in the order they were first heard.
        var order = new Dictionary<int, int>();
        var result = new List<int>(labels.Length);
        foreach (var label in labels)
        {
            if (!order.TryGetValue(label, out var number))
            {
                number = order.Count + 1;
                order[label] = number;
            }
            result.Add(number);
        }
        return result;
    }

    private static double Weight(double seconds) => Math.Clamp(seconds, 0.5, 10);

    private Dictionary<int, double[]> Centroids(int[] labels)
    {
        var result = new Dictionary<int, double[]>();
        for (var i = 0; i < phrases.Count; i++)
        {
            if (!result.TryGetValue(labels[i], out var sum))
            {
                sum = new double[phrases[i].Print.Length];
                result[labels[i]] = sum;
            }
            AddTo(sum, phrases[i].Print, phrases[i].Weight);
        }
        return result;
    }

    private bool Reassign(int[] labels, Dictionary<int, double[]> centroids)
    {
        var keys = centroids.Keys.Order().ToList();
        var list = keys.Select(k => centroids[k]).ToList();
        var changed = false;
        for (var i = 0; i < phrases.Count; i++)
        {
            var (best, _) = Nearest(phrases[i].Print, list);
            if (best < 0) continue;
            var label = keys[best];
            if (label != labels[i])
            {
                labels[i] = label;
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>Joins the two closest voices when they are as alike as one person's phrases usually are.</summary>
    private bool MergeClosest(int[] labels, double threshold)
    {
        var centroids = Centroids(labels);
        var keys = centroids.Keys.Order().ToList();
        var bestSimilarity = double.NegativeInfinity;
        (int A, int B) pair = (-1, -1);
        for (var i = 0; i < keys.Count; i++)
        {
            for (var j = i + 1; j < keys.Count; j++)
            {
                var similarity = Cosine(centroids[keys[i]], centroids[keys[j]]);
                if (similarity > bestSimilarity)
                {
                    bestSimilarity = similarity;
                    pair = (keys[i], keys[j]);
                }
            }
        }
        if (pair.A < 0 || bestSimilarity < threshold) return false;
        for (var i = 0; i < labels.Length; i++)
        {
            if (labels[i] == pair.B) labels[i] = pair.A;
        }
        return true;
    }

    private void FoldSmall(int[] labels, double minVoiceSeconds)
    {
        while (true)
        {
            var seconds = new Dictionary<int, double>();
            for (var i = 0; i < labels.Length; i++) seconds[labels[i]] = seconds.GetValueOrDefault(labels[i]) + phrases[i].Weight;
            if (seconds.Count < 2) return;
            var smallest = seconds.OrderBy(p => p.Value).ThenBy(p => p.Key).First();
            if (smallest.Value >= minVoiceSeconds) return;
            var centroids = Centroids(labels);
            centroids.Remove(smallest.Key);
            var keys = centroids.Keys.Order().ToList();
            var list = keys.Select(k => centroids[k]).ToList();
            for (var i = 0; i < labels.Length; i++)
            {
                if (labels[i] != smallest.Key) continue;
                var (best, _) = Nearest(phrases[i].Print, list);
                labels[i] = keys[best];
            }
        }
    }

    // Vector maths, in doubles and in a fixed order so both apps get the same answer.

    private static double[] Normalized(IReadOnlyList<float> print)
    {
        var v = new double[print.Count];
        var length = 0.0;
        for (var i = 0; i < v.Length; i++)
        {
            v[i] = print[i];
            length += v[i] * v[i];
        }
        length = Math.Sqrt(length);
        if (length > 0)
        {
            for (var i = 0; i < v.Length; i++) v[i] /= length;
        }
        return v;
    }

    private static void AddTo(double[] sum, double[] p, double weight)
    {
        for (var i = 0; i < sum.Length && i < p.Length; i++) sum[i] += p[i] * weight;
    }

    private static double Cosine(double[] a, double[] b)
    {
        double dot = 0, la = 0, lb = 0;
        for (var i = 0; i < a.Length && i < b.Length; i++)
        {
            dot += a[i] * b[i];
            la += a[i] * a[i];
            lb += b[i] * b[i];
        }
        return la == 0 || lb == 0 ? 0 : dot / Math.Sqrt(la * lb);
    }

    private static (int Index, double Similarity) Nearest(double[] p, IReadOnlyList<double[]> centroids)
    {
        var best = -1;
        var bestSimilarity = double.NegativeInfinity;
        for (var i = 0; i < centroids.Count; i++)
        {
            var similarity = Cosine(p, centroids[i]);
            if (similarity > bestSimilarity)
            {
                best = i;
                bestSimilarity = similarity;
            }
        }
        return (best, bestSimilarity);
    }
}

/// <summary>
/// Undertone's own section of the company context: one file per meeting,
/// with its notes (and, if wanted, its transcript), so later meetings, and
/// any other system that reads the same folder, know what was said before.
/// </summary>
public static class ContextJournal
{
    public const string MeetingsFolder = "Meetings";

    /// <summary>Path of a meeting's file, relative to the context folder: "Undertone/Meetings/2026-12-16 10.15 Pipeline review.md".</summary>
    public static string RelativePath(DateTimeOffset startedAt, string title, TimeZoneInfo? timeZone = null) =>
        $"{ContextLibrary.JournalFolder}/{MeetingsFolder}/{MeetingNaming.FolderName(startedAt, title, timeZone)}.md";

    /// <summary>The front-matter line that ties a file to its meeting, so notes written again replace it.</summary>
    public static string IdLine(Guid id) => $"meeting-id: {id.ToString("D").ToLowerInvariant()}";

    /// <summary>A short note for people and other tools that open the folder. README files are not read as context.</summary>
    public const string ReadMe = """
        # Undertone's meeting record

        Undertone writes one file here after each meeting: the notes, decisions and actions, and the transcript.
        It reads them back, so answers in later meetings can use what was said before.

        Point other tools that use the company context at the whole context folder, this one included, so they see the same record.
        Edit or delete any file; Undertone only adds new ones.
        """;

    /// <summary>The file's text: the notes under a dated heading, then the transcript if <paramref name="includeTranscript"/>.</summary>
    public static string Markdown(MeetingRecord record, string notes, bool includeTranscript, SpeakerNames? names = null, TimeZoneInfo? timeZone = null)
    {
        names ??= new SpeakerNames();
        var body = WithoutTitle(ModelText.Visible(notes)).Trim();
        var output = new System.Text.StringBuilder();
        output.Append("---\n");
        output.Append("written-by: Undertone\n");
        output.Append(IdLine(record.Id)).Append('\n');
        output.Append($"meeting: {record.Title}\n");
        output.Append($"date: {DateText.FolderStamp(record.StartedAt, timeZone)}\n");
        output.Append($"mode: {record.Mode.DisplayName()}\n");
        output.Append("---\n\n");
        output.Append($"# {record.Title} ({DateText.Long(record.StartedAt, timeZone)})\n\n");
        output.Append(body.Length == 0 ? "_No notes were written._" : body);
        output.Append('\n');
        if (includeTranscript && record.Segments.Count > 0)
        {
            output.Append("\n## Transcript\n\n");
            foreach (var group in TranscriptFormatter.Merged(record.Segments))
            {
                output.Append($"**{names.Name(group)}** [{TranscriptFormatter.Clock(group.Start)}]  \n{group.Text}\n\n");
            }
        }
        return output.ToString().TrimEnd('\n') + "\n";
    }

    /// <summary>The notes without their first "# Title" line (the file has its own heading).</summary>
    private static string WithoutTitle(string notes)
    {
        var lines = notes.Replace("\r\n", "\n").Split('\n').ToList();
        var index = lines.FindIndex(l => l.Trim().Length > 0);
        if (index >= 0 && lines[index].TrimStart().StartsWith("# ", StringComparison.Ordinal)) lines.RemoveAt(index);
        return string.Join("\n", lines);
    }
}
