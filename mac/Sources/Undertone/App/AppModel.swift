import AppKit
import Combine
import UndertoneCore
import Foundation

/// The app's state: settings, company context, the meeting being recorded,
/// and the windows. Everything here runs on the main thread.
@MainActor
final class AppModel: ObservableObject {
    enum SpeechStatus: Equatable {
        case checking
        case installed(String)
        case notInstalled(String)
        case downloading(Double)
        case unavailable(String)
    }

    /// Undertone's own AI model, for Settings and the menu.
    enum ModelStatus: Equatable {
        case checking
        case installed(String)
        case notInstalled(String)
        case downloading(String, Double)
        case failed(String)
        /// The model server is not inside this copy of the app.
        case missing

        var isInstalled: Bool { if case .installed = self { return true } else { return false } }
        var isDownloading: Bool { if case .downloading = self { return true } else { return false } }

        var text: String {
            switch self {
            case .checking: return "Checking…"
            case .installed(let text), .notInstalled(let text), .failed(let text): return text
            case .downloading(let name, let fraction): return "Downloading \(name): \(Int(fraction * 100))%"
            case .missing: return "The model server is missing from this copy of Undertone."
            }
        }
    }

    /// Undertone's own model is closed after this long unused, to give its memory back.
    nonisolated static let modelIdleTime: TimeInterval = 15 * 60

    @Published var settings: UndertoneSettings {
        didSet { settingsChanged(from: oldValue) }
    }
    @Published private(set) var library = ContextLibrary(documents: [])
    @Published private(set) var glossary = Glossary(entries: [])
    @Published private(set) var contextLoading = false
    @Published private(set) var session: MeetingSession?
    @Published private(set) var hasAnthropicKey = false
    @Published private(set) var anthropicKeyHint = ""
    @Published private(set) var hasLocalKey = false
    @Published private(set) var microphonePermission: PermissionState = .notAsked
    @Published private(set) var screenPermission: PermissionState = .notAsked
    @Published private(set) var speechStatus: SpeechStatus = .checking
    @Published private(set) var aiModelStatus: ModelStatus = .checking
    @Published private(set) var failedShortcuts: [ShortcutAction] = []
    @Published private(set) var recentMeetings: [SavedMeeting] = []
    @Published var connectionTest: String?
    @Published var isTestingConnection = false

    private var anthropicKey: String?
    private var localKey: String?
    private(set) var windows: WindowManager!
    private var statusItem: StatusItemController?
    private var sessionWatchers: Set<AnyCancellable> = []
    private var modelServer: LocalModelServer?
    private var aiDownload: Task<Void, Error>?
    private var voiceDownload: Task<URL?, Never>?
    private var voicePrinter: SherpaVoicePrinter?
    private var idleTimer: Timer?
    private let aiUse = AIUse()
    private var notesWriting = 0

    init() {
        settings = SettingsStore.load()
        windows = WindowManager(model: self)
    }

    // MARK: Launch

    func launch() {
        loadKeys()
        if UserDefaults.standard.bool(forKey: "didShowWelcome"), settings.provider == .claude, !hasAnthropicKey {
            // Claude used to be the only choice. Without a key it cannot work, and Undertone's own model can.
            settings.provider = .builtIn
        }
        AppPaths.seedContextIfNeeded(settings)
        reloadContext()
        statusItem = StatusItemController(model: self)
        HotKeyCenter.shared.onAction = { [weak self] action in self?.perform(action) }
        registerShortcuts()
        refreshPermissions()
        refreshRecentMeetings()
        Task { await checkSpeechModel(download: true) }
        refreshAIModelStatus()
        Task { await prepareModels() }
        let timer = Timer(timeInterval: 60, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { self?.closeIdleModel() }
        }
        RunLoop.main.add(timer, forMode: .common)
        idleTimer = timer

        let welcomeKey = "didShowWelcome"
        if !UserDefaults.standard.bool(forKey: welcomeKey) {
            UserDefaults.standard.set(true, forKey: welcomeKey)
            windows.showSettings()
        }
    }

    // MARK: Keys

