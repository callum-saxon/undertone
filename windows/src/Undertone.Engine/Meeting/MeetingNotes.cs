using Undertone.Core;
using Undertone.Engine.AI;
using Undertone.Engine.Storage;

namespace Undertone.Engine.Meeting;

/// <summary>Notes written for a meeting, and where it is saved now (the folder is renamed after the title).</summary>
/// <param name="ContextFile">Where the notes were added to the company context, if they were.</param>
public sealed record WrittenNotes(string Markdown, string Folder, MeetingRecord Record, string? ContextFile = null);

/// <summary>Writing the summary, decisions and action plan after a meeting.</summary>
public static class MeetingNotes
{
    public const string NothingTranscribed =
        "# Meeting\n\nNo speech was transcribed, so there is nothing to summarise. Check that Undertone may use the microphone " +
        "(Windows Settings, Privacy & security, Microphone) and that the right microphone is picked in Undertone's Settings, under Meetings.\n";

    public const string NoKey =
        "No Claude API key yet. Add one in Settings, under AI (or choose Undertone's own model there), then press Write again. The transcript is saved.";

    /// <summary>
    /// Asks the model for the notes, streaming them to <paramref name="onText"/>,
    /// then saves notes.md, renames the folder after the meeting's title and
    /// saves the record. With <paramref name="contextFolder"/>, and the setting
    /// on, the notes (and transcript) are also added to Undertone's section of
    /// the company context.
    /// </summary>
    public static async Task<WrittenNotes> WriteAsync(MeetingRecord record, string folder, UndertoneSettings settings,
        ContextLibrary library, LlmClient client, bool aiReady, Action<string>? onText = null, CancellationToken cancellationToken = default,
        string? notReadyMessage = null, string? contextFolder = null)
    {
        if (record.Segments.Count == 0) return new WrittenNotes(NothingTranscribed, folder, record);
        if (!aiReady) throw new LlmException(notReadyMessage ?? NoKey);

        var factory = new RequestFactory(settings, library);
        var request = factory.Notes(new Transcript(record.Segments), record.StartedAt, record.Mode);
        // A model on this computer writes a few words a second, so long notes can take minutes.
        var timeout = settings.Provider.IsLocal() ? TimeSpan.FromMinutes(20) : TimeSpan.FromMinutes(5);
        var reply = await client.RunAsync(request, timeout, onText, cancellationToken);
        var markdown = ModelText.Visible(reply.Text);

        var updated = record with { NotesModel = reply.Model };
        if (MeetingNaming.Title(markdown) is { } title)
        {
            updated = updated with { Title = title };
            folder = MeetingStore.Rename(folder, record.StartedAt, title);
        }
        MeetingStore.Save(updated, folder);
        MeetingStore.SaveNotes(markdown, folder);
        string? contextFile = null;
        if (contextFolder is not null && settings.AddMeetingsToContext)
        {
            contextFile = ContextJournalStore.Save(contextFolder, updated, markdown, settings);
        }
        return new WrittenNotes(markdown, folder, updated, contextFile);
    }

    /// <summary>Just the action plan section of the notes, or all of them if there is no such section.</summary>
    public static string ActionPlan(string notes)
    {
        var lines = new List<string>();
        var inPlan = false;
        foreach (var line in TextTools.SplitLines(notes))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("## ", StringComparison.Ordinal))
            {
                inPlan = trimmed.Contains("action", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (inPlan && trimmed.Length > 0) lines.Add(line);
        }
        return lines.Count == 0 ? ModelText.Visible(notes) : string.Join("\n", lines);
    }

    public static string TranscriptMarkdown(MeetingRecord record) =>
        TranscriptFormatter.Markdown(record.Title, record.StartedAt, record.Duration, record.Segments);
}
