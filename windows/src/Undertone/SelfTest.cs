using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Undertone.Core;
using Undertone.Desktop.Platform;
using Undertone.Desktop.Views;
using Undertone.Engine.AI;
using Undertone.Engine.Audio;
using Undertone.Engine.Meeting;
using Undertone.Engine.Speech;
using Undertone.Engine.Storage;

namespace Undertone.Desktop;

/// <summary>
/// Checks the built app on a real Windows machine (used by CI). The app has
/// no console, so each check writes a report file and sets the exit code.
///
///   Undertone.exe --self-test [--model ggml-tiny.en.bin] --report report.txt
///   Undertone.exe --self-test-speech speech.wav --expect "some words,other words" --model ggml-tiny.en.bin [--voice-model voices.onnx] --report report.txt
///   Undertone.exe --self-test-ai --model stories260K.gguf --report report.txt
///   Undertone.exe --self-test-ui screenshots-folder --report report.txt
/// </summary>
internal static class SelfTest
{
    public static bool Wants(string[] args) => args.Any(a => a.StartsWith("--self-test", StringComparison.Ordinal));

    public static int Run(string[] args)
    {
        var report = Arg(args, "--report") ?? Path.Combine(Path.GetTempPath(), "undertone-self-test.txt");
        var lines = new List<string> { $"Undertone {typeof(SelfTest).Assembly.GetName().Version} self-test, {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}" };
        // Keep the test's files away from the real ones.
        var home = Directory.CreateTempSubdirectory("undertone-self-test").FullName;
        Environment.SetEnvironmentVariable("UNDERTONE_HOME", home);

        var app = Program.CreateApplication(interactive: false);
        var code = 1;
        app.Startup += async (_, _) =>
        {
            try
            {
                var passed = args[0] switch
                {
                    "--self-test" => await Basics(args, lines),
                    "--self-test-speech" => await Speech(args, lines),
                    "--self-test-ai" => await BuiltInAi(args, lines),
                    "--self-test-ui" => await Screenshots(args, lines),
                    "--self-test-devices" => await Devices(args, lines),
                    _ => Fail(lines, $"Unknown self-test {args[0]}"),
                };
                code = passed ? 0 : 1;
                lines.Add(passed ? "PASSED" : "FAILED");
            }
            catch (Exception e)
            {
                lines.Add($"FAILED with an error: {e}");
            }
            File.WriteAllLines(report, lines);
            app.Shutdown(code);
        };
        app.Run();
        return code;
    }

    // The basics: files, settings, keys, shortcuts, audio devices, speech runtime, windows.

    private static async Task<bool> Basics(string[] args, List<string> lines)
    {
        var ok = true;
        void Check(bool passed, string what)
        {
            lines.Add($"{(passed ? "ok  " : "FAIL")} {what}");
            ok &= passed;
        }

        lines.Add($"Windows {Environment.OSVersion.Version}, {RuntimeInformation.ProcessArchitecture}, .NET {Environment.Version}");

        var settings = new UndertoneSettings();
        Check(AppPaths.StarterContext is not null, $"starter context shipped beside the app ({AppPaths.StarterContext})");
        Check(AppPaths.SeedContextIfNeeded(settings), "starter context copied into the context folder");
        var library = ContextStore.Load(AppPaths.ContextFolder(settings));
        var glossary = Glossary.From(library.Notes);
        Check(library.Documents.Count >= 4 && glossary.Entries.Count >= 50, $"context read: {library.Documents.Count} files, {glossary.Entries.Count} glossary words");

        var changed = settings with { UserName = "Self Test", AutoAnswer = false };
        SettingsStore.Save(changed);
        Check(SettingsStore.Load().SameAs(changed), "settings saved and read back");

        const string target = "Undertone/self-test";
        Credentials.Write(target, "sk-ant-self-test-1234");
        var read = Credentials.Read(target);
        Credentials.Delete(target);
        Check(read == "sk-ant-self-test-1234" && Credentials.Read(target) is null, "API key saved in Credential Manager, read back and removed");

        using (var hotKeys = new HotKeys())
        {
            var failed = hotKeys.Register(settings);
            lines.Add($"     default shortcuts taken by other apps: {(failed.Count == 0 ? "none" : string.Join(", ", failed))}");
            Check(hotKeys.IsFree(new Shortcut(0x7B, 1 | 2 | 4)), "a global shortcut can be registered (Ctrl+Alt+Shift+F12)");
        }

        Check(AppModel.BuiltInShipped, $"Undertone's own model server shipped beside the app ({LocalModelServer.FindExecutable()})");

        var microphones = AudioDevices.Microphones();
        lines.Add($"     microphones: {(microphones.Count == 0 ? "none (normal on a build server)" : string.Join(", ", microphones.Select(m => m.Name)))}");
        lines.Add($"     speakers for call audio: {(AudioDevices.HasSpeakers() ? "yes" : "none (normal on a build server)")}");
        var bytes = new byte[] { 0, 0, 0x80, 0x3F, 0, 0, 0x80, 0xBF };
        var mono = WasapiSource.ToMono(bytes, NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2));
        Check(mono.Length == 1 && mono[0] == 0, "stereo float audio is mixed to mono");