    private func loadKeys() {
        anthropicKey = Keychain.read(Keychain.anthropicAccount)
            ?? ProcessInfo.processInfo.environment["ANTHROPIC_API_KEY"]
        localKey = Keychain.read(Keychain.localAccount)
        updateKeyState()
    }

    private func updateKeyState() {
        let key = anthropicKey ?? ""
        hasAnthropicKey = !key.isEmpty
        anthropicKeyHint = key.count > 8 ? "ending \(key.suffix(4))" : ""
        hasLocalKey = !(localKey ?? "").isEmpty
    }

    func saveAnthropicKey(_ key: String) {
        let trimmed = key.trimmingCharacters(in: .whitespacesAndNewlines)
        Keychain.save(trimmed, account: Keychain.anthropicAccount)
        anthropicKey = trimmed.isEmpty ? nil : trimmed
        updateKeyState()
        connectionTest = nil
    }

    func saveLocalKey(_ key: String) {
        let trimmed = key.trimmingCharacters(in: .whitespacesAndNewlines)
        Keychain.save(trimmed, account: Keychain.localAccount)
        localKey = trimmed.isEmpty ? nil : trimmed
        updateKeyState()
    }

    /// A client for the chosen AI. For Undertone's own model, the model is
    /// loaded the first time it is asked something.
    func makeClient() -> LLMClient {
        guard settings.provider == .builtIn else {
            return LLMClient(provider: settings.provider, anthropicKey: anthropicKey,
                             localBaseURL: settings.localBaseURL, localKey: localKey)
        }
        guard let server = currentModelServer() else {
            let reason = aiNotReadyMessage
            return LLMClient(provider: .builtIn, anthropicKey: nil, localBaseURL: "http://127.0.0.1/v1", localKey: nil,
                             localReady: { throw LocalModelError(reason) })
        }
        let use = aiUse
        return LLMClient(provider: .builtIn, anthropicKey: nil, localBaseURL: server.baseURL, localKey: nil,
                         localReady: {
                             use.touch()
                             try await server.waitReady()
                         },
                         promptCache: server)
    }

    /// True when the chosen AI can be used: Undertone's own model once
    /// downloaded, Claude with a key, your own server always.
    var aiReady: Bool {
        switch settings.provider {
        case .claude: return hasAnthropicKey
        case .local: return true
        case .builtIn: return aiModelStatus.isInstalled
        }
    }

    /// Why the AI cannot write notes yet, and what to do.
    var aiNotReadyMessage: String {
        switch settings.provider {
        case .claude:
            return "No Claude API key yet. Add one in Settings, under AI (or choose Undertone's own model there), then press Write again. The transcript is saved."
        case .local:
            return ""
        case .builtIn:
            switch aiModelStatus {
            case .missing:
                return "Undertone's own AI is missing from this copy of the app. Download Undertone again, or choose Claude or your own model server in Settings, under AI. The transcript is saved."
            case .downloading(_, let fraction):
                return "Undertone's AI model is still downloading (\(Int(fraction * 100))%). The transcript is saved: press Write again when it has finished."
            default:
                return "Undertone's AI model is not downloaded yet. Download it in Settings, under Get started, then press Write again. The transcript is saved."
            }
        }
    }

    /// Shown in the live panel when a meeting starts without the AI.
    private var aiOffNotice: String {
        switch settings.provider {
        case .claude:
            return "No Claude API key yet, so the transcript is recorded but there are no live answers. Add a key in Settings, under AI, or choose Undertone's own model there."
        default:
            if case .downloading(_, let fraction) = aiModelStatus {
                return "Undertone's AI model is still downloading (\(Int(fraction * 100))%), so this meeting is recorded without live answers. The notes can be written when it has finished."
            }
            return "Undertone's AI model is not ready, so the transcript is recorded without live answers. See Settings, under Get started."
        }
    }

    /// The model's name as people know it, for status lines.
    func modelName(for route: Route) -> String {
        settings.provider == .builtIn ? BuiltInModels.find(settings.builtInModel).name : settings.model(for: route)
    }

    // MARK: Undertone's own AI model

    /// The models folder: ~/Library/Application Support/Undertone/Models.
    nonisolated static var modelsFolder: URL {
        let support = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent("Library/Application Support")
        return support.appendingPathComponent("Undertone/Models", isDirectory: true)
    }

