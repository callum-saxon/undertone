using System.Text.Json.Serialization;

namespace Undertone.Core;

/// <summary>Which AI does the thinking.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AIProvider>))]
public enum AIProvider
{
    /// <summary>
    /// Undertone's own model, run on this computer by the app (llama.cpp).
    /// Needs no account or key, and nothing leaves the computer.
    /// </summary>
    [JsonStringEnumMemberName("builtIn")] BuiltIn,
    /// <summary>Claude, through the Anthropic API (needs an API key).</summary>
    [JsonStringEnumMemberName("claude")] Claude,
    /// <summary>
    /// Any server that speaks the OpenAI chat format: Ollama, LM Studio,
    /// llama.cpp, vLLM, or a model running on another machine on your network.
    /// </summary>
    [JsonStringEnumMemberName("local")] Local,
}

/// <summary>How a meeting is recorded.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MeetingMode>))]
public enum MeetingMode
{
    /// <summary>Your microphone plus the computer's sound (Zoom, Teams, Meet, a browser call).</summary>
    [JsonStringEnumMemberName("online")] Online,
    /// <summary>Your microphone only, hearing everyone in the room.</summary>
    [JsonStringEnumMemberName("inPerson")] InPerson,
}

/// <summary>The three things you can do from anywhere with a shortcut.</summary>
public enum ShortcutAction
{
    ToggleRecording,
    AnswerNow,
    TogglePanel,
}

public static class EnumText
{
    public static string DisplayName(this AIProvider provider) => provider switch
    {
        AIProvider.BuiltIn => "Undertone's own model, on this computer",
        AIProvider.Claude => "Claude (Anthropic API)",
        _ => "Your own model server (Ollama, LM Studio, vLLM…)",
    };

    public static string RawValue(this AIProvider provider) => provider switch
    {
        AIProvider.BuiltIn => "builtIn",
        AIProvider.Claude => "claude",
        _ => "local",
    };

    /// <summary>True for the two kinds that run a model you host (built in, or your own server).</summary>
    public static bool IsLocal(this AIProvider provider) => provider != AIProvider.Claude;

    public static string DisplayName(this MeetingMode mode) => mode switch
    {
        MeetingMode.Online => "Online meeting",
        _ => "In person",
    };

    public static string RawValue(this MeetingMode mode) => mode == MeetingMode.Online ? "online" : "inPerson";

    /// <summary>The speaker label for the microphone channel.</summary>
    public static Speaker MicrophoneSpeaker(this MeetingMode mode) => mode == MeetingMode.Online ? Speaker.Me : Speaker.Room;

    public static string RawValue(this ShortcutAction action) => action switch
    {
        ShortcutAction.ToggleRecording => "toggleRecording",
        ShortcutAction.AnswerNow => "answerNow",
        _ => "togglePanel",
    };

    public static string DisplayName(this ShortcutAction action) => action switch
    {
        ShortcutAction.ToggleRecording => "Start or stop recording",
        ShortcutAction.AnswerNow => "Answer the last question now",
        _ => "Show or hide the live panel",
    };

    /// <summary>
    /// Ctrl+Alt with R, A and H, the same letters as the Mac app (Control-Option).
    /// Few apps use Ctrl+Alt with these letters, so they rarely clash.
    /// </summary>
    public static Shortcut DefaultShortcut(this ShortcutAction action) => action switch
    {
        ShortcutAction.ToggleRecording => new Shortcut(0x52, Shortcut.Control | Shortcut.Alt), // R
        ShortcutAction.AnswerNow => new Shortcut(0x41, Shortcut.Control | Shortcut.Alt),       // A
        _ => new Shortcut(0x48, Shortcut.Control | Shortcut.Alt),                              // H
    };
}