        if (Arg(args, "--model") is { } model)
        {
            var watch = Stopwatch.StartNew();
            await using var recognizer = WhisperRecognizer.Load(model, "en", "");
            var heard = await recognizer.RecognizeAsync(new float[16_000 * 2]);
            Check(true, $"speech model loaded and run on 2 s of quiet in {watch.Elapsed.TotalSeconds:0.0} s ({heard.Count} segments)");
            lines.Add($"     whisper.cpp runtime: {WhisperRecognizer.RuntimeInfo()?.Trim().Replace('\n', ' ')}");
        }

        var appModel = new AppModel(Application.Current.Dispatcher);
        var windows = new Window[] { new PillWindow(appModel), new LivePanelWindow(appModel), new SettingsWindow(appModel) };
        foreach (var window in windows)
        {
            window.Show();
            await Settle();
            Check(window.IsVisible && window.ActualWidth > 0, $"{window.GetType().Name} opens");
            window.Close();
        }
        return ok;
    }

    // Speech: a recording played through a real meeting session, as the call's sound.

    private static async Task<bool> Speech(string[] args, List<string> lines)
    {
        var wav = args.Length > 1 ? args[1] : throw new ArgumentException("Give a WAV file.");
        var model = Arg(args, "--model") ?? throw new ArgumentException("Give a model with --model.");
        var expect = (Arg(args, "--expect") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var settings = new UndertoneSettings { ReminderToTellPeople = false };
        var folder = MeetingStore.CreateFolder(AppPaths.MeetingsFolder(settings), DateTimeOffset.Now);
        // Played in real time, as a call would be, so the times in the transcript are real.
        var call = new WavFileSource(wav, speed: 1, trailingQuiet: 2);
        var watch = Stopwatch.StartNew();
        var recognizer = WhisperRecognizer.Load(model, "en", SpeechFilter.Prompt(settings.Company, new Glossary([])), Path.GetFileName(model));
        using var printer = Arg(args, "--voice-model") is { } voiceModel ? new SherpaVoicePrinter(voiceModel) : null;
        var voices = printer is null ? null : new CountingPrinter(printer);
        await using var session = new MeetingSession(MeetingMode.Online, folder, settings, new ContextLibrary([]), new Glossary([]),
            new LlmClient(AIProvider.Claude, null, "", null), aiEnabled: false, recognizer, new QuietSource(), call, voices: voices);
        await session.StartAsync();
        if (session.Phase != MeetingPhase.Recording) return Fail(lines, $"The session did not start: {session.Snapshot().Error}");
        await call.Completion;
        var record = await session.StopAsync();
        lines.Add($"Transcribed in {watch.Elapsed.TotalSeconds:0.0} s:");
        foreach (var segment in record.Segments) lines.Add($"  [{segment.Speaker.Label()} {segment.Start:0.0}-{segment.End:0.0}] {segment.Text}");

        var heard = SpeechFilter.Normalize(string.Join(" ", record.Segments.Select(s => s.Text)));
        var ok = record.Segments.Count > 0 && record.Segments.All(s => s.Speaker == Speaker.Them);
        foreach (var phrase in expect)
        {
            var found = heard.Contains(SpeechFilter.Normalize(phrase), StringComparison.Ordinal);
            lines.Add($"{(found ? "ok  " : "FAIL")} heard \"{phrase}\"");
            ok &= found;
        }
        var saved = File.Exists(Path.Combine(folder, MeetingStore.TranscriptFile));
        lines.Add($"{(saved ? "ok  " : "FAIL")} transcript saved");
        if (voices is not null)
        {
            // One person speaks in each recording, so every phrase keeps the plain name.
            var printed = voices.Printed > 0 && voices.Dimensions == printer!.Dimensions;
            lines.Add($"{(printed ? "ok  " : "FAIL")} voice prints made for {voices.Printed} of {voices.Asked} pieces of speech ({voices.Dimensions} numbers each)");
            var oneVoice = record.Segments.All(s => s.Voice is null);
            lines.Add($"{(oneVoice ? "ok  " : "FAIL")} one voice heard, so no speaker numbers");
            ok &= printed && oneVoice;
        }
        return ok && saved;
    }

    /// <summary>Counts the voice prints made during a meeting, to show the model really ran.</summary>
    private sealed class CountingPrinter(IVoicePrinter inner) : IVoicePrinter
    {
        public int Asked;
        public int Printed;
        public int Dimensions;

        public float[]? Print(float[] samples)
        {
            Interlocked.Increment(ref Asked);
            var print = inner.Print(samples);
            if (print is not null)
            {
                Interlocked.Increment(ref Printed);
                Dimensions = print.Length;
            }
            return print;
        }
    }

    // Undertone's own AI: the shipped llama.cpp server, run with a tiny model.

    private static async Task<bool> BuiltInAi(string[] args, List<string> lines)
    {
        var modelFile = Arg(args, "--model") ?? throw new ArgumentException("Give a model with --model.");
        if (LocalModelServer.FindExecutable() is not { } executable) return Fail(lines, "FAIL llama-server is not beside the app.");
        var tiny = BuiltInModels.Find(BuiltInModels.TestId);
        var log = Path.Combine(Path.GetTempPath(), "undertone-self-test-model.log");
        var watch = Stopwatch.StartNew();
        await using var server = new LocalModelServer(executable, modelFile, tiny, log);
        var client = new LlmClient(AIProvider.BuiltIn, null, server.BaseUrl, null, localReady: server.WaitReadyAsync);
        var request = new ChatRequest
        {
            Model = tiny.Id,
            Instructions = "Tell a story.",
            User = "Once upon a time",
            MaxTokens = 40,
        };
        string reply;
        try
        {
            reply = (await client.RunAsync(request, TimeSpan.FromMinutes(3))).VisibleText;
        }
        catch (Exception e)
        {
            lines.Add($"FAIL the model did not reply: {e.Message}");
            reply = "";
        }
        lines.Add($"     replied in {watch.Elapsed.TotalSeconds:0.0} s, including loading: \"{TextTools.Clip(reply.ReplaceLineEndings(" "), 120)}\"");
        // Which device llama.cpp used, from its own log.
        await server.DisposeAsync();
        if (File.Exists(log))
        {
            foreach (var line in File.ReadLines(log).Where(l => l.Contains("Vulkan", StringComparison.OrdinalIgnoreCase)
                         || l.Contains("using device", StringComparison.OrdinalIgnoreCase) || l.Contains("processor only", StringComparison.Ordinal)
                         || l.Contains("Ready after", StringComparison.Ordinal)).Take(12))
            {
                lines.Add("     " + line.Trim());
            }
        }
        var ok = reply.Trim().Length > 0;
        lines.Add($"{(ok ? "ok  " : "FAIL")} Undertone's own model server started and answered");

        // The reading of the company context is saved after one meeting and loaded in the next.
        var cache = Directory.CreateTempSubdirectory("undertone-self-test-cache").FullName;
        var prewarm = request with { Context = "Bob was a gut bacterium who lived in a busy town.", MaxTokens = 1 };
        string key;
        await using (var first = new LocalModelServer(executable, modelFile, tiny, Path.Combine(cache, "first.log"), cache))
        {
            key = first.KeyFor(prewarm);
            await new LlmClient(AIProvider.BuiltIn, null, first.BaseUrl, null, localReady: first.WaitReadyAsync, promptCache: first)
                .PrewarmAsync(prewarm);
        }
        var saved = File.Exists(Path.Combine(cache, key + ".bin"));
        lines.Add($"{(saved ? "ok  " : "FAIL")} the reading of the context is saved for the next meeting");
        var loaded = false;
        await using (var second = new LocalModelServer(executable, modelFile, tiny, Path.Combine(cache, "second.log"), cache))
        {
            try
            {
                await second.WaitReadyAsync();
                loaded = await second.RestoreAsync(key);
            }
            catch (Exception e)
            {
                lines.Add($"     {e.Message}");
            }
        }
        lines.Add($"{(loaded ? "ok  " : "FAIL")} the saved reading loads into a new model server");
        return ok && saved && loaded;
    }

    private sealed class QuietSource : IAudioSource
    {
        public string Name => "Quiet microphone";
        public event Action<float[], int>? Samples { add { } remove { } }
        public event Action<string>? Stopped { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }

    // Screenshots of every window with sample content, for a person to look at.

    /// <summary>
    /// Opens the real microphone and the computer's sound for a few seconds
    /// each, exactly as a meeting does, and reports how much audio arrived and
    /// how loud it was. Nothing is saved.
    /// </summary>
    private static async Task<bool> Devices(string[] args, List<string> lines)
    {
        var seconds = int.TryParse(Arg(args, "--seconds"), out var s) ? Math.Clamp(s, 1, 30) : 3;
        var settings = SettingsStore.Load();
        lines.Add($"     microphones: {string.Join(", ", AudioDevices.Microphones().Select(m => m.Name))}");
        lines.Add($"     chosen in Settings: {(string.IsNullOrEmpty(settings.MicrophoneId) ? "the default microphone" : settings.MicrophoneId)}");
        var ok = true;
        var sources = new (string Label, Func<WasapiSource> Make, bool NeedsSound)[]
        {
            ("microphone", () => WasapiSource.Microphone(settings.MicrophoneId), true),
            ("computer sound", WasapiSource.ComputerSound, false),
        };
        foreach (var (label, make, needsSound) in sources)
        {
            try
            {
                using var source = make();
                var gate = new object();
                long samples = 0;
                var rate = 0;
                float peak = 0;
                string? stopped = null;
                source.Samples += (mono, sampleRate) =>
                {
                    lock (gate)
                    {
                        samples += mono.Length;
                        rate = sampleRate;
                        foreach (var x in mono) peak = Math.Max(peak, Math.Abs(x));
                    }
                };
                source.Stopped += reason => stopped = reason;
                await Task.Run(source.Start);
                await Task.Delay(TimeSpan.FromSeconds(seconds));
                source.Stop();
                await Task.Delay(200);
                double heard;
                lock (gate) heard = rate > 0 ? samples / (double)rate : 0;
                var passed = stopped is null && (!needsSound || heard >= seconds * 0.6);
                var note = !needsSound && heard == 0 ? " (nothing was playing, so Windows sent no sound; that is normal)" : "";
                lines.Add($"{(passed ? "ok  " : "FAIL")} {label} opened: {source.Name}, {heard:0.0} s of audio in {seconds} s at {rate} Hz, loudest {peak:0.000}{note}{(stopped is null ? "" : $", stopped by itself: {stopped}")}");
                ok &= passed;
            }
            catch (Exception e)
            {
                lines.Add($"FAIL {label}: {e.Message}");
                ok = false;
            }
        }
        return ok;
    }

    private static async Task<bool> Screenshots(string[] args, List<string> lines)
    {
        var folder = args.Length > 1 ? args[1] : "screenshots";
        Directory.CreateDirectory(folder);
        var model = new AppModel(Application.Current.Dispatcher);
        var settings = model.Settings.Copy();
        settings.UserName = "Alex Morgan";
        model.ApplySettings(settings);
        AppPaths.SeedContextIfNeeded(model.Settings);
        model.ReloadContext();
        model.RefreshModelStates();
        await Task.Delay(1500);

        var pill = new PillWindow(model);
        pill.Show();
        pill.ShowSample("12:48", 0.7, 0.35);
        await Save(pill, folder, "1-pill", lines);
        pill.Close();

        var panel = new LivePanelWindow(model);
        panel.Show();
        panel.ShowSample("Recording online · 12:48", SampleCards(), SampleSegments());
        await Save(panel, folder, "2-live-panel", lines);
        panel.ShowTranscriptTab();
        await Save(panel, folder, "3-live-transcript", lines);
        panel.Close();

        var record = new MeetingRecord
        {
            Title = "Product launch plan",
            StartedAt = DateTimeOffset.Now.AddMinutes(-35),
            EndedAt = DateTimeOffset.Now,
            Mode = MeetingMode.Online,
            Segments = SampleSegments(),
            NotesModel = "claude-opus-5-5",
        };
        var notes = new NotesWindow(model, Path.GetTempPath(), record, SampleNotes);
        notes.Show();
        await Save(notes, folder, "4-notes", lines);
        notes.Close();

        var settingsWindow = new SettingsWindow(model);
        settingsWindow.Show();
        string[] tabs = ["get-started", "ai", "meetings", "context", "shortcuts"];
        for (var i = 0; i < tabs.Length; i++)
        {
            settingsWindow.SelectTab(i);
            await Save(settingsWindow, folder, $"5-settings-{i + 1}-{tabs[i]}", lines);
        }
        settingsWindow.Close();
        return true;
    }

    private static async Task Save(Window window, string folder, string name, List<string> lines)
    {
        await Settle();
        if (window.Content is not FrameworkElement content) return;
        const double scale = 2;
        var width = (int)Math.Ceiling(content.ActualWidth * scale);
        var height = (int)Math.Ceiling(content.ActualHeight * scale);
        var bitmap = new RenderTargetBitmap(width, height, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        // Draw the window's background too, as the screen would.
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(window.Background is SolidColorBrush { Color.A: > 0 } ? window.Background : new SolidColorBrush(Color.FromRgb(40, 40, 48)),
                null, new Rect(0, 0, content.ActualWidth, content.ActualHeight));
            // Map the brush to the element's own box, so its margins are kept rather than stretched away.
            var box = new Rect(0, 0, content.ActualWidth, content.ActualHeight);
            var brush = new VisualBrush(content) { Stretch = Stretch.None, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = box };
            context.DrawRectangle(brush, null, box);
        }
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var file = Path.Combine(folder, name + ".png");
        await using (var stream = File.Create(file)) encoder.Save(stream);
        lines.Add($"saved {file} ({width}x{height})");
    }

    private static async Task Settle()
    {
        for (var i = 0; i < 4; i++)
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await Task.Delay(120);
        }
    }

    private static List<LiveCard> SampleCards() =>
    [
        new()
        {
            Kind = CardKind.Answer, At = 765, Model = "claude-opus-5-5", FirstWordAfter = 0.9,
            Title = "Alex, when is the product launch planned?",
            Body = "SAY: It's planned for early March, once the pilot results are in.\n- The pilot with our first two customers ends in February\n- Priya owns the timeline; Tom has the budget\nCHECK: confirm the exact date with Priya.",
        },
        new() { Kind = CardKind.Glossary, At = 760, Title = "Proof of concept (POC)", Body = "A small trial to show something can work before committing to it." },
        new()
        {
            Kind = CardKind.Explainer, At = 742, Title = "Net revenue retention (NRR)",
            Body = "How much of last year's revenue from existing customers you still have, counting upgrades and losses.",
            Detail = "The company notes say the board reviews it every quarter.",
        },
        new() { Kind = CardKind.Answer, At = 701, Model = "claude-opus-5-5", Status = CardStatus.Streaming, Title = "You asked: What does NPS mean?", Body = "" },
        new() { Kind = CardKind.Notice, At = 0, Title = "Recording. Let everyone know you are taking notes." },
    ];

    private static List<Segment> SampleSegments() =>
    [
        new(Speaker.Them, 702, 707, "Morning all. Shall we start with the results from the pilot?") { Voice = 1 },
        new(Speaker.Me, 708, 711, "Yes, I've got the numbers up now."),
        new(Speaker.Them, 742, 748, "Good. Net revenue retention is up to 112 percent, which is the shift we hoped for.") { Voice = 2 },
        new(Speaker.Them, 760, 765, "Alex, when is the product launch planned?") { Voice = 1 },
    ];

    private const string SampleNotes = """
        # Product launch plan

        ## Summary
        The team reviewed the pilot results and agreed the **product launch** starts in early March.

        ## Decisions
        - Launch after the pilot ends in February.
        - Ask both pilot customers to act as references.

        ## Action plan
        - [ ] **Alex:** draft the launch checklist (Friday)
        - [ ] **Priya:** confirm the date with the sales team
        - [ ] **Tom:** share the budget for the launch events

        ## Open questions
        - Which regions should go first?
        """;

    private static bool Fail(List<string> lines, string message)
    {
        lines.Add(message);
        return false;
    }

    private static string? Arg(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
