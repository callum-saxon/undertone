using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using UglyToad.PdfPig;
using Undertone.Core;

namespace Undertone.Engine.Storage;

/// <summary>
/// Where things live on disk. Everything is plain files you can open:
///   Documents\Undertone\Context    your notes about the company (Markdown, text, PDF, Word)
///   Documents\Undertone\Meetings   one folder per meeting (transcript, notes, action plan)
///   %APPDATA%\Undertone            settings.json
///   %LOCALAPPDATA%\Undertone       speech models and the log
/// Set UNDERTONE_HOME to keep all of it in one other folder (used by the self-tests).
/// </summary>
public static class AppPaths
{
    private static string? Home => Environment.GetEnvironmentVariable("UNDERTONE_HOME") is { Length: > 0 } home ? home : null;

    public static string DocumentsRoot => Home is { } home
        ? Path.Combine(home, "Documents")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Undertone");

    public static string SettingsFolder => Home is { } home
        ? Path.Combine(home, "AppData")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Undertone");

    public static string LocalFolder => Home is { } home
        ? Path.Combine(home, "LocalAppData")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Undertone");

    public static string SettingsFile => Path.Combine(SettingsFolder, "settings.json");
    public static string ModelsFolder => Path.Combine(LocalFolder, "Models");
    public static string LogFile => Path.Combine(LocalFolder, "undertone.log");

    public static string ContextFolder(UndertoneSettings settings) =>
        string.IsNullOrWhiteSpace(settings.ContextFolderPath) ? Path.Combine(DocumentsRoot, "Context") : settings.ContextFolderPath;

    public static string MeetingsFolder(UndertoneSettings settings) =>
        string.IsNullOrWhiteSpace(settings.MeetingsFolderPath) ? Path.Combine(DocumentsRoot, "Meetings") : settings.MeetingsFolderPath;

    /// <summary>
    /// The starter files shipped beside the app. When running from
    /// the repository there is no such folder, so the repository's own
    /// context folder is used instead.
    /// </summary>
    public static string? StarterContext
    {
        get
        {
            var shipped = Path.Combine(AppContext.BaseDirectory, "StarterContext");
            if (Directory.Exists(shipped)) return shipped;
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, "context");
                if (Directory.Exists(candidate) && File.Exists(Path.Combine(dir.FullName, "VERSION"))) return candidate;
                dir = dir.Parent;
            }
            return null;
        }
    }

    /// <summary>Copies the starter files into the context folder the first time the app runs.</summary>
    public static bool SeedContextIfNeeded(UndertoneSettings settings)
    {
        var folder = ContextFolder(settings);
        return !Directory.Exists(folder) && CopyStarterFiles(folder) > 0;
    }

    /// <summary>
    /// Copies any starter file that is missing from <paramref name="folder"/>.
    /// Never overwrites your own edits. Returns how many files were copied.
    /// </summary>
    public static int CopyStarterFiles(string folder)
    {
        if (StarterContext is not { } starter) return 0;
        Directory.CreateDirectory(folder);
        var copied = 0;
        foreach (var file in Directory.EnumerateFiles(starter, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(folder, Path.GetRelativePath(starter, file));
            if (File.Exists(target)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            try
            {
                File.Copy(file, target);
                copied++;
            }
            catch (IOException)
            {
                // Skip a file that cannot be copied; the rest still are.
            }
        }
        return copied;
    }
}

/// <summary>Settings are kept as JSON in %APPDATA%\Undertone\settings.json.</summary>
public static class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new(Json.Indented);

    /// <summary>
    /// Reads the settings. A missing or broken value falls back to its
    /// default on its own, so one bad line never resets everything.
    /// </summary>
    public static UndertoneSettings Load(string? path = null)
    {
        path ??= AppPaths.SettingsFile;
        var settings = new UndertoneSettings();
        if (!File.Exists(path)) return settings;
        JsonObject? saved;
        try
        {
            saved = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        }
        catch (Exception e) when (e is JsonException or IOException)
        {
            return settings;
        }
        if (saved is null) return settings;
        foreach (var property in typeof(UndertoneSettings).GetProperties())
        {
            var name = property.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonPropertyNameAttribute), false)
                .OfType<System.Text.Json.Serialization.JsonPropertyNameAttribute>().FirstOrDefault()?.Name;
            if (name is null || !property.CanWrite || !saved.TryGetPropertyValue(name, out var value)) continue;
            try
            {
                var parsed = value.Deserialize(property.PropertyType, Options);
                if (parsed is not null || Nullable.GetUnderlyingType(property.PropertyType) is not null || !property.PropertyType.IsValueType)
                {
                    if (parsed is not null || property.PropertyType == typeof(string)) property.SetValue(settings, parsed);
                }
            }
            catch (Exception e) when (e is JsonException or NotSupportedException or InvalidOperationException)
            {
                // Keep the default for this one setting.
            }
        }
        return settings;
    }

    public static void Save(UndertoneSettings settings, string? path = null)
    {
        path ??= AppPaths.SettingsFile;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(settings, Options));
        File.Move(temporary, path, overwrite: true);
    }
}