/// <summary>
/// A keyboard shortcut, stored as a Windows virtual-key code plus the
/// modifier flags that RegisterHotKey takes.
/// </summary>
public sealed record Shortcut(
    [property: JsonPropertyName("keyCode")] uint KeyCode,
    [property: JsonPropertyName("modifiers")] uint Modifiers)
{
    public const uint Alt = 0x1;
    public const uint Control = 0x2;
    public const uint Shift = 0x4;
    public const uint Windows = 0x8;

    /// <summary>"Ctrl+Alt+R".</summary>
    public override string ToString()
    {
        var parts = new List<string>();
        if ((Modifiers & Control) != 0) parts.Add("Ctrl");
        if ((Modifiers & Alt) != 0) parts.Add("Alt");
        if ((Modifiers & Shift) != 0) parts.Add("Shift");
        if ((Modifiers & Windows) != 0) parts.Add("Win");
        parts.Add(KeyName(KeyCode));
        return string.Join("+", parts);
    }

    public static string KeyName(uint key) => key switch
    {
        >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A => ((char)key).ToString(),
        >= 0x70 and <= 0x87 => $"F{key - 0x6F}",
        0x20 => "Space",
        0x0D => "Enter",
        0xBA => ";",
        0xBB => "=",
        0xBC => ",",
        0xBD => "-",
        0xBE => ".",
        0xBF => "/",
        0xC0 => "`",
        0xDB => "[",
        0xDC => "\\",
        0xDD => "]",
        0xDE => "'",
        _ => $"Key {key}",
    };
}

/// <summary>
/// Everything you can change in Settings. Stored as JSON. Missing keys fall
/// back to their defaults, so new settings never break an older file.
/// </summary>
public sealed record UndertoneSettings
{
    // About you (used in every prompt)
    [JsonPropertyName("userName")] public string UserName { get; set; } = "";
    [JsonPropertyName("userRole")] public string UserRole { get; set; } = "";
    [JsonPropertyName("company")] public string Company { get; set; } = "";
    [JsonPropertyName("aboutYou")] public string AboutYou { get; set; } =
        "Explain unfamiliar terms in everyday words first, with the technical term second.";

    // AI
    /// <summary>Undertone's own model by default, so nothing is needed to start; Claude is optional.</summary>
    [JsonPropertyName("provider")] public AIProvider Provider { get; set; } = AIProvider.BuiltIn;
    /// <summary>Answers to questions asked in the meeting.</summary>
    [JsonPropertyName("answerModel")] public string AnswerModel { get; set; } = "claude-opus-5-5";
    [JsonPropertyName("answerEffort")] public string AnswerEffort { get; set; } = "low";
    /// <summary>Claude Opus 5.5 fast mode: about 2.5 times faster replies at twice the price.</summary>
    [JsonPropertyName("fastAnswers")] public bool FastAnswers { get; set; } = true;
    /// <summary>Short "what does that word mean" cards, made every 20 seconds or so.</summary>
    [JsonPropertyName("explainModel")] public string ExplainModel { get; set; } = "claude-haiku-5-5";
    /// <summary>Notes and action plan after the meeting.</summary>
    [JsonPropertyName("notesModel")] public string NotesModel { get; set; } = "claude-opus-5-5";
    [JsonPropertyName("notesEffort")] public string NotesEffort { get; set; } = "high";
    /// <summary>Which of Undertone's own models to run (see BuiltInModels).</summary>
    [JsonPropertyName("builtInModel")] public string BuiltInModel { get; set; } = "qwen3-4b-instruct-2507";
    /// <summary>
    /// Company notes up to this size are sent whole to Undertone's own model,
    /// so it can keep them ready between questions (about 10,000 tokens).
    /// </summary>
    [JsonPropertyName("builtInContextCharacters")] public int BuiltInContextCharacters { get; set; } = 40_000;
    /// <summary>Your own model server (OpenAI chat format).</summary>
    [JsonPropertyName("localBaseURL")] public string LocalBaseUrl { get; set; } = "http://localhost:11434/v1";
    [JsonPropertyName("localModel")] public string LocalModel { get; set; } = "qwen3:8b";
    /// <summary>
    /// Small local models have small context windows, so send at most this
    /// many characters of company context to them.
    /// </summary>
    [JsonPropertyName("localContextCharacters")] public int LocalContextCharacters { get; set; } = 24_000;
    /// <summary>Claude gets the whole library when it is under this size (about 120k tokens).</summary>
    [JsonPropertyName("claudeContextCharacters")] public int ClaudeContextCharacters { get; set; } = 480_000;

