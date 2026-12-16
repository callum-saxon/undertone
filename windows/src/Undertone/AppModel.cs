using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Undertone.Core;
using Undertone.Desktop.Platform;
using Undertone.Desktop.Views;
using Undertone.Engine.AI;
using Undertone.Engine.Meeting;
using Undertone.Engine.Speech;
using Undertone.Engine.Storage;

namespace Undertone.Desktop;

/// <summary>A downloaded model's state, for Settings, the tray and the pill.</summary>
internal sealed record DownloadState(string Text, bool Installed, bool Downloading, double Progress);

/// <summary>
/// The app's state: settings, keys, company context, the meeting being
/// recorded, and the windows. The same jobs as the Mac app's AppModel.
/// Everything here runs on the UI thread.
/// </summary>
internal sealed class AppModel
{
    private readonly Dispatcher ui;
    private HotKeys? hotKeys;
    private Tray? tray;
    private PillWindow? pill;
    private LivePanelWindow? panel;
    private SettingsWindow? settingsWindow;
    private string? anthropicKey;
    private string? localKey;
    private Task<string>? download;
    private Task<string>? aiDownload;
    private Task<string>? voiceDownload;
    private LocalModelServer? modelServer;
    private SherpaVoicePrinter? voicePrinter;
    private DispatcherTimer? idleCheck;
    private long lastAiUse = Environment.TickCount64;
    private int aiWork;
    private bool stopping;

    /// <summary>Undertone's own model is closed after this long unused, to give its memory back.</summary>
    private static readonly TimeSpan ModelIdleTime = TimeSpan.FromMinutes(15);

    public AppModel(Dispatcher ui)
    {
        this.ui = ui;
        Settings = SettingsStore.Load();
    }

    public UndertoneSettings Settings { get; private set; }
    public ContextLibrary Library { get; private set; } = new([]);
    public Glossary Glossary { get; private set; } = new([]);
    public bool ContextLoading { get; private set; }
    public MeetingSession? Session { get; private set; }
    public List<ShortcutAction> FailedShortcuts { get; private set; } = [];
    public List<SavedMeeting> RecentMeetings { get; private set; } = [];
    public DownloadState Speech { get; private set; } = new("Checking…", false, false, 0);
    public DownloadState AiModel { get; private set; } = new("Checking…", false, false, 0);

    public bool HasAnthropicKey => !string.IsNullOrEmpty(anthropicKey);
    public bool AnthropicKeyFromEnvironment { get; private set; }
    public string AnthropicKeyHint => anthropicKey is { Length: > 8 } key ? $"ending {key[^4..]}" : "";
    public bool HasLocalKey => !string.IsNullOrEmpty(localKey);

    /// <summary>True when the model server comes with this copy of the app (it is missing only from a broken copy).</summary>
    public static bool BuiltInShipped => LocalModelServer.FindExecutable() is not null;

    /// <summary>True when the chosen AI can be used: Undertone's own model once downloaded, Claude with a key, your own server always.</summary>
    public bool AiReady => Settings.Provider switch
    {
        AIProvider.Claude => HasAnthropicKey,
        AIProvider.Local => true,
        _ => BuiltInShipped && AiModel.Installed,
    };

    /// <summary>Why the AI cannot write notes yet, and what to do.</summary>
    public string AiNotReadyMessage => Settings.Provider switch
    {
        AIProvider.Claude => MeetingNotes.NoKey,
        _ when !BuiltInShipped => "Undertone's own AI is missing from this copy of the app. Download Undertone again, or choose Claude or your own model server in Settings, under AI. The transcript is saved.",
        _ when AiModel.Downloading => $"Undertone's AI model is still downloading ({AiModel.Progress * 100:0}%). The transcript is saved: press Write again when it has finished.",
        _ => "Undertone's AI model is not downloaded yet. Download it in Settings, under Get started, then press Write again. The transcript is saved.",
    };

    /// <summary>Shown in the live panel when a meeting starts without the AI.</summary>
    private string AiOffNotice => Settings.Provider switch
    {
        AIProvider.Claude => "No Claude API key yet, so the transcript is recorded but there are no live answers. Add a key in Settings, under AI, or choose Undertone's own model there.",
        _ when AiModel.Downloading => $"Undertone's AI model is still downloading ({AiModel.Progress * 100:0}%), so this meeting is recorded without live answers. The notes can be written when it has finished.",
        _ => "Undertone's AI model is not ready, so the transcript is recorded without live answers. See Settings, under Get started.",
    };

