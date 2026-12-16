import AppKit
import UndertoneCore
import SwiftUI

struct SettingsView: View {
    @ObservedObject var model: AppModel
    @State private var tab = 0

    var body: some View {
        TabView(selection: $tab) {
            GetStartedTab(model: model)
                .tabItem { Label("Get started", systemImage: "checklist") }
                .tag(0)
            AITab(model: model)
                .tabItem { Label("AI", systemImage: "cpu") }
                .tag(1)
            MeetingsTab(model: model)
                .tabItem { Label("Meetings", systemImage: "waveform") }
                .tag(2)
            ContextTab(model: model)
                .tabItem { Label("Context", systemImage: "books.vertical") }
                .tag(3)
            ShortcutsTab(model: model)
                .tabItem { Label("Shortcuts", systemImage: "keyboard") }
                .tag(4)
        }
        .padding(16)
        .frame(minWidth: 600, minHeight: 560)
    }
}

// MARK: Get started

struct GetStartedTab: View {
    @ObservedObject var model: AppModel

    private var aiAbout: String {
        switch model.settings.provider {
        case .claude:
            return "Answers and notes are written by Claude. What it needs from the transcript and your context files is sent to Anthropic. Change this on the AI tab."
        case .local:
            return "Answers and notes come from your own model server. Change this on the AI tab."
        case .builtIn:
            return "Answers, explanations and notes are written by Undertone's own model, on this Mac: no account or key, and nothing leaves the Mac. To use Claude or your own model server instead, open the AI tab."
        }
    }