    // Meeting
    [JsonPropertyName("lastMode")] public MeetingMode LastMode { get; set; } = MeetingMode.Online;
    [JsonPropertyName("localeIdentifier")] public string LocaleIdentifier { get; set; } = "en-GB";
    [JsonPropertyName("autoAnswer")] public bool AutoAnswer { get; set; } = true;
    [JsonPropertyName("explainers")] public bool Explainers { get; set; } = true;
    [JsonPropertyName("echoFilter")] public bool EchoFilter { get; set; } = true;
    [JsonPropertyName("saveAudio")] public bool SaveAudio { get; set; }
    [JsonPropertyName("openPanelOnStart")] public bool OpenPanelOnStart { get; set; } = true;
    [JsonPropertyName("hideFromScreenSharing")] public bool HideFromScreenSharing { get; set; } = true;
    [JsonPropertyName("reminderToTellPeople")] public bool ReminderToTellPeople { get; set; } = true;
    /// <summary>Tell different people's voices apart on the call and in the room.</summary>
    [JsonPropertyName("separateVoices")] public bool SeparateVoices { get; set; } = true;
    /// <summary>After each meeting, add its notes to the company context (in the Undertone folder).</summary>
    [JsonPropertyName("addMeetingsToContext")] public bool AddMeetingsToContext { get; set; } = true;
    /// <summary>With the notes, add the full transcript too.</summary>
    [JsonPropertyName("addTranscriptsToContext")] public bool AddTranscriptsToContext { get; set; } = true;

    // Windows only: speech and microphone
    /// <summary>The Whisper speech model, run on this PC (see WhisperModels).</summary>
    [JsonPropertyName("speechModel")] public string SpeechModel { get; set; } = "small.en-q5_1";
    /// <summary>The microphone to record; empty means the Windows default.</summary>
    [JsonPropertyName("microphoneId")] public string MicrophoneId { get; set; } = "";

    // Places (empty means the default under Documents\Undertone)
    [JsonPropertyName("contextFolderPath")] public string? ContextFolderPath { get; set; }
    [JsonPropertyName("meetingsFolderPath")] public string? MeetingsFolderPath { get; set; }

    // Shortcuts, by ShortcutAction raw value
    [JsonPropertyName("shortcuts")] public Dictionary<string, Shortcut> Shortcuts { get; set; } = [];

    public Shortcut ShortcutFor(ShortcutAction action) =>
        Shortcuts.TryGetValue(action.RawValue(), out var shortcut) ? shortcut : action.DefaultShortcut();

    public void SetShortcut(Shortcut? shortcut, ShortcutAction action)
    {
        if (shortcut is null) Shortcuts.Remove(action.RawValue());
        else Shortcuts[action.RawValue()] = shortcut;
    }

    /// <summary>The model used for a job, given the chosen provider.</summary>
    public string ModelFor(Route route)
    {
        if (Provider == AIProvider.BuiltIn) return BuiltInModel;
        if (Provider == AIProvider.Local) return LocalModel;
        return route switch
        {
            Route.Answer => AnswerModel,
            Route.Explain => ExplainModel,
            _ => NotesModel,
        };
    }

    private static readonly Dictionary<string, Shortcut> NoShortcuts = [];

    /// <summary>A separate copy, so editing it never changes a meeting already running.</summary>
    public UndertoneSettings Copy() => this with { Shortcuts = new Dictionary<string, Shortcut>(Shortcuts) };

    /// <summary>Equal when every setting is the same (records compare the dictionary by reference).</summary>
    public bool SameAs(UndertoneSettings other) =>
        this with { Shortcuts = NoShortcuts } == other with { Shortcuts = NoShortcuts }
        && Shortcuts.Count == other.Shortcuts.Count
        && Shortcuts.All(p => other.Shortcuts.TryGetValue(p.Key, out var s) && s == p.Value);
}