    public bool IsRecording => Session?.IsActive == true;

    // Launch

    public void Launch(bool background)
    {
        LoadKeys();
        var firstRun = !File.Exists(AppPaths.SettingsFile);
        if (!firstRun && Settings.Provider == AIProvider.Claude && !HasAnthropicKey)
        {
            // Claude used to be the only choice. Without a key it cannot work, and Undertone's own model can.
            Log.Write("No Claude API key, so Undertone's own model is used instead.");
            ApplySettings(Settings.Copy() with { Provider = AIProvider.BuiltIn });
        }
        AppPaths.SeedContextIfNeeded(Settings);
        ReloadContext();
        hotKeys = new HotKeys();
        hotKeys.Pressed += Perform;
        RegisterShortcuts();
        tray = new Tray(this);
        RefreshRecentMeetings();
        RefreshModelStates();
        // Get the models now, so the first meeting starts at once.
        _ = PrepareModelsAsync();
        idleCheck = new DispatcherTimer(TimeSpan.FromMinutes(1), DispatcherPriority.Background, (_, _) => CloseIdleModel(), ui);
        idleCheck.Start();

        if (firstRun)
        {
            SettingsStore.Save(Settings);
            ShowSettings("start");
        }
        else if (!background)
        {
            tray.ShowHint($"Undertone is running. Press {Settings.ShortcutFor(ShortcutAction.ToggleRecording)} to start recording.");
        }
    }

    // Keys

