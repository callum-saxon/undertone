using System.IO.Compression;
using System.Text;
using Undertone.Core;
using Undertone.Engine.Storage;

namespace Undertone.Tests;

public class StorageTests
{
    [Fact]
    public void SettingsRoundTripAndOneBadValueKeepsTheRest()
    {
        var folder = Directory.CreateTempSubdirectory("undertone-settings").FullName;
        var file = Path.Combine(folder, "settings.json");
        var settings = new UndertoneSettings { UserName = "Alex", Provider = AIProvider.Local, SpeechModel = "base.en-q5_1", AutoAnswer = false };
        settings.SetShortcut(new Shortcut(0x51, 3), ShortcutAction.AnswerNow);
        SettingsStore.Save(settings, file);
        Assert.True(SettingsStore.Load(file).SameAs(settings));

        var text = File.ReadAllText(file).Replace("\"autoAnswer\": false", "\"autoAnswer\": \"not a bool\"");
        File.WriteAllText(file, text);
        var loaded = SettingsStore.Load(file);
        Assert.True(loaded.AutoAnswer);            // back to its default
        Assert.Equal("Alex", loaded.UserName);   // the rest is kept
        Assert.Equal(AIProvider.Local, loaded.Provider);

        File.WriteAllText(file, "{ broken");
        Assert.True(SettingsStore.Load(file).SameAs(new UndertoneSettings()));
        Assert.True(SettingsStore.Load(Path.Combine(folder, "missing.json")).SameAs(new UndertoneSettings()));
    }

    [Fact]
    public void MacSettingsFilesAreReadToo()
    {
        // The Mac writes the same names; Windows-only settings keep their defaults.
        var file = Path.Combine(Directory.CreateTempSubdirectory("undertone-settings").FullName, "settings.json");
        File.WriteAllText(file, """{"userName":"Dana","provider":"local","localBaseURL":"http://localhost:1234/v1","lastMode":"inPerson","voiceProcessing":true}""");
        var loaded = SettingsStore.Load(file);
        Assert.Equal("Dana", loaded.UserName);
        Assert.Equal(AIProvider.Local, loaded.Provider);
        Assert.Equal("http://localhost:1234/v1", loaded.LocalBaseUrl);
        Assert.Equal(MeetingMode.InPerson, loaded.LastMode);
        Assert.Equal("small.en-q5_1", loaded.SpeechModel);
    }

    [Fact]
    public void WordFilesAreReadAsText()
    {
        var file = Path.Combine(Directory.CreateTempSubdirectory("undertone-docx").FullName, "notes.docx");
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("word/document.xml");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write("""
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body>
                <w:p><w:r><w:t>Pipeline</w:t></w:r><w:r><w:t xml:space="preserve"> review</w:t></w:r></w:p>
                <w:p><w:r><w:t>Owner:</w:t></w:r><w:r><w:tab/><w:t>Priya</w:t></w:r></w:p>
                <w:p></w:p>
                </w:body></w:document>
                """);
        }
        Assert.Equal("Pipeline review\n\nOwner:\tPriya", ContextStore.ReadDocx(file));
        Assert.Null(ContextStore.ReadDocx(Path.Combine(Path.GetDirectoryName(file)!, "missing.docx")));
    }

    [Fact]
    public void TheContextFolderIsSeededWithTheStarterFilesOnce()
    {
        var home = Directory.CreateTempSubdirectory("undertone-home").FullName;
        var context = Path.Combine(home, "Context");
        var settings = new UndertoneSettings { ContextFolderPath = context };
        Assert.NotNull(AppPaths.StarterContext);
        Assert.True(AppPaths.SeedContextIfNeeded(settings));
        Assert.True(File.Exists(Path.Combine(context, "glossary-business-and-finance.md")));
        Assert.False(AppPaths.SeedContextIfNeeded(settings));

        var library = ContextStore.Load(context);
        Assert.True(library.Documents.Count >= 4);
        Assert.DoesNotContain(library.Documents, d => d.Path.EndsWith("README.md", StringComparison.Ordinal));
        Assert.True(Glossary.From(library.Documents).Entries.Count >= 50);
    }

    [Fact]
    public void MeetingsSavedOnTheMacOpenOnWindows()
    {
        var logic = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(RepoPaths.Root, "shared", "parity", "logic.json")))!;
        var record = MeetingRecord.Decode(logic["record.full"]!.ToJsonString())!;
        Assert.Equal("Bridging study plan", record.Title);
        Assert.Equal(1800, record.Duration);
        Assert.Equal(ParityCases.Segments.Select(s => s.Text), record.Segments.Select(s => s.Text));
        Assert.Equal(Speaker.Room, record.Segments[3].Speaker);
        Assert.Equal("Next spring.", Assert.Single(record.Cards).Body);
        var open = MeetingRecord.Decode(logic["record.open"]!.ToJsonString())!;
        Assert.Null(open.EndedAt);
        Assert.Null(open.NotesModel);
        Assert.Equal(MeetingMode.InPerson, open.Mode);
    }

    [Fact]
    public void MeetingFoldersAreNotReused()
    {
        var root = Directory.CreateTempSubdirectory("undertone-meetings").FullName;
        var a = MeetingStore.CreateFolder(root, ParityCases.StartedAt);
        var b = MeetingStore.CreateFolder(root, ParityCases.StartedAt);
        Assert.NotEqual(a, b);
        Assert.EndsWith(" 2", b);
    }
}
