import Foundation

/// Which AI does the thinking.
public enum AIProvider: String, Codable, Sendable, CaseIterable {
    /// Undertone's own model, run on this computer by the app (llama.cpp).
    /// Needs no account or key, and nothing leaves the computer.
    case builtIn
    /// Claude, through the Anthropic API (needs an API key).
    case claude
    /// Any server that speaks the OpenAI chat format: Ollama, LM Studio,
    /// llama.cpp, vLLM, or a model running on another machine on your network.
    case local

    public var displayName: String {
        switch self {
        case .builtIn: return "Undertone's own model, on this computer"
        case .claude: return "Claude (Anthropic API)"
        case .local: return "Your own model server (Ollama, LM Studio, vLLM…)"
        }
    }

    /// True for the two kinds that run a model you host (built in, or your own server).
    public var isLocal: Bool { self != .claude }
}

/// How a meeting is recorded.
public enum MeetingMode: String, Codable, Sendable, CaseIterable {
    /// Your microphone plus the computer's sound (Zoom, Teams, Meet, a browser call).
    case online
    /// Your microphone only, hearing everyone in the room.
    case inPerson

    public var displayName: String {
        switch self {
        case .online: return "Online meeting"
        case .inPerson: return "In person"
        }
    }

    /// The speaker label for the microphone channel.
    public var microphoneSpeaker: Speaker { self == .online ? .me : .room }
}

/// A keyboard shortcut, stored as a Mac virtual key code plus Carbon
/// modifier flags (the format the system's global hot key API takes).
public struct Shortcut: Codable, Sendable, Equatable, Hashable {
    public var keyCode: UInt32
    public var modifiers: UInt32

    public init(keyCode: UInt32, modifiers: UInt32) {
        self.keyCode = keyCode
        self.modifiers = modifiers
    }

    // Carbon modifier bits (from HIToolbox/Events.h).
    public static let command: UInt32 = 1 << 8
    public static let shift: UInt32 = 1 << 9
    public static let option: UInt32 = 1 << 11
    public static let control: UInt32 = 1 << 12
}

/// The three things you can do from anywhere with a shortcut.
public enum ShortcutAction: String, Codable, Sendable, CaseIterable {
    case toggleRecording
    case answerNow
    case togglePanel

    public var displayName: String {
        switch self {
        case .toggleRecording: return "Start or stop recording"
        case .answerNow: return "Answer the last question now"
        case .togglePanel: return "Show or hide the live panel"
        }
    }

    /// Defaults use Control-Option, which apps rarely use, so they do not
    /// steal shortcuts from your other apps. (Control-Option-Space is avoided:
    /// macOS uses it to switch keyboard input sources.)
    public var defaultShortcut: Shortcut {
        let ctrlOpt = Shortcut.control | Shortcut.option
        switch self {
        case .toggleRecording: return Shortcut(keyCode: 0x0F, modifiers: ctrlOpt) // R
        case .answerNow: return Shortcut(keyCode: 0x00, modifiers: ctrlOpt)       // A
        case .togglePanel: return Shortcut(keyCode: 0x04, modifiers: ctrlOpt)     // H
        }
    }
}

/// Everything you can change in Settings. Stored as JSON. Missing keys fall
/// back to their defaults, so new settings never break an older file.
public struct UndertoneSettings: Codable, Sendable, Equatable {
    // About you (used in every prompt)
    public var userName: String = ""
    public var userRole: String = ""
    public var company: String = ""
    public var aboutYou: String = "Explain unfamiliar terms in everyday words first, with the technical term second."

    // AI
    /// Undertone's own model by default, so nothing is needed to start; Claude is optional.
    public var provider: AIProvider = .builtIn
    /// Answers to questions asked in the meeting.
    public var answerModel: String = "claude-opus-5-5"
    public var answerEffort: String = "low"
    /// Claude Opus 5.5 fast mode: about 2.5 times faster replies at twice the price.
    public var fastAnswers: Bool = true
    /// Short "what does that word mean" cards, made every 20 seconds or so.
    public var explainModel: String = "claude-haiku-5-5"
    /// Notes and action plan after the meeting.
    public var notesModel: String = "claude-opus-5-5"
    public var notesEffort: String = "high"
    /// Which of Undertone's own models to run (see BuiltInModels).
    public var builtInModel: String = "qwen3-4b-instruct-2507"
    /// Company notes up to this size are sent whole to Undertone's own model,
    /// so it can keep them ready between questions (about 10,000 tokens).
    public var builtInContextCharacters: Int = 40_000
    /// Your own model server (OpenAI chat format).
    public var localBaseURL: String = "http://localhost:11434/v1"
    public var localModel: String = "qwen3:8b"
    /// Small local models have small context windows, so send at most this
    /// many characters of company context to them.
    public var localContextCharacters: Int = 24_000
    /// Claude gets the whole library when it is under this size (about 120k tokens).
    public var claudeContextCharacters: Int = 480_000