    private void LoadKeys()
    {
        anthropicKey = Credentials.Read(Credentials.AnthropicKey);
        AnthropicKeyFromEnvironment = false;
        if (string.IsNullOrEmpty(anthropicKey) && Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") is { Length: > 0 } fromEnvironment)
        {
            anthropicKey = fromEnvironment;
            AnthropicKeyFromEnvironment = true;
        }
        localKey = Credentials.Read(Credentials.LocalKey);
    }

    public void SaveAnthropicKey(string key)
    {
        Credentials.Write(Credentials.AnthropicKey, key.Trim());
        LoadKeys();
    }

    public void SaveLocalKey(string key)
    {
        Credentials.Write(Credentials.LocalKey, key.Trim());
        LoadKeys();
    }

    /// <summary>A client for the chosen AI. For Undertone's own model, the model is loaded the first time it is asked something.</summary>
    public LlmClient MakeClient()
    {
        if (Settings.Provider != AIProvider.BuiltIn) return new(Settings.Provider, anthropicKey, Settings.LocalBaseUrl, localKey);
        if (ModelServer() is not { } server)
        {
            var reason = AiNotReadyMessage;
            return new(AIProvider.BuiltIn, null, "http://127.0.0.1/v1", null, localReady: _ => Task.FromException(new LocalModelException(reason)));
        }
        return new(AIProvider.BuiltIn, null, server.BaseUrl, null, localReady: cancellationToken =>
        {
            Interlocked.Exchange(ref lastAiUse, Environment.TickCount64);
            return server.WaitReadyAsync(cancellationToken);
        }, promptCache: server);
    }

    /// <summary>The model's name as people know it, for status lines.</summary>
    public string ModelName(Route route) =>
        Settings.Provider == AIProvider.BuiltIn ? BuiltInModels.Find(Settings.BuiltInModel).Name : Settings.ModelFor(route);

    /// <summary>Keeps Undertone's own model loaded while notes are written (it is otherwise closed when unused).</summary>
    public IDisposable HoldAi()
    {
        Interlocked.Increment(ref aiWork);
        return new Release(() =>
        {
            Interlocked.Exchange(ref lastAiUse, Environment.TickCount64);
            Interlocked.Decrement(ref aiWork);
        });
    }

    private sealed class Release(Action action) : IDisposable
    {
        private Action? action = action;

        public void Dispose() => Interlocked.Exchange(ref action, null)?.Invoke();
    }

    // Settings

    public void ApplySettings(UndertoneSettings updated)
    {
        var old = Settings;
        if (updated.SameAs(old)) return;
        Settings = updated;
        try
        {
            SettingsStore.Save(updated);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write($"Could not save settings: {e.Message}");
        }
        if (Enum.GetValues<ShortcutAction>().Any(a => old.ShortcutFor(a) != updated.ShortcutFor(a))) RegisterShortcuts();
        if (old.ContextFolderPath != updated.ContextFolderPath) ReloadContext();
        if (old.MeetingsFolderPath != updated.MeetingsFolderPath) RefreshRecentMeetings();
        if (old.HideFromScreenSharing != updated.HideFromScreenSharing)
        {
            pill?.ApplyScreenSharingSetting();
            panel?.ApplyScreenSharingSetting();
        }
        if (old.SpeechModel != updated.SpeechModel) RefreshSpeechState();
        if (old.Provider != updated.Provider || old.BuiltInModel != updated.BuiltInModel)
        {
            RefreshAiModelState();
            if (Session is null && (updated.Provider != AIProvider.BuiltIn || old.BuiltInModel != updated.BuiltInModel)) CloseModelServer();
        }
        if (updated.SeparateVoices && !old.SeparateVoices && !VoiceModels.IsInstalled()) _ = EnsureVoiceModelQuietlyAsync();
        PrepareContextSoon();
        pill?.UpdateTips();
        tray?.Refresh();
    }

    public void RegisterShortcuts()
    {
        if (hotKeys is null) return;
        FailedShortcuts = hotKeys.Register(Settings);
        if (FailedShortcuts.Count > 0) Log.Write($"Shortcuts in use by another app: {string.Join(", ", FailedShortcuts)}");
    }

    /// <summary>While a new shortcut is being recorded, the old ones must not fire.</summary>
    public void PauseShortcuts() => hotKeys?.UnregisterAll();

    public void ResumeShortcuts() => RegisterShortcuts();

    // Context

    public void ReloadContext()
    {
        var folder = AppPaths.ContextFolder(Settings);
        ContextLoading = true;
        Task.Run(() =>
        {
            var library = ContextStore.Load(folder);
            var glossary = Glossary.From(library.Notes);
            ui.BeginInvoke(() =>
            {
                Library = library;
                Glossary = glossary;
                ContextLoading = false;
                PrepareContextSoon();
            });
        });
    }

    public int RestoreStarterFiles()
    {
        var copied = AppPaths.CopyStarterFiles(AppPaths.ContextFolder(Settings));
        ReloadContext();
        return copied;
    }

    // Speech model

    private void RefreshSpeechState()
    {
        if (download is { IsCompleted: false }) return;
        var model = SpeechModels.Find(Settings.SpeechModel);
        Speech = SpeechModels.IsInstalled(model)
            ? new DownloadState($"{model.Name} is ready ({model.SizeText}).", true, false, 1)
            : new DownloadState($"{model.Name} is not downloaded yet ({model.SizeText}).", false, false, 0);
    }

    /// <summary>Downloads the chosen speech model if needed; returns its path.</summary>
    public Task<string> EnsureSpeechModelAsync()
    {
        var model = SpeechModels.Find(Settings.SpeechModel);
        if (SpeechModels.IsInstalled(model)) return Task.FromResult(SpeechModels.PathFor(model));
        if (download is { IsCompleted: false }) return download;
        Speech = new DownloadState($"Downloading {model.Name} ({model.SizeText})…", false, true, 0);
        var progress = new Progress<double>(fraction =>
        {
            Speech = new DownloadState($"Downloading {model.Name}: {fraction * 100:0}% of {model.SizeText}", false, true, fraction);
            pill?.ShowPreparingIfIdle($"Downloading the speech model {fraction * 100:0}%");
        });
        download = Download();
        return download;

        async Task<string> Download()
        {
            try
            {
                var path = await SpeechModels.DownloadAsync(model, progress);
                Speech = new DownloadState($"{model.Name} is ready ({model.SizeText}).", true, false, 1);
                return path;
            }
            catch (Exception e)
            {
                Log.Write($"Speech model download failed: {e.Message}");
                Speech = new DownloadState(e.Message, false, false, 0);
                throw;
            }
        }
    }

    /// <summary>The speech model first (every meeting needs it), then the voice model, then Undertone's AI model.</summary>
    private async Task PrepareModelsAsync()
    {
        try
        {
            if (!SpeechModels.IsInstalled(SpeechModels.Find(Settings.SpeechModel))) await EnsureSpeechModelAsync();
        }
        catch (Exception)
        {
            // Shown in Settings; tried again when a meeting starts.
        }
        if (Settings.SeparateVoices && !VoiceModels.IsInstalled()) await EnsureVoiceModelQuietlyAsync();
        // The standard model downloads by itself; the large one (18 GB) only when asked for in Settings.
        if (Settings.Provider == AIProvider.BuiltIn && Settings.BuiltInModel == BuiltInModels.DefaultId && BuiltInShipped && !AiModel.Installed)
        {
            await EnsureAiModelQuietlyAsync();
        }
        modelsPrepared = true;
        await PrepareContextAsync();
    }

    private bool modelsPrepared;
    private int preparingContext;
    private DispatcherTimer? prepareTimer;

    /// <summary>Prepares the context half a minute after the last change, so edits in progress do not each start a reading.</summary>
    private void PrepareContextSoon()
    {
        if (!modelsPrepared) return;
        prepareTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(30), DispatcherPriority.Background, (_, _) =>
        {
            prepareTimer!.Stop();
            _ = PrepareContextAsync();
        }, ui);
        prepareTimer.Stop();
        prepareTimer.Start();
    }