    /// llama.cpp's server, inside the app at Contents/Helpers/llama.
    nonisolated static var llamaServer: String? {
        LocalModelServer.findExecutable(in: Bundle.main.bundleURL.appendingPathComponent("Contents/Helpers/llama"))
    }

    /// sherpa-onnx and onnxruntime, inside the app at Contents/Frameworks/sherpa.
    nonisolated static var sherpaFolder: URL? {
        if let custom = ProcessInfo.processInfo.environment["UNDERTONE_SHERPA_LIB"], !custom.isEmpty {
            return URL(fileURLWithPath: custom, isDirectory: true)
        }
        let shipped = Bundle.main.bundleURL.appendingPathComponent("Contents/Frameworks/sherpa", isDirectory: true)
        return FileManager.default.fileExists(atPath: shipped.path) ? shipped : nil
    }

    func refreshAIModelStatus() {
        guard aiDownload == nil else { return }
        let chosen = BuiltInModels.find(settings.builtInModel)
        if Self.llamaServer == nil {
            aiModelStatus = .missing
        } else if BuiltInModels.isInstalled(chosen, in: Self.modelsFolder) {
            aiModelStatus = .installed("\(chosen.name) is ready (\(chosen.sizeText)). It runs on this Mac.")
        } else {
            aiModelStatus = .notInstalled("\(chosen.name) is not downloaded yet (\(chosen.sizeText)).")
        }
    }

    /// Downloads the chosen model for Undertone's own AI if needed.
    func downloadAIModel() async {
        if let aiDownload {
            _ = try? await aiDownload.value
            return
        }
        let chosen = BuiltInModels.find(settings.builtInModel)
        guard Self.llamaServer != nil, !BuiltInModels.isInstalled(chosen, in: Self.modelsFolder) else {
            refreshAIModelStatus()
            return
        }
        aiModelStatus = .downloading(chosen.name, 0)
        let task = Task {
            try await ModelDownload.fetch(chosen.url, bytes: chosen.bytes, to: BuiltInModels.path(for: chosen, in: Self.modelsFolder),
                                          what: "Undertone's AI model") { [weak self] fraction in
                if self?.aiModelStatus.isDownloading == true { self?.aiModelStatus = .downloading(chosen.name, fraction) }
            }
        }
        aiDownload = task
        do {
            try await task.value
            aiDownload = nil
            refreshAIModelStatus()
            prepareContextSoon()
        } catch {
            aiDownload = nil
            aiModelStatus = .failed(error.localizedDescription)
        }
        statusItem?.refresh()
    }

    /// The voice model first (small), then Undertone's AI model. The standard
    /// model downloads by itself; the large one (18 GB) only when asked for in Settings.
    private func prepareModels() async {
        if settings.separateVoices { _ = await voiceModelPath() }
        if settings.provider == .builtIn, settings.builtInModel == BuiltInModels.defaultID, !aiModelStatus.isInstalled {
            await downloadAIModel()
        }
        modelsPrepared = true
        await prepareContext()
    }

    private var modelsPrepared = false
    private var preparingContext = false
    private var prepareTimer: Timer?