    // Meeting
    public var lastMode: MeetingMode = .online
    public var localeIdentifier: String = "en-GB"
    public var autoAnswer: Bool = true
    public var explainers: Bool = true
    public var echoFilter: Bool = true
    public var voiceProcessing: Bool = false
    public var saveAudio: Bool = false
    public var openPanelOnStart: Bool = true
    public var hideFromScreenSharing: Bool = true
    public var reminderToTellPeople: Bool = true
    /// Tell different people's voices apart on the call and in the room.
    public var separateVoices: Bool = true
    /// After each meeting, add its notes to the company context (in the Undertone folder).
    public var addMeetingsToContext: Bool = true
    /// With the notes, add the full transcript too.
    public var addTranscriptsToContext: Bool = true

    // Places (nil means the default under ~/Documents/Undertone)
    public var contextFolderPath: String? = nil
    public var meetingsFolderPath: String? = nil

    // Shortcuts
    public var shortcuts: [String: Shortcut] = [:]

    public init() {}

    public func shortcut(for action: ShortcutAction) -> Shortcut {
        shortcuts[action.rawValue] ?? action.defaultShortcut
    }

    public mutating func setShortcut(_ shortcut: Shortcut?, for action: ShortcutAction) {
        shortcuts[action.rawValue] = shortcut
    }

    /// The model used for a job, given the chosen provider.
    public func model(for route: Route) -> String {
        if provider == .builtIn { return builtInModel }
        if provider == .local { return localModel }
        switch route {
        case .answer: return answerModel
        case .explain: return explainModel
        case .notes: return notesModel
        }
    }

    // MARK: Codable with defaults

    private enum CodingKeys: String, CodingKey {
        case userName, userRole, company, aboutYou, provider, answerModel, answerEffort, fastAnswers,
             explainModel, notesModel, notesEffort, builtInModel, builtInContextCharacters, localBaseURL,
             localModel, localContextCharacters, claudeContextCharacters, lastMode, localeIdentifier,
             autoAnswer, explainers, echoFilter, voiceProcessing, saveAudio, openPanelOnStart,
             hideFromScreenSharing, reminderToTellPeople, separateVoices, addMeetingsToContext,
             addTranscriptsToContext, contextFolderPath, meetingsFolderPath, shortcuts
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        let d = UndertoneSettings()
        func get<T: Decodable>(_ key: CodingKeys, _ fallback: T) -> T {
            (try? c.decodeIfPresent(T.self, forKey: key)) ?? fallback
        }
        userName = get(.userName, d.userName)
        userRole = get(.userRole, d.userRole)
        company = get(.company, d.company)
        aboutYou = get(.aboutYou, d.aboutYou)
        provider = get(.provider, d.provider)
        answerModel = get(.answerModel, d.answerModel)
        answerEffort = get(.answerEffort, d.answerEffort)
        fastAnswers = get(.fastAnswers, d.fastAnswers)
        explainModel = get(.explainModel, d.explainModel)
        notesModel = get(.notesModel, d.notesModel)
        notesEffort = get(.notesEffort, d.notesEffort)
        builtInModel = get(.builtInModel, d.builtInModel)
        builtInContextCharacters = get(.builtInContextCharacters, d.builtInContextCharacters)
        localBaseURL = get(.localBaseURL, d.localBaseURL)
        localModel = get(.localModel, d.localModel)
        localContextCharacters = get(.localContextCharacters, d.localContextCharacters)
        claudeContextCharacters = get(.claudeContextCharacters, d.claudeContextCharacters)
        lastMode = get(.lastMode, d.lastMode)
        localeIdentifier = get(.localeIdentifier, d.localeIdentifier)
        autoAnswer = get(.autoAnswer, d.autoAnswer)
        explainers = get(.explainers, d.explainers)
        echoFilter = get(.echoFilter, d.echoFilter)
        voiceProcessing = get(.voiceProcessing, d.voiceProcessing)
        saveAudio = get(.saveAudio, d.saveAudio)
        openPanelOnStart = get(.openPanelOnStart, d.openPanelOnStart)
        hideFromScreenSharing = get(.hideFromScreenSharing, d.hideFromScreenSharing)
        reminderToTellPeople = get(.reminderToTellPeople, d.reminderToTellPeople)
        separateVoices = get(.separateVoices, d.separateVoices)
        addMeetingsToContext = get(.addMeetingsToContext, d.addMeetingsToContext)
        addTranscriptsToContext = get(.addTranscriptsToContext, d.addTranscriptsToContext)
        contextFolderPath = get(.contextFolderPath, d.contextFolderPath)
        meetingsFolderPath = get(.meetingsFolderPath, d.meetingsFolderPath)
        shortcuts = get(.shortcuts, d.shortcuts)
    }
}