    /// <summary>
    /// Reads the company context into Undertone's own model ahead of time and
    /// saves that reading, so the next meeting starts from it in seconds. Runs
    /// once each time the context or the model changes: on a laptop without a
    /// strong graphics card the reading takes minutes, which would otherwise
    /// delay the first answers of the meeting.
    /// </summary>
    private async Task PrepareContextAsync()
    {
        if (Settings.Provider != AIProvider.BuiltIn || Session is not null || ContextLoading) return;
        if (new RequestFactory(Settings, Library).AnswerPrewarm() is not { } request) return;
        if (ModelServer() is not { } server || server.HasSaved(server.KeyFor(request))) return;
        if (Interlocked.Exchange(ref preparingContext, 1) == 1) return;
        try
        {
            Log.Write("Reading the company context into Undertone's AI model, ready for the next meeting.");
            using (HoldAi())
            {
                await MakeClient().PrewarmAsync(request);
            }
            // The reading is saved, so give the model's memory (about 5 GB) back until it is needed.
            if (Session is null && Volatile.Read(ref aiWork) == 0) CloseModelServer();
        }
        finally
        {
            Volatile.Write(ref preparingContext, 0);
        }
    }

    // Undertone's own AI model

    /// <summary>Looks at which models are on disk, for Settings and the tray.</summary>
    internal void RefreshModelStates()
    {
        RefreshSpeechState();
        RefreshAiModelState();
    }

    private void RefreshAiModelState()
    {
        if (aiDownload is { IsCompleted: false }) return;
        var model = BuiltInModels.Find(Settings.BuiltInModel);
        AiModel = !BuiltInShipped
            ? new DownloadState("The model server is missing from this copy of Undertone.", false, false, 0)
            : BuiltInModels.IsInstalled(model)
                ? new DownloadState($"{model.Name} is ready ({model.SizeText}). It runs on this computer.", true, false, 1)
                : new DownloadState($"{model.Name} is not downloaded yet ({model.SizeText}).", false, false, 0);
    }

    /// <summary>Downloads the chosen model for Undertone's own AI if needed; returns its path.</summary>
    public Task<string> EnsureAiModelAsync()
    {
        var model = BuiltInModels.Find(Settings.BuiltInModel);
        if (BuiltInModels.IsInstalled(model)) return Task.FromResult(BuiltInModels.PathFor(model));
        if (aiDownload is { IsCompleted: false }) return aiDownload;
        AiModel = new DownloadState($"Downloading {model.Name} ({model.SizeText})…", false, true, 0);
        var progress = new Progress<double>(fraction =>
            AiModel = new DownloadState($"Downloading {model.Name}: {fraction * 100:0}% of {model.SizeText}", false, true, fraction));
        aiDownload = Download();
        return aiDownload;

        async Task<string> Download()
        {
            try
            {
                var path = await BuiltInModels.DownloadAsync(model, progress);
                aiDownload = null;
                RefreshAiModelState();
                tray?.Refresh();
                PrepareContextSoon();
                return path;
            }
            catch (Exception e)
            {
                Log.Write($"AI model download failed: {e.Message}");
                AiModel = new DownloadState(e.Message, false, false, 0);
                throw;
            }
        }
    }