    var body: some View {
        Form {
            Section("About you") {
                TextField("Your name", text: $model.settings.userName, prompt: Text("Full name"))
                TextField("Your role", text: $model.settings.userRole)
                TextField("Company", text: $model.settings.company)
                TextField("How answers should be pitched", text: $model.settings.aboutYou, axis: .vertical)
                    .lineLimit(2...5)
            }

            Section {
                AIModelRow(model: model)
            } header: {
                Text("AI")
            } footer: {
                Text(aiAbout)
                    .font(.callout)
                    .foregroundStyle(.secondary)
            }

            Section {
                PermissionRow(
                    title: "Microphone",
                    detail: "To hear you, or the whole room in person.",
                    state: model.microphonePermission,
                    action: { model.requestMicrophone() }
                )
                PermissionRow(
                    title: "Screen & System Audio Recording",
                    detail: "Online meetings: to hear the other people on the call. Only sound is kept; nothing on screen is recorded. macOS asks you to reopen the app after allowing it.",
                    state: model.screenPermission,
                    action: { model.requestScreenAudio() }
                )
                HStack {
                    Spacer()
                    Button("Check again") { model.refreshPermissions() }
                }
            } header: {
                Text("Permissions")
            }

            Section {
                SpeechModelRow(model: model)
            } header: {
                Text("Speech model")
            } footer: {
                Text("Speech is turned into text on this Mac by Apple's speech model. Audio is never sent anywhere; only text goes to the AI.")
                    .font(.callout)
                    .foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
        .onAppear { model.refreshPermissions() }
    }
}

struct PermissionRow: View {
    let title: String
    let detail: String
    let state: PermissionState
    let action: () -> Void

    var body: some View {
        HStack(alignment: .top, spacing: 12) {
            Image(systemName: state == .granted ? "checkmark.circle.fill" : "circle")
                .foregroundStyle(state == .granted ? Color.green : Color.secondary)
            VStack(alignment: .leading, spacing: 2) {
                Text(title)
                Text(detail)
                    .font(.callout)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
            Spacer()
            if state != .granted {
                Button(state == .denied ? "Open System Settings" : "Allow", action: action)
            }
        }
    }
}

/// Whether the chosen AI is ready, with a download button for Undertone's own model.
struct AIModelRow: View {
    @ObservedObject var model: AppModel

    var body: some View {
        HStack {
            switch model.settings.provider {
            case .claude:
                Text(model.hasAnthropicKey ? "Claude API key saved." : "No Claude API key yet: add one on the AI tab.")
            case .local:
                Text("Server: \(model.settings.localBaseURL)")
            case .builtIn:
                switch model.aiModelStatus {
                case .checking:
                    ProgressView().controlSize(.small)
                    Text("Checking…")
                case .installed(let text):
                    Image(systemName: "checkmark.circle.fill").foregroundStyle(.green)
                    Text(text)
                case .downloading(let name, let fraction):
                    ProgressView(value: fraction)
                        .frame(maxWidth: 220)
                    Text("Downloading \(name): \(Int(fraction * 100))%")
                case .notInstalled(let text), .failed(let text):
                    Text(text)
                        .fixedSize(horizontal: false, vertical: true)
                    Spacer()
                    Button("Download") { Task { await model.downloadAIModel() } }
                case .missing:
                    Text(model.aiModelStatus.text)
                        .foregroundStyle(.orange)
                }
            }
        }
    }
}

struct SpeechModelRow: View {
    @ObservedObject var model: AppModel

    var body: some View {
        HStack {
            switch model.speechStatus {
            case .checking:
                ProgressView().controlSize(.small)
                Text("Checking…")
            case .installed(let language):
                Image(systemName: "checkmark.circle.fill").foregroundStyle(.green)
                Text("Installed for \(language)")
            case .notInstalled(let language):
                Text("Not downloaded yet for \(language)")
                Spacer()
                Button("Download speech model") { Task { await model.checkSpeechModel(download: true) } }
            case .downloading(let fraction):
                ProgressView(value: fraction)
                    .frame(maxWidth: 220)
                Text("Downloading \(Int(fraction * 100))%")
            case .unavailable(let message):
                Text(message)
                    .foregroundStyle(.orange)
                    .fixedSize(horizontal: false, vertical: true)
                Spacer()
                Button("Try again") { Task { await model.checkSpeechModel(download: true) } }
            }
        }
    }
}

// MARK: AI

struct AITab: View {
    @ObservedObject var model: AppModel
    @State private var localKeyDraft = ""
    @State private var keyDraft = ""

    /// The models on offer; the tiny test model only if it is already chosen.
    private var builtInModels: [BuiltInModel] {
        BuiltInModels.all.filter { $0.id != BuiltInModels.testID || $0.id == model.settings.builtInModel }
    }

    private let claudeModels = ["claude-opus-5-5", "claude-sonnet-5-5", "claude-haiku-5-5", "claude-fable-5-2"]
    private let efforts = ["low", "medium", "high", "xhigh"]

    var body: some View {
        Form {
            Section {
                Picker("Use", selection: $model.settings.provider) {
                    ForEach(AIProvider.allCases, id: \.self) { provider in
                        Text(provider.displayName).tag(provider)
                    }
                }
                HStack {
                    Button(model.isTestingConnection ? "Testing…" : "Test it") {
                        Task { await model.testConnection() }
                    }
                    .disabled(model.isTestingConnection)
                    if let result = model.connectionTest {
                        Text(result)
                            .font(.callout)
                            .foregroundStyle(.secondary)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                }
            } footer: {
                Text("Undertone's own model needs no account or key, and nothing leaves this Mac. Claude gives the best answers. Your own server can run a bigger model on another computer, such as an NVIDIA workstation.")
                    .font(.callout)
                    .foregroundStyle(.secondary)
            }

            if model.settings.provider == .builtIn {
                Section {
                    Picker("Model", selection: $model.settings.builtInModel) {
                        ForEach(builtInModels) { option in
                            Text("\(option.name) · \(option.sizeText)").tag(option.id)
                        }
                    }
                    Text(BuiltInModels.find(model.settings.builtInModel).about)
                        .font(.callout)
                        .foregroundStyle(.secondary)
                    AIModelRow(model: model)
                } header: {
                    Text("Undertone's own model")
                } footer: {
                    Text("It uses the Mac's graphics (Metal). It reads the company context once, before your next meeting, and keeps that reading, so meetings start straight away. It is closed after 15 minutes unused, to give its memory back.")
                        .font(.callout)
                        .foregroundStyle(.secondary)
                }
            } else if model.settings.provider == .claude {
                Section {
                    if model.hasAnthropicKey {
                        HStack {
                            Text("Key saved in your Keychain \(model.anthropicKeyHint)")
                            Spacer()
                            Button("Remove") { model.saveAnthropicKey("") }
                        }
                    }
                    HStack {
                        SecureField(model.hasAnthropicKey ? "Paste a new key to replace it" : "Paste your key (sk-ant-…)", text: $keyDraft)
                        Button("Save") {
                            model.saveAnthropicKey(keyDraft)
                            keyDraft = ""
                        }
                        .disabled(keyDraft.trimmingCharacters(in: .whitespaces).isEmpty)
                    }
                } header: {
                    Text("Claude API key")
                } footer: {
                    VStack(alignment: .leading, spacing: 4) {
                        Text("Make a key in the Claude Console under Settings, API keys. Usage is billed to that account.")
                        Link("Open the Claude Console", destination: URL(string: "https://console.anthropic.com/settings/keys")!)
                    }
                    .font(.callout)
                    .foregroundStyle(.secondary)
                }
                Section {
                    ModelPicker(title: "Model", options: claudeModels, selection: $model.settings.answerModel)
                    Picker("Effort", selection: $model.settings.answerEffort) {
                        ForEach(efforts, id: \.self) { Text($0).tag($0) }
                    }
                    Toggle("Fast mode (Claude Opus 5.5: about 2.5 times faster, twice the price)", isOn: $model.settings.fastAnswers)
                } header: {
                    Text("Live answers")
                } footer: {
                    Text("Low effort keeps answers quick. Your company context is cached by Claude at the start of each meeting, so each answer only pays in full for the last few minutes of transcript.")
                        .font(.callout)
                        .foregroundStyle(.secondary)
                }
                Section {
                    ModelPicker(title: "Model", options: claudeModels, selection: $model.settings.explainModel)
                } header: {
                    Text("Explaining words")
                } footer: {
                    Text("Runs about every 20 seconds while people talk, so a fast, low-cost model suits it. Words in your glossary files are explained at once, with no AI call.")
                        .font(.callout)
                        .foregroundStyle(.secondary)
                }
                Section("Notes and action plan") {
                    ModelPicker(title: "Model", options: claudeModels, selection: $model.settings.notesModel)
                    Picker("Effort", selection: $model.settings.notesEffort) {
                        ForEach(efforts, id: \.self) { Text($0).tag($0) }
                    }
                }
            } else {
                Section {
                    TextField("Server address", text: $model.settings.localBaseURL, prompt: Text("http://localhost:11434/v1"))
                    TextField("Model name", text: $model.settings.localModel, prompt: Text("qwen3:8b"))
                    HStack {
                        SecureField(model.hasLocalKey ? "Key saved. Paste a new one to replace it" : "API key, if the server needs one", text: $localKeyDraft)
                        Button("Save") {
                            model.saveLocalKey(localKeyDraft)
                            localKeyDraft = ""
                        }
                    }
                    Stepper(value: $model.settings.localContextCharacters, in: 4_000...400_000, step: 4_000) {
                        Text("Company context sent: up to \(model.settings.localContextCharacters.formatted()) characters")
                    }
                } header: {
                    Text("Your own model server")
                } footer: {
                    Text("Any server that speaks the OpenAI chat format works: Ollama (http://localhost:11434/v1), LM Studio (http://localhost:1234/v1), llama.cpp or vLLM. Small models have small context windows, so only the most relevant parts of your context files are sent.")
                        .font(.callout)
                        .foregroundStyle(.secondary)
                }
            }
        }
        .formStyle(.grouped)
    }
}

/// A model menu with the usual choices, keeping any other name you typed before.
struct ModelPicker: View {
    let title: String
    let options: [String]
    @Binding var selection: String

    var body: some View {
        Picker(title, selection: $selection) {
            ForEach(allOptions, id: \.self) { Text($0).tag($0) }
        }
    }

    private var allOptions: [String] {
        options.contains(selection) ? options : options + [selection]
    }
}

// MARK: Meetings

struct MeetingsTab: View {
    @ObservedObject var model: AppModel

    private let languages: [(String, String)] = [
        ("en-GB", "English (UK)"), ("en-US", "English (US)"), ("en-AU", "English (Australia)"),
        ("en-IE", "English (Ireland)"), ("en-IN", "English (India)"), ("fr-FR", "French"),
        ("de-DE", "German"), ("es-ES", "Spanish"), ("it-IT", "Italian"), ("pt-BR", "Portuguese (Brazil)"),
        ("zh-CN", "Chinese (Mandarin)"), ("ja-JP", "Japanese"), ("ko-KR", "Korean"),
    ]

    var body: some View {
        Form {
            Section("Recording") {
                Picker("Shortcut starts", selection: $model.settings.lastMode) {
                    ForEach(MeetingMode.allCases, id: \.self) { Text($0.displayName).tag($0) }
                }
                Picker("Language spoken", selection: $model.settings.localeIdentifier) {
                    ForEach(languageOptions, id: \.0) { Text($0.1).tag($0.0) }
                }
                Toggle("Remind me to tell people I am recording", isOn: $model.settings.reminderToTellPeople)
                Toggle("Keep a copy of the audio with each meeting", isOn: $model.settings.saveAudio)
            }

            Section {
                Toggle("Answer questions automatically", isOn: $model.settings.autoAnswer)
                Toggle("Explain words I may not know", isOn: $model.settings.explainers)
                Toggle("Tell speakers apart by their voices", isOn: $model.settings.separateVoices)
                Toggle("Open the live panel when recording starts", isOn: $model.settings.openPanelOnStart)
                Toggle("Hide the pill and panel from screen sharing", isOn: $model.settings.hideFromScreenSharing)
            } header: {
                Text("During the meeting")
            } footer: {
                Text("Telling voices apart labels other people as Speaker 1, Speaker 2 and so on, from the pitch and tone of each voice, on this Mac. In online meetings your microphone is always you. On recorded test meetings about 9 in 10 phrases got the right label; short replies and similar voices are the hardest.\n\nMost sharing apps leave hidden windows out of what they show, but not all do. Check once with a test call before relying on it.")
                    .font(.callout)
                    .foregroundStyle(.secondary)
            }

            Section {
                Toggle("Ignore my microphone when it picks up the call's sound", isOn: $model.settings.echoFilter)
                Toggle("Echo cancellation on the microphone", isOn: $model.settings.voiceProcessing)
            } header: {
                Text("Speakers instead of headphones")
            } footer: {
                Text("With headphones, the other people are never heard by your microphone and these can stay as they are.")
                    .font(.callout)
                    .foregroundStyle(.secondary)
            }

            Section("Where meetings are saved") {
                FolderRow(url: AppPaths.meetingsFolder(model.settings)) { url in
                    model.settings.meetingsFolderPath = url?.path
                }
            }
        }
        .formStyle(.grouped)
    }

    private var languageOptions: [(String, String)] {
        languages.contains { $0.0 == model.settings.localeIdentifier }
            ? languages
            : languages + [(model.settings.localeIdentifier, model.settings.localeIdentifier)]
    }
}

/// Shows a folder with buttons to change it, reset it and open it.
struct FolderRow: View {
    let url: URL
    /// Called with the new folder, or nil for the default.
    let onChange: (URL?) -> Void

    var body: some View {
        HStack {
            Text(url.path(percentEncoded: false))
                .font(.callout)
                .lineLimit(1)
                .truncationMode(.middle)
                .textSelection(.enabled)
            Spacer()
            Button("Change…") {
                let panel = NSOpenPanel()
                panel.canChooseFiles = false
                panel.canChooseDirectories = true
                panel.canCreateDirectories = true
                panel.allowsMultipleSelection = false
                panel.directoryURL = url
                if panel.runModal() == .OK, let chosen = panel.url { onChange(chosen) }
            }
            Button("Default") { onChange(nil) }
            Button("Open") {
                try? FileManager.default.createDirectory(at: url, withIntermediateDirectories: true)
                NSWorkspace.shared.open(url)
            }
        }
    }
}

// MARK: Context

struct ContextTab: View {
    @ObservedObject var model: AppModel
    @State private var restoreMessage: String?

    var body: some View {
        Form {
            Section {
                FolderRow(url: AppPaths.contextFolder(model.settings)) { url in
                    model.settings.contextFolderPath = url?.path
                }
                HStack {
                    if model.contextLoading {
                        ProgressView().controlSize(.small)
                    }
                    Text(summary)
                        .font(.callout)
                        .foregroundStyle(.secondary)
                    Spacer()
                    Button("Reload") { model.reloadContext() }
                }
            } header: {
                Text("Company context")
            } footer: {
                Text("Put anything the app should know in this folder: notes about the company, its products, people, projects and documents. Markdown, text, PDF and Word files are read. A file with \"glossary\" in its name is used for instant explanations, one term per line: **Term:** what it means.")
                    .font(.callout)
                    .foregroundStyle(.secondary)
            }

            Section {
                Toggle("Add each meeting's notes to the company context", isOn: $model.settings.addMeetingsToContext)
                Toggle("Include the full transcript", isOn: $model.settings.addTranscriptsToContext)
                    .disabled(!model.settings.addMeetingsToContext)
                    .padding(.leading, 20)
                Text(journalSummary)
                    .font(.callout)
                    .foregroundStyle(.secondary)
            } header: {
                Text("Undertone's own section")
            } footer: {
                Text("After each meeting, Undertone adds its notes to the Undertone/Meetings folder inside the context folder, one file per meeting, and the AI draws on them when a question is about an earlier meeting. Point the context folder at your company's shared context (a synced team folder, for example) and every AI tool that reads it sees the same meeting history.")
                    .font(.callout)
                    .foregroundStyle(.secondary)
            }

            Section("Files") {
                if model.library.notes.isEmpty {
                    Text("No files yet.")
                        .foregroundStyle(.secondary)
                }
                ForEach(model.library.notes, id: \.path) { doc in
                    HStack {
                        Text(doc.path)
                            .lineLimit(1)
                            .truncationMode(.middle)
                        Spacer()
                        Text("\((doc.text.count / 4).formatted()) tokens")
                            .font(.callout.monospacedDigit())
                            .foregroundStyle(.secondary)
                    }
                }
                HStack {
                    Button("Add the starter files") {
                        let copied = model.restoreStarterFiles()
                        restoreMessage = copied == 0 ? "All starter files are already there." : "Added \(copied) files."
                    }
                    if let restoreMessage {
                        Text(restoreMessage)
                            .font(.callout)
                            .foregroundStyle(.secondary)
                    }
                }
            }
        }
        .formStyle(.grouped)
    }

    private var summary: String {
        let library = model.library
        let files = library.notes.count
        let tokens = library.estimatedTokens.formatted()
        let terms = model.glossary.entries.count
        let fit = RequestFactory(settings: model.settings, library: library).sendsWholeLibrary
            ? "All of it is sent with each question."
            : "Too big to send whole, so the most relevant parts are sent."
        return "\(files) files, about \(tokens) tokens, \(terms) glossary terms. \(fit)"
    }

    private var journalSummary: String {
        let journal = model.library.journal
        if journal.isEmpty { return "No meetings in it yet." }
        return "\(journal.count) files in it so far, about \((model.library.journalCharacters / 4).formatted()) tokens. Only the parts that match a question are sent."
    }
}

// MARK: Shortcuts

struct ShortcutsTab: View {
    @ObservedObject var model: AppModel

    var body: some View {
        Form {
            Section {
                ForEach(ShortcutAction.allCases, id: \.self) { action in
                    HStack {
                        Text(action.displayName)
                        Spacer()
                        ShortcutRecorder(model: model, action: action)
                    }
                }
            } header: {
                Text("Shortcuts")
            } footer: {
                VStack(alignment: .leading, spacing: 6) {
                    Text("These work from any app, even in full-screen calls. Click a shortcut, then press the new keys (Esc cancels). Use Control, Option or Command with a letter.")
                    if !model.failedShortcuts.isEmpty {
                        Text("Could not use: \(model.failedShortcuts.map(\.displayName).joined(separator: ", ")). Another app may already use that shortcut; pick another.")
                            .foregroundStyle(.orange)
                    }
                }
                .font(.callout)
                .foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
    }
}

/// Click, then press keys, to set a shortcut.
struct ShortcutRecorder: View {
    @ObservedObject var model: AppModel
    let action: ShortcutAction
    @State private var recording = false
    @State private var monitor: Any?

    var body: some View {
        HStack(spacing: 8) {
            Button {
                recording ? stop() : start()
            } label: {
                Text(recording ? "Press the keys…" : KeyNames.describe(model.settings.shortcut(for: action)))
                    .font(.body.monospaced())
                    .frame(minWidth: 110)
            }
            Button("Reset") { model.settings.setShortcut(nil, for: action) }
                .disabled(model.settings.shortcuts[action.rawValue] == nil)
        }
        .onDisappear { stop() }
    }

    private func start() {
        recording = true
        model.pauseShortcuts()
        monitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { event in
            let isEscape = event.keyCode == 0x35
            let shortcut = KeyNames.shortcut(from: event)
            MainActor.assumeIsolated {
                if isEscape {
                    stop()
                } else if let shortcut {
                    model.settings.setShortcut(shortcut, for: action)
                    stop()
                }
            }
            // Swallow the key press so it does not type anywhere.
            return nil
        }
    }

    private func stop() {
        if let monitor { NSEvent.removeMonitor(monitor) }
        monitor = nil
        if recording {
            recording = false
            model.registerShortcuts()
        }
    }
}