    /// Prepares the context half a minute after the last change, so edits in progress do not each start a reading.
    private func prepareContextSoon() {
        guard modelsPrepared else { return }
        prepareTimer?.invalidate()
        let timer = Timer(timeInterval: 30, repeats: false) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self else { return }
                Task { await self.prepareContext() }
            }
        }
        RunLoop.main.add(timer, forMode: .common)
        prepareTimer = timer
    }

    /// Reads the company context into Undertone's own model ahead of time and
    /// saves that reading, so the next meeting starts from it in seconds. Runs
    /// once each time the context or the model changes: on a computer without
    /// a strong graphics chip the reading takes minutes, which would otherwise
    /// delay the first answers of the meeting.
    private func prepareContext() async {
        guard settings.provider == .builtIn, session == nil, !contextLoading, !preparingContext,
              let request = RequestFactory(settings: settings, library: library).answerPrewarm(),
              let server = currentModelServer(), !server.hasSaved(server.key(for: request)) else { return }
        preparingContext = true
        beginNotes()
        await makeClient().prewarm(request)
        endNotes()
        preparingContext = false
        // The reading is saved, so give the model's memory (about 5 GB) back until it is needed.
        if session == nil && notesWriting == 0 { closeModelServer() }
    }

    /// The server for the chosen model, made when first needed. Nil until the model is downloaded.
    private func currentModelServer() -> LocalModelServer? {
        let chosen = BuiltInModels.find(settings.builtInModel)
        if let modelServer, modelServer.modelID == chosen.id { return modelServer }
        guard BuiltInModels.isInstalled(chosen, in: Self.modelsFolder), let executable = Self.llamaServer else { return nil }
        closeModelServer()
        let logs = FileManager.default.urls(for: .libraryDirectory, in: .userDomainMask).first?
            .appendingPathComponent("Logs/Undertone", isDirectory: true)
            ?? URL(fileURLWithPath: NSTemporaryDirectory())
        let server = LocalModelServer(executable: executable, modelPath: BuiltInModels.path(for: chosen, in: Self.modelsFolder).path,
                                      model: chosen, logFile: logs.appendingPathComponent("local-model.log"))
        modelServer = server
        return server
    }

    /// Starts loading Undertone's own model now, so the first answer of a meeting does not wait for it.
    private func loadModelEarly() {
        guard settings.provider == .builtIn, let server = currentModelServer() else { return }
        aiUse.touch()
        Task.detached { try? await server.waitReady() }
    }

    private func closeModelServer() {
        guard let server = modelServer else { return }
        modelServer = nil
        Task.detached { server.close() }
    }

    /// Closes Undertone's own model when no meeting or notes have used it for
    /// a while: it holds about 5 GB of memory.
    private func closeIdleModel() {
        guard let server = modelServer, server.isRunning, session == nil, notesWriting == 0,
              aiUse.secondsSinceLastUse > Self.modelIdleTime else { return }
        closeModelServer()
    }

    /// Keeps Undertone's own model loaded while notes are written.
    func beginNotes() { notesWriting += 1 }

    func endNotes() {
        notesWriting = max(0, notesWriting - 1)
        aiUse.touch()
    }

    /// Ends the model server when the app quits.
    func shutDown() {
        prepareTimer?.invalidate()
        modelServer?.close()
        modelServer = nil
        voicePrinter?.close()
    }

    // MARK: Telling voices apart

    private func voiceModelPath() async -> URL? {
        let file = VoiceModels.path(in: Self.modelsFolder)
        if VoiceModels.isInstalled(in: Self.modelsFolder) { return file }
        if voiceDownload == nil {
            voiceDownload = Task {
                do {
                    try await ModelDownload.fetch(VoiceModels.url, bytes: VoiceModels.bytes, to: file, what: "the voice model")
                    return file
                } catch {
                    return nil
                }
            }
        }
        let path = await voiceDownload?.value
        if path == nil { voiceDownload = nil }
        return path
    }

    /// The voice model, loaded once. Nil when voices are not to be told apart, or it cannot run here.
    private func loadVoicePrinter() async -> VoicePrinter? {
        guard settings.separateVoices else { return nil }
        if let voicePrinter { return voicePrinter }
        guard let libraryFolder = Self.sherpaFolder, let modelFile = await voiceModelPath() else { return nil }
        voicePrinter = await Task.detached { try? SherpaVoicePrinter(modelPath: modelFile.path, libraryFolder: libraryFolder) }.value
        return voicePrinter
    }

    // MARK: Settings

    private func settingsChanged(from old: UndertoneSettings) {
        guard old != settings else { return }
        SettingsStore.save(settings)
        if old.shortcuts != settings.shortcuts { registerShortcuts() }
        if old.contextFolderPath != settings.contextFolderPath { reloadContext() }
        if old.meetingsFolderPath != settings.meetingsFolderPath { refreshRecentMeetings() }
        if old.hideFromScreenSharing != settings.hideFromScreenSharing { windows.applyScreenSharingSetting() }
        if old.localeIdentifier != settings.localeIdentifier {
            Task { await checkSpeechModel(download: false) }
        }
        if old.provider != settings.provider || old.builtInModel != settings.builtInModel {
            refreshAIModelStatus()
            if session == nil && (settings.provider != .builtIn || old.builtInModel != settings.builtInModel) { closeModelServer() }
        }
        if settings.separateVoices && !old.separateVoices { Task { _ = await voiceModelPath() } }
        prepareContextSoon()
    }

    func registerShortcuts() {
        var map: [ShortcutAction: Shortcut] = [:]
        for action in ShortcutAction.allCases { map[action] = settings.shortcut(for: action) }
        failedShortcuts = HotKeyCenter.shared.register(map)
    }

    /// While a new shortcut is being recorded, the old ones must not fire.
    func pauseShortcuts() {
        HotKeyCenter.shared.unregisterAll()
    }

    // MARK: Context

    func reloadContext() {
        let folder = AppPaths.contextFolder(settings)
        contextLoading = true
        Task.detached(priority: .userInitiated) { [weak self] in
            let library = ContextStore.load(from: folder)
            let glossary = Glossary.from(documents: library.notes)
            await self?.applyContext(library, glossary)
        }
    }

    private func applyContext(_ library: ContextLibrary, _ glossary: Glossary) {
        self.library = library
        self.glossary = glossary
        contextLoading = false
        prepareContextSoon()
    }

    func restoreStarterFiles() -> Int {
        let copied = AppPaths.copyStarterFiles(into: AppPaths.contextFolder(settings))
        reloadContext()
        return copied
    }

    // MARK: Permissions and speech model

    func refreshPermissions() {
        microphonePermission = Permissions.microphone
        screenPermission = Permissions.screenAndSystemAudio
    }

    func requestMicrophone() {
        Task {
            if Permissions.microphone == .denied {
                Permissions.openSystemSettings(.microphone)
            } else {
                _ = await Permissions.requestMicrophone()
            }
            refreshPermissions()
        }
    }

    func requestScreenAudio() {
        if !Permissions.requestScreenAndSystemAudio() {
            Permissions.openSystemSettings(.screenRecording)
        }
        refreshPermissions()
    }

    func checkSpeechModel(download: Bool) async {
        do {
            let locale = try await SpeechSetup.resolveLocale(settings.localeIdentifier)
            let name = locale.identifier + (SpeechEngine.best == .dictation ? " (dictation model)" : "")
            if await SpeechSetup.isInstalled(locale) {
                speechStatus = .installed(name)
                return
            }
            guard download else {
                speechStatus = .notInstalled(name)
                return
            }
            speechStatus = .downloading(0)
            try await SpeechSetup.installAssets(for: locale) { [weak self] fraction in
                self?.speechStatus = .downloading(fraction)
            }
            speechStatus = .installed(name)
        } catch {
            speechStatus = .unavailable(error.localizedDescription)
        }
    }

    // MARK: Meetings

    var isRecording: Bool { session?.isActive == true }

    func perform(_ action: ShortcutAction) {
        switch action {
        case .toggleRecording:
            if isRecording {
                Task { await stopMeeting() }
            } else {
                startMeeting(settings.lastMode)
            }
        case .answerNow:
            guard let session, session.isActive else {
                NSSound.beep()
                return
            }
            windows.showPanel(for: session)
            session.answerNow()
        case .togglePanel:
            if let session {
                windows.togglePanel(for: session)
            } else {
                NSSound.beep()
            }
        }
    }

    func startMeeting(_ mode: MeetingMode) {
        guard !isRecording else { return }
        if settings.lastMode != mode { settings.lastMode = mode }

        let folder: URL
        do {
            folder = try MeetingStore.createFolder(in: AppPaths.meetingsFolder(settings), startedAt: Date())
        } catch {
            showAlert("Could not create the meeting folder", error.localizedDescription)
            return
        }

        loadModelEarly()
        if settings.provider == .builtIn, settings.builtInModel == BuiltInModels.defaultID, case .notInstalled = aiModelStatus {
            Task { await downloadAIModel() }
        }
        let session = MeetingSession(mode: mode, folder: folder, settings: settings, library: library,
                                     glossary: glossary, client: makeClient(), aiEnabled: aiReady)
        self.session = session
        watch(session)
        windows.showPill(for: session)
        if settings.openPanelOnStart { windows.showPanel(for: session) }
        if !aiReady { session.addNotice(aiOffNotice) }

        Task {
            session.useVoices(await loadVoicePrinter())
            await session.start()
            if case .failed(let message) = session.phase {
                windows.closeMeetingWindows()
                self.session = nil
                statusItem?.refresh()
                try? FileManager.default.removeItem(at: folder)
                showAlert("The recording could not start", message)
            }
            refreshPermissions()
        }
    }

    private func watch(_ session: MeetingSession) {
        sessionWatchers.removeAll()
        session.$elapsed
            .throttle(for: .seconds(1), scheduler: RunLoop.main, latest: true)
            .sink { [weak self] _ in self?.statusItem?.refresh() }
            .store(in: &sessionWatchers)
        session.$phase
            .sink { [weak self] _ in
                DispatchQueue.main.async { MainActor.assumeIsolated { self?.statusItem?.refresh() } }
            }
            .store(in: &sessionWatchers)
    }

    /// Stops recording, then writes the notes and action plan.
    func stopMeeting(openNotes: Bool = true) async {
        guard let session, session.isActive else { return }
        let record = await session.stop()
        windows.closeMeetingWindows()
        sessionWatchers.removeAll()
        statusItem?.refresh()
        refreshRecentMeetings()
        if openNotes {
            windows.showNotes(NotesViewModel(model: self, folder: session.folder, record: record, generate: true))
        }
    }

    func openMeeting(_ meeting: SavedMeeting) {
        guard let record = MeetingStore.load(meeting.folder) else {
            NSWorkspace.shared.open(meeting.folder)
            return
        }
        let notes = MeetingStore.notes(in: meeting.folder)
        let viewModel = NotesViewModel(model: self, folder: meeting.folder, record: record, generate: notes == nil)
        if let notes { viewModel.loadSavedNotes(notes) }
        windows.showNotes(viewModel)
    }

    func refreshRecentMeetings() {
        let root = AppPaths.meetingsFolder(settings)
        Task.detached(priority: .utility) { [weak self] in
            let found = MeetingStore.recent(in: root, limit: 10)
            await self?.setRecent(found)
        }
    }

    private func setRecent(_ meetings: [SavedMeeting]) {
        recentMeetings = meetings
    }

    // MARK: Connection test

    func testConnection() async {
        isTestingConnection = true
        connectionTest = nil
        defer { isTestingConnection = false }
        guard aiReady else {
            connectionTest = settings.provider == .claude ? "Add a Claude API key first." : aiModelStatus.text
            return
        }
        let builtIn = settings.provider == .builtIn
        let loaded = modelServer?.isRunning == true
        let request = ChatRequest(
            model: settings.model(for: .answer),
            instructions: "You are checking that a connection works.",
            user: "Reply with the single word OK.",
            maxTokens: 1_000,
            effort: settings.provider == .claude ? "low" : nil,
            fastMode: settings.provider == .claude && settings.fastAnswers
        )
        let started = Date()
        do {
            // Undertone's own model may need loading first, which takes longer the first time.
            let reply = try await makeClient().run(request, timeout: builtIn ? 300 : 30)
            let seconds = String(format: "%.1f", Date().timeIntervalSince(started))
            let fast = settings.provider == .claude && settings.fastAnswers && FeatureBlocks.shared.isBlocked("fast")
                ? " Fast mode is not available on this account, so normal speed is used." : ""
            let loading = builtIn && !loaded ? ", including loading it" : ""
            connectionTest = "Working: \(modelName(for: .answer)) replied \"\(TextTools.clip(reply.visibleText, to: 40))\" in \(seconds) s\(loading).\(fast)"
        } catch {
            connectionTest = error.localizedDescription
        }
    }

    // MARK: Helpers

    func showAlert(_ title: String, _ message: String) {
        NSApp.activate()
        let alert = NSAlert()
        alert.messageText = title
        alert.informativeText = message
        alert.alertStyle = .warning
        alert.runModal()
    }
}

/// When Undertone's own model was last asked something. Touched from any thread.
final class AIUse: @unchecked Sendable {
    private let lock = NSLock()
    private var last = Date()

    func touch() { lock.withLock { last = Date() } }

    var secondsSinceLastUse: TimeInterval { lock.withLock { Date().timeIntervalSince(last) } }
}