    private async Task EnsureAiModelQuietlyAsync()
    {
        try
        {
            await EnsureAiModelAsync();
        }
        catch (Exception)
        {
            // Shown in Settings, with a button to try again.
        }
    }

    /// <summary>The server for the chosen model, made when first needed. Null until the model is downloaded.</summary>
    private LocalModelServer? ModelServer()
    {
        var chosen = BuiltInModels.Find(Settings.BuiltInModel);
        if (modelServer is { } current && current.ModelId == chosen.Id) return current;
        if (!BuiltInModels.IsInstalled(chosen) || LocalModelServer.FindExecutable() is not { } executable) return null;
        CloseModelServer();
        modelServer = new LocalModelServer(executable, BuiltInModels.PathFor(chosen), chosen);
        return modelServer;
    }

    /// <summary>Starts loading Undertone's own model now, so the first answer of a meeting does not wait for it.</summary>
    private void LoadModelEarly()
    {
        if (Settings.Provider != AIProvider.BuiltIn || ModelServer() is not { } server) return;
        Interlocked.Exchange(ref lastAiUse, Environment.TickCount64);
        server.WaitReadyAsync().ContinueWith(t => Log.Write($"Undertone's AI model did not load: {t.Exception?.InnerException?.Message}"),
            TaskContinuationOptions.OnlyOnFaulted);
    }

    private void CloseModelServer()
    {
        if (modelServer is not { } server) return;
        modelServer = null;
        _ = Task.Run(async () => await server.DisposeAsync());
    }

    /// <summary>Closes Undertone's own model when no meeting or notes have used it for a while: it holds about 5 GB of memory.</summary>
    private void CloseIdleModel()
    {
        if (modelServer is not { IsRunning: true } || Session is not null || Volatile.Read(ref aiWork) > 0) return;
        if (Environment.TickCount64 - Interlocked.Read(ref lastAiUse) < ModelIdleTime.TotalMilliseconds) return;
        Log.Write($"Closing Undertone's AI model after {ModelIdleTime.TotalMinutes:0} minutes unused, to free memory.");
        CloseModelServer();
    }

    // Telling voices apart

    private async Task<string?> EnsureVoiceModelQuietlyAsync()
    {
        if (VoiceModels.IsInstalled()) return VoiceModels.PathFor();
        voiceDownload ??= VoiceModels.DownloadAsync();
        try
        {
            return await voiceDownload;
        }
        catch (Exception e)
        {
            Log.Write($"Voice model download failed: {e.Message}");
            voiceDownload = null;
            return null;
        }
    }

    /// <summary>The voice model, loaded once. Null when voices are not to be told apart, or the model cannot run here.</summary>
    private async Task<IVoicePrinter?> VoicePrinterAsync()
    {
        if (!Settings.SeparateVoices) return null;
        if (voicePrinter is not null) return voicePrinter;
        if (await EnsureVoiceModelQuietlyAsync() is not { } path) return null;
        try
        {
            voicePrinter ??= await Task.Run(() => new SherpaVoicePrinter(path));
        }
        catch (Exception e)
        {
            Log.Write($"Voices cannot be told apart on this computer: {e.Message}");
        }
        return voicePrinter;
    }

    // Meetings

    public void Perform(ShortcutAction action)
    {
        switch (action)
        {
            case ShortcutAction.ToggleRecording:
                if (IsRecording) _ = StopMeetingAsync();
                else _ = StartMeetingAsync(Settings.LastMode);
                break;
            case ShortcutAction.AnswerNow:
                if (Session is not { IsActive: true } session)
                {
                    WindowEffects.Beep();
                    return;
                }
                // Shown without taking the keyboard from the meeting app.
                ShowPanel(activate: false);
                session.AnswerNow();
                break;
            case ShortcutAction.TogglePanel:
                if (Session is null)
                {
                    WindowEffects.Beep();
                    return;
                }
                if (panel is { IsVisible: true }) panel.Hide();
                else ShowPanel(activate: false);
                break;
        }
    }

