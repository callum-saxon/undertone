using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using Undertone.Core;
using Undertone.Desktop.Platform;
using Undertone.Engine.AI;
using Undertone.Engine.Speech;
using Undertone.Engine.Storage;

namespace Undertone.Desktop.Views;

/// <summary>Settings, in five tabs. Every change is saved as you make it.</summary>
public partial class SettingsWindow : Window
{
    public static IReadOnlyList<string> ClaudeModels { get; } = ["claude-opus-5-5", "claude-sonnet-5-5", "claude-haiku-5-5", "claude-fable-5-2"];
    public static IReadOnlyList<string> Efforts { get; } = ["low", "medium", "high", "xhigh", "max"];

    private static readonly KeyValuePair<string, string>[] Languages =
    [
        new("en-GB", "English (UK)"), new("en-US", "English (US)"), new("en-AU", "English (Australia)"),
        new("en-IE", "English (Ireland)"), new("en-IN", "English (India)"), new("fr-FR", "French"),
        new("de-DE", "German"), new("es-ES", "Spanish"), new("it-IT", "Italian"), new("pt-BR", "Portuguese (Brazil)"),
        new("zh-CN", "Chinese (Mandarin)"), new("ja-JP", "Japanese"), new("ko-KR", "Korean"),
    ];

    private sealed record ShortcutRow(ShortcutAction Action, string Name, string Keys);

    private sealed record ContextFile(string Path, string Tokens);

    private readonly AppModel model;
    private readonly UndertoneSettings draft;
    private readonly DispatcherTimer saveSoon;
    private readonly DispatcherTimer poll;
    private ShortcutAction? recording;
    private ContextLibrary? shownLibrary;
    private bool loading = true;