/// <summary>Reads your context folder. Besides Markdown and text, PDF and Word files are read as plain text.</summary>
public static class ContextStore
{
    public static readonly IReadOnlyDictionary<string, Func<string, string?>> Readers = new Dictionary<string, Func<string, string?>>
    {
        ["pdf"] = ReadPdf,
        ["docx"] = ReadDocx,
    };

    public static ContextLibrary Load(string folder) => ContextLibrary.Load(folder, extraReaders: Readers);

    public static string? ReadPdf(string path)
    {
        try
        {
            using var document = PdfDocument.Open(path);
            var pages = document.GetPages().Select(page => page.Text.Trim()).Where(t => t.Length > 0);
            var text = string.Join("\n\n", pages);
            return text.Length == 0 ? null : text;
        }
        catch (Exception)
        {
            // A damaged or protected PDF is skipped, like any unreadable file.
            return null;
        }
    }

    /// <summary>The text of a Word file: one paragraph per line, tables and headings included.</summary>
    public static string? ReadDocx(string path)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var entry = zip.GetEntry("word/document.xml");
            if (entry is null) return null;
            using var stream = entry.Open();
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            var text = new StringBuilder();
            var paragraph = new StringBuilder();
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element)
                {
                    switch (reader.LocalName)
                    {
                        case "t" when !reader.IsEmptyElement:
                            paragraph.Append(reader.ReadElementContentAsString());
                            break;
                        case "tab":
                            paragraph.Append('\t');
                            break;
                        case "br":
                            paragraph.Append('\n');
                            break;
                    }
                }
                else if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "p")
                {
                    var line = paragraph.ToString().TrimEnd();
                    if (line.Length > 0) text.Append(line).Append("\n\n");
                    paragraph.Clear();
                }
            }
            var result = text.ToString().Trim();
            return result.Length == 0 ? null : result;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or XmlException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>A saved meeting, for the Recent meetings menu.</summary>
public sealed record SavedMeeting(string Folder, string Title, DateTimeOffset StartedAt, bool HasNotes);

/// <summary>
/// Saves meetings as plain files, one folder each:
///   transcript.md  the conversation, with times and who spoke
///   notes.md       summary, decisions and the action plan
///   meeting.json   everything, for the app to read back
/// </summary>
public static class MeetingStore
{
    public const string RecordFile = "meeting.json";
    public const string TranscriptFile = "transcript.md";
    public const string NotesFile = "notes.md";

    public static string CreateFolder(string root, DateTimeOffset startedAt)
    {
        Directory.CreateDirectory(root);
        var name = MeetingNaming.FolderName(startedAt, null);
        var folder = Path.Combine(root, name);
        var n = 2;
        while (Directory.Exists(folder))
        {
            folder = Path.Combine(root, $"{name} {n}");
            n++;
        }
        Directory.CreateDirectory(folder);
        return folder;
    }

    public static void Save(MeetingRecord record, string folder)
    {
        WriteAtomic(Path.Combine(folder, RecordFile), record.Encode());
        var markdown = TranscriptFormatter.Markdown(record.Title, record.StartedAt, record.Duration, record.Segments);
        WriteAtomic(Path.Combine(folder, TranscriptFile), markdown);
    }

    public static MeetingRecord? Load(string folder)
    {
        var file = Path.Combine(folder, RecordFile);
        try
        {
            return File.Exists(file) ? MeetingRecord.Decode(File.ReadAllText(file)) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    public static string? Notes(string folder)
    {
        var file = Path.Combine(folder, NotesFile);
        return File.Exists(file) ? File.ReadAllText(file) : null;
    }

    public static void SaveNotes(string markdown, string folder) => WriteAtomic(Path.Combine(folder, NotesFile), markdown);

    /// <summary>
    /// Renames "2026-12-16 10.15 Meeting" to "2026-12-16 10.15 Pipeline review".
    /// Returns the folder's new location (or the old one if renaming failed).
    /// </summary>
    public static string Rename(string folder, DateTimeOffset startedAt, string title)
    {
        var name = MeetingNaming.FolderName(startedAt, title);
        if (name == Path.GetFileName(folder)) return folder;
        var target = Path.Combine(Path.GetDirectoryName(folder)!, name);
        if (Directory.Exists(target)) return folder;
        try
        {
            Directory.Move(folder, target);
            return target;
        }
        catch (IOException)
        {
            return folder;
        }
        catch (UnauthorizedAccessException)
        {
            return folder;
        }
    }

    public static List<SavedMeeting> Recent(string root, int limit = 10)
    {
        if (!Directory.Exists(root)) return [];
        // Folder names start with the date, so the newest sort last.
        var newestFirst = Directory.EnumerateDirectories(root)
            .Where(f => !Path.GetFileName(f).StartsWith('.'))
            .OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal)
            .Take(limit * 3);
        var meetings = new List<SavedMeeting>();
        foreach (var folder in newestFirst)
        {
            if (Load(folder) is not { } record) continue;
            meetings.Add(new SavedMeeting(folder, record.Title, record.StartedAt, File.Exists(Path.Combine(folder, NotesFile))));
        }
        return meetings.OrderByDescending(m => m.StartedAt).Take(limit).ToList();
    }

    private static void WriteAtomic(string path, string text)
    {
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, text, new UTF8Encoding(false));
        File.Move(temporary, path, overwrite: true);
    }
}