    public async Task StartMeetingAsync(MeetingMode mode)
    {
        if (Session is not null || stopping) return;
        if (Settings.LastMode != mode) ApplySettings(Settings.Copy() with { LastMode = mode });

        pill ??= new PillWindow(this);
        pill.ShowPreparing("Getting ready…");

        string folder;
        MeetingSession session;
        try
        {
            var modelPath = await EnsureSpeechModelAsync();
            pill.ShowPreparing("Starting…");
            LoadModelEarly();
            if (Settings.Provider == AIProvider.BuiltIn && !AiModel.Installed && Settings.BuiltInModel == BuiltInModels.DefaultId && BuiltInShipped)
            {
                _ = EnsureAiModelQuietlyAsync();
            }
            var voices = await VoicePrinterAsync();
            folder = MeetingStore.CreateFolder(AppPaths.MeetingsFolder(Settings), DateTimeOffset.Now);
            var speechModel = SpeechModels.Find(Settings.SpeechModel);
            var prompt = SpeechFilter.Prompt(Settings.Company, Glossary);
            var language = SpeechFilter.Language(speechModel, Settings.LocaleIdentifier);
            var recognizer = await Task.Run(() => WhisperRecognizer.Load(modelPath, language, prompt, speechModel.Name));
            var microphone = WasapiSource.Microphone(Settings.MicrophoneId);
            var callAudio = mode == MeetingMode.Online ? WasapiSource.ComputerSound() : null;
            session = new MeetingSession(mode, folder, Settings.Copy(), Library, Glossary, MakeClient(), AiReady,
                recognizer, microphone, callAudio, voices: voices, aiOffNotice: AiOffNotice);
        }
        catch (Exception e)
        {
            pill.Detach();
            Log.Write($"Could not start: {e}");
            ShowAlert("The recording could not start", e.Message);
            return;
        }

        Session = session;
        pill.Attach(session);
        if (Settings.OpenPanelOnStart) ShowPanel(activate: false);
        tray?.Refresh();

        await session.StartAsync();
        if (session.Phase == MeetingPhase.Failed)
        {
            var message = session.Snapshot().Error ?? "Something went wrong.";
            CloseMeetingWindows();
            Session = null;
            await session.DisposeAsync();
            TryDelete(folder);
            tray?.Refresh();
            ShowAlert("The recording could not start", message);
        }
    }

    /// <summary>Stops recording, then writes the notes and action plan.</summary>
    public async Task StopMeetingAsync()
    {
        if (Session is not { IsActive: true } session || stopping) return;
        stopping = true;
        tray?.Refresh();
        try
        {
            var record = await session.StopAsync();
            CloseMeetingWindows();
            Session = null;
            await session.DisposeAsync();
            RefreshRecentMeetings();
            var notes = new NotesWindow(this, session.Folder, record, null);
            notes.Show();
            notes.Activate();
            notes.Generate();
        }
        finally
        {
            stopping = false;
            tray?.Refresh();
        }
    }

    public void OpenMeeting(SavedMeeting meeting)
    {
        if (MeetingStore.Load(meeting.Folder) is not { } record)
        {
            OpenFolder(meeting.Folder);
            return;
        }
        var saved = MeetingStore.Notes(meeting.Folder);
        var window = new NotesWindow(this, meeting.Folder, record, saved);
        window.Show();
        window.Activate();
        if (saved is null) window.Generate();
    }

    public void RefreshRecentMeetings()
    {
        var root = AppPaths.MeetingsFolder(Settings);
        Task.Run(() =>
        {
            var found = MeetingStore.Recent(root);
            ui.BeginInvoke(() =>
            {
                RecentMeetings = found;
                tray?.Refresh();
            });
        });
    }

