using Undertone.Core;

namespace Undertone.Engine.Storage;

/// <summary>
/// Saves each meeting into Undertone's own section of the company context
/// (Context\Undertone\Meetings), so later meetings, and any other system that
/// reads the same folder, know what was decided and said before.
/// </summary>
public static class ContextJournalStore
{
    /// <summary>Writes (or rewrites) the meeting's file and returns its path.</summary>
    public static string Save(string contextFolder, MeetingRecord record, string notes, UndertoneSettings settings, TimeZoneInfo? timeZone = null)
    {
        var section = Path.Combine(contextFolder, ContextLibrary.JournalFolder);
        var meetings = Path.Combine(section, ContextJournal.MeetingsFolder);
        Directory.CreateDirectory(meetings);
        var readMe = Path.Combine(section, "README.md");
        if (!File.Exists(readMe)) File.WriteAllText(readMe, ContextJournal.ReadMe + "\n");

        var names = new SpeakerNames(me: settings.UserName.Trim());
        var text = ContextJournal.Markdown(record, notes, settings.AddTranscriptsToContext, names, timeZone);
        var path = Path.Combine(contextFolder, ContextJournal.RelativePath(record.StartedAt, record.Title, timeZone).Replace('/', Path.DirectorySeparatorChar));

        // Notes written again (perhaps with a new title) replace the meeting's earlier file.
        var marker = ContextJournal.IdLine(record.Id);
        foreach (var old in Directory.EnumerateFiles(meetings, "*.md"))
        {
            if (string.Equals(Path.GetFullPath(old), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                if (File.ReadLines(old).Take(8).Any(line => line.Trim() == marker)) File.Delete(old);
            }
            catch (IOException)
            {
                // Leave a file that is open elsewhere.
            }
        }
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, text);
        File.Move(temporary, path, overwrite: true);
        return path;
    }
}