    internal SettingsWindow(AppModel model)
    {
        InitializeComponent();
        this.model = model;
        draft = model.Settings.Copy();

        var microphones = new List<AudioDevices.Device> { new("", $"Default microphone ({AudioDevices.DefaultMicrophoneName() ?? "none found"})") };
        microphones.AddRange(AudioDevices.Microphones());
        MicrophoneBox.ItemsSource = microphones;
        SpeechModelBox.ItemsSource = SpeechModels.All;
        BuiltInModelBox.ItemsSource = BuiltInModels.All.Where(m => m.Id != BuiltInModels.TestId || draft.BuiltInModel == m.Id).ToList();
        LanguageBox.ItemsSource = Languages;
        DataContext = draft;

        saveSoon = new DispatcherTimer(TimeSpan.FromMilliseconds(350), DispatcherPriority.Background, (_, _) => Save(), Dispatcher);
        saveSoon.Stop();
        // Text boxes, ticks and lists all report changes through these.
        AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => Changed()));
        AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler((_, _) => Changed()));
        AddHandler(ToggleButton.UncheckedEvent, new RoutedEventHandler((_, _) => Changed()));
        AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler((_, _) => Changed()));

        // The speech model download and the context reload happen in the background.
        poll = new DispatcherTimer(TimeSpan.FromMilliseconds(300), DispatcherPriority.Background, (_, _) => RefreshStatus(), Dispatcher);
        poll.Start();

        StartWithWindowsBox.IsChecked = StartWithWindows.IsOn;
        Loaded += (_, _) => loading = false;
        RefreshAll();
    }

    public void ShowTab(string? name)
    {
        if (name == "shortcuts") Tabs.SelectedItem = ShortcutsTab;
        else if (name == "start") Tabs.SelectedItem = GetStartedTab;
    }

    internal void SelectTab(int index) => Tabs.SelectedIndex = index;

    private void Changed()
    {
        if (loading) return;
        saveSoon.Stop();
        saveSoon.Start();
        UpdateSections();
    }

    private void Save()
    {
        saveSoon.Stop();
        model.ApplySettings(draft.Copy());
        shownLibrary = null;
        RefreshAll();
    }

    private void RefreshAll()
    {
        UpdateSections();
        RefreshKeys();
        RefreshStatus();
        RefreshFolders();
        RefreshShortcuts();
    }

    private void UpdateSections()
    {
        BuiltInSection.Visibility = Shown(draft.Provider == AIProvider.BuiltIn);
        ClaudeSections.Visibility = Shown(draft.Provider == AIProvider.Claude);
        LocalSection.Visibility = Shown(draft.Provider == AIProvider.Local);
        TranscriptsBox.IsEnabled = draft.AddMeetingsToContext;
    }

    private static Visibility Shown(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;

    // Keys

    private void RefreshKeys()
    {
        KeySavedRow.Visibility = model.HasAnthropicKey ? Visibility.Visible : Visibility.Collapsed;
        KeySavedText.Text = model.AnthropicKeyFromEnvironment
            ? "Using the key in the ANTHROPIC_API_KEY environment variable."
            : $"Key saved in Windows Credential Manager, {model.AnthropicKeyHint}.";
        LocalKeyLabel.Text = model.HasLocalKey ? "API key (saved; paste a new one to replace it)" : "API key, if the server needs one";
        var shortcut = model.Settings.ShortcutFor(ShortcutAction.ToggleRecording);
        WhereText.Text = $"Undertone lives in the notification area by the clock (click ^ if you do not see it). Press {shortcut} in any app to start or stop recording.";
    }

    private void OnSaveKey(object sender, RoutedEventArgs e)
    {
        if (KeyBox.Password.Trim().Length == 0) return;
        model.SaveAnthropicKey(KeyBox.Password);
        KeyBox.Clear();
        TestResult.Text = "Saved. Press Test the connection to check it works.";
        RefreshKeys();
    }

    private void OnRemoveKey(object sender, RoutedEventArgs e)
    {
        model.SaveAnthropicKey("");
        TestResult.Text = "";
        RefreshKeys();
    }

    private void OnSaveLocalKey(object sender, RoutedEventArgs e)
    {
        model.SaveLocalKey(LocalKeyBox.Password);
        LocalKeyBox.Clear();
        RefreshKeys();
    }

    private async void OnTest(object sender, RoutedEventArgs e)
    {
        Save();
        TestButton.IsEnabled = false;
        TestResult.Text = "Testing…";
        TestResult.Text = await model.TestConnectionAsync();
        TestButton.IsEnabled = true;
    }

    private void OnOpenConsole(object sender, RoutedEventArgs e) => Open("https://console.anthropic.com/settings/keys");

    // The AI, the speech model and the context, which change in the background

    private void RefreshStatus()
    {
        var settings = model.Settings;
        var ai = model.AiModel;
        var builtIn = settings.Provider == AIProvider.BuiltIn;
        AiAbout.Text = settings.Provider switch
        {
            AIProvider.Claude => "Answers and notes are written by Claude. What it needs from the transcript and your context files is sent to Anthropic. Change this on the AI tab.",
            AIProvider.Local => "Answers and notes come from your own model server. Change this on the AI tab.",
            _ => "Answers, explanations and notes are written by Undertone's own model, on this computer: no account or key, and nothing leaves the computer. To use Claude or your own model server instead, open the AI tab.",
        };
        AiStatus.Text = settings.Provider switch
        {
            AIProvider.Claude => model.HasAnthropicKey ? "Claude API key saved." : "No Claude API key yet: add one on the AI tab.",
            AIProvider.Local => $"Server: {settings.LocalBaseUrl}",
            _ => ai.Text,
        };
        var canDownload = builtIn && AppModel.BuiltInShipped && !ai.Installed && !ai.Downloading;
        AiDownloadButton.Visibility = Shown(canDownload);
        AiProgress.Visibility = Shown(builtIn && ai.Downloading);
        AiProgress.Value = ai.Progress;
        BuiltInStatus.Text = ai.Text;
        BuiltInDownloadButton.Visibility = Shown(canDownload);
        BuiltInProgress.Visibility = Shown(ai.Downloading);
        BuiltInProgress.Value = ai.Progress;

        var speech = model.Speech;
        SpeechStatus.Text = speech.Text;
        SpeechProgress.Visibility = speech.Downloading ? Visibility.Visible : Visibility.Collapsed;
        SpeechProgress.Value = speech.Progress;
        DownloadButton.Visibility = speech.Installed || speech.Downloading ? Visibility.Collapsed : Visibility.Visible;

        var library = model.Library;
        if (ReferenceEquals(library, shownLibrary) && !model.ContextLoading) return;
        shownLibrary = model.ContextLoading ? null : library;
        ContextFiles.ItemsSource = library.Notes
            .Select(d => new ContextFile(d.Path, $"{TextTools.Length(d.Text) / 4:N0} tokens")).ToList();
        var glossary = model.Glossary.Entries.Count;
        JournalSummary.Text = model.ContextLoading
            ? ""
            : library.Journal.Count == 0
                ? "No meetings in it yet."
                : $"{library.Journal.Count} files in it so far, about {library.JournalCharacters / 4:N0} tokens. Only the parts that match a question are sent.";
        ContextSummary.Text = model.ContextLoading
            ? "Reading the files…"
            : library.Notes.Count == 0
                ? "No files yet."
                : $"{library.Notes.Count} files, about {library.EstimatedTokens:N0} tokens, {glossary} glossary words. "
                  + (new RequestFactory(model.Settings, library).SendsWholeLibrary
                      ? "All of it is sent with each question."
                      : "Too big to send whole, so the most relevant parts are sent.");
    }

    private async void OnDownload(object sender, RoutedEventArgs e)
    {
        Save();
        try
        {
            await model.EnsureSpeechModelAsync();
        }
        catch (Exception)
        {
            // The status line shows what went wrong.
        }
    }

    private async void OnDownloadAi(object sender, RoutedEventArgs e)
    {
        Save();
        try
        {
            await model.EnsureAiModelAsync();
        }
        catch (Exception)
        {
            // The status line shows what went wrong.
        }
    }

    // Folders

    private void RefreshFolders()
    {
        MeetingsFolderText.Text = AppPaths.MeetingsFolder(model.Settings);
        ContextFolderText.Text = AppPaths.ContextFolder(model.Settings);
    }

    private void OnChangeMeetingsFolder(object sender, RoutedEventArgs e)
    {
        if (PickFolder(AppPaths.MeetingsFolder(model.Settings)) is not { } folder) return;
        draft.MeetingsFolderPath = folder;
        Save();
    }

    private void OnDefaultMeetingsFolder(object sender, RoutedEventArgs e)
    {
        draft.MeetingsFolderPath = null;
        Save();
    }

    private void OnOpenMeetingsFolder(object sender, RoutedEventArgs e) => model.OpenMeetingsFolder();

    private void OnChangeContextFolder(object sender, RoutedEventArgs e)
    {
        if (PickFolder(AppPaths.ContextFolder(model.Settings)) is not { } folder) return;
        draft.ContextFolderPath = folder;
        Save();
    }

    private void OnDefaultContextFolder(object sender, RoutedEventArgs e)
    {
        draft.ContextFolderPath = null;
        Save();
    }

    private void OnOpenContextFolder(object sender, RoutedEventArgs e) => model.OpenContextFolder();

    private void OnReloadContext(object sender, RoutedEventArgs e) => model.ReloadContext();

    private void OnStarterFiles(object sender, RoutedEventArgs e)
    {
        var copied = model.RestoreStarterFiles();
        StarterResult.Text = copied > 0 ? $"Added {copied} files." : "All starter files are already there.";
    }

    private string? PickFolder(string current)
    {
        var dialog = new OpenFolderDialog { InitialDirectory = Directory.Exists(current) ? current : null };
        return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
    }

    // Shortcuts

    private void RefreshShortcuts()
    {
        ShortcutRows.ItemsSource = Enum.GetValues<ShortcutAction>().Select(a => new ShortcutRow(a, a.DisplayName(),
            recording == a ? "Press the keys…" : model.Settings.ShortcutFor(a).ToString())).ToList();
        ShortcutProblem.Text = model.FailedShortcuts.Count == 0
            ? ""
            : $"Could not use: {string.Join(", ", model.FailedShortcuts.Select(a => a.DisplayName()))}. Another app has those keys; pick others.";
    }

    private void OnRecordShortcut(object sender, RoutedEventArgs e)
    {
        recording = (ShortcutAction)((FrameworkElement)sender).Tag;
        model.PauseShortcuts();
        RefreshShortcuts();
    }

    private void OnResetShortcut(object sender, RoutedEventArgs e)
    {
        draft.SetShortcut(null, (ShortcutAction)((FrameworkElement)sender).Tag);
        recording = null;
        Save();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (recording is not { } action) return;
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            recording = null;
            model.ResumeShortcuts();
            RefreshShortcuts();
            return;
        }
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
        var modifiers = Keyboard.Modifiers;
        if (Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin)) modifiers |= ModifierKeys.Windows;
        if ((modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) == 0) return;
        // WPF's modifier values are the same as Windows' MOD_ALT, MOD_CONTROL, MOD_SHIFT and MOD_WIN.
        var shortcut = new Shortcut((uint)KeyInterop.VirtualKeyFromKey(key), (uint)modifiers);
        draft.SetShortcut(shortcut, action);
        recording = null;
        Save();
    }

    // Start with Windows

    private void OnStartWithWindows(object sender, RoutedEventArgs e)
    {
        if (loading) return;
        try
        {
            StartWithWindows.Set(StartWithWindowsBox.IsChecked == true);
        }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, "Undertone");
        }
    }

    private static void Open(string target) => Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });

    protected override void OnClosed(EventArgs e)
    {
        if (saveSoon.IsEnabled) Save();
        poll.Stop();
        if (recording is not null) model.ResumeShortcuts();
        base.OnClosed(e);
    }
}