    public string StatusText
    {
        get
        {
            if (stopping) return "Finishing the transcript…";
            if (Session is not { } session)
            {
                if (Speech.Downloading) return Speech.Text;
                return AiModel.Downloading ? AiModel.Text : "Ready";
            }
            var snapshot = session.Snapshot();
            return snapshot.Phase switch
            {
                MeetingPhase.Starting => "Starting the speech model…",
                MeetingPhase.Recording => $"Recording {session.Mode.DisplayName().ToLowerInvariant()} · {TranscriptFormatter.Clock(snapshot.Elapsed)}",
                MeetingPhase.Stopping => "Finishing the transcript…",
                _ => "Ready",
            };
        }
    }

    // Windows

    public void ShowPanel(bool activate = true)
    {
        if (Session is not { } session) return;
        if (panel is null)
        {
            panel = new LivePanelWindow(this);
        }
        panel.Attach(session);
        panel.ShowActivated = activate;
        panel.Show();
        if (activate) panel.Activate();
    }

    private void CloseMeetingWindows()
    {
        pill?.Detach();
        panel?.Detach();
    }

    public void ShowSettings(string? tab = null)
    {
        if (settingsWindow is null)
        {
            settingsWindow = new SettingsWindow(this);
            settingsWindow.Closed += (_, _) => settingsWindow = null;
        }
        settingsWindow.ShowTab(tab);
        settingsWindow.Show();
        if (settingsWindow.WindowState == WindowState.Minimized) settingsWindow.WindowState = WindowState.Normal;
        settingsWindow.Activate();
    }

    public void OpenMeetingsFolder()
    {
        var folder = AppPaths.MeetingsFolder(Settings);
        Directory.CreateDirectory(folder);
        OpenFolder(folder);
    }

    public void OpenContextFolder()
    {
        var folder = AppPaths.ContextFolder(Settings);
        Directory.CreateDirectory(folder);
        OpenFolder(folder);
    }

    public static void OpenFolder(string folder) => Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });

    public async Task<string> TestConnectionAsync()
    {
        if (!AiReady) return Settings.Provider == AIProvider.Claude ? "Add a Claude API key first." : AiModel.Text;
        var request = new ChatRequest
        {
            Model = Settings.ModelFor(Route.Answer),
            Instructions = "You are checking that a connection works.",
            User = "Reply with the single word OK.",
            MaxTokens = 1_000,
            Effort = Settings.Provider == AIProvider.Claude ? "low" : null,
            FastMode = Settings.Provider == AIProvider.Claude && Settings.FastAnswers,
        };
        var started = Stopwatch.StartNew();
        try
        {
            // Undertone's own model may need loading first, which takes longer the first time.
            var builtIn = Settings.Provider == AIProvider.BuiltIn;
            var loaded = modelServer is { IsRunning: true };
            var reply = await MakeClient().RunAsync(request, TimeSpan.FromSeconds(builtIn ? 300 : 30));
            var fast = request.FastMode && FeatureBlocks.Shared.IsBlocked("fast")
                ? " Fast mode is not available on this account, so normal speed is used."
                : "";
            var name = builtIn ? BuiltInModels.Find(Settings.BuiltInModel).Name : request.Model;
            var loading = builtIn && !loaded ? ", including loading it" : "";
            return $"Working: {name} replied \"{TextTools.Clip(reply.VisibleText, 40)}\" in {started.Elapsed.TotalSeconds:0.0} s{loading}.{fast}";
        }
        catch (Exception e)
        {
            return e.Message;
        }
    }

    public void ShowAlert(string title, string message)
    {
        Log.Write($"{title}: {message}");
        MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private static void TryDelete(string folder)
    {
        try
        {
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
        catch (Exception)
        {
            // An empty folder left behind does no harm.
        }
    }

    public async Task QuitAsync()
    {
        if (IsRecording)
        {
            var answer = MessageBox.Show("A meeting is being recorded. Stop it and save the transcript first?", "Quit Undertone",
                MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Cancel) return;
            if (answer == MessageBoxResult.Yes && Session is { } session)
            {
                await session.StopAsync();
                await session.DisposeAsync();
            }
        }
        hotKeys?.Dispose();
        tray?.Dispose();
        idleCheck?.Stop();
        prepareTimer?.Stop();
        if (modelServer is { } server)
        {
            modelServer = null;
            await server.DisposeAsync();
        }
        voicePrinter?.Dispose();
        Application.Current.Shutdown();
    }
}
