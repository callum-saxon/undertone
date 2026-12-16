import AppKit
import UndertoneCore
import Foundation
import PDFKit
import Security

/// Where things live on disk. Everything is plain files you can open:
///   ~/Documents/Undertone/Context   your notes about the company (Markdown, text, PDF, Word)
///   ~/Documents/Undertone/Meetings  one folder per meeting (transcript, notes, action plan)
enum AppPaths {
    static var root: URL {
        let documents = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask).first
            ?? URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent("Documents")
        return documents.appendingPathComponent("Undertone", isDirectory: true)
    }

    static func contextFolder(_ settings: UndertoneSettings) -> URL {
        if let path = settings.contextFolderPath, !path.isEmpty { return URL(fileURLWithPath: path, isDirectory: true) }
        return root.appendingPathComponent("Context", isDirectory: true)
    }

    static func meetingsFolder(_ settings: UndertoneSettings) -> URL {
        if let path = settings.meetingsFolderPath, !path.isEmpty { return URL(fileURLWithPath: path, isDirectory: true) }
        return root.appendingPathComponent("Meetings", isDirectory: true)
    }

    /// The starter files shipped inside the app. When running with
    /// `swift run` there is no app bundle, so the repository's own
    /// `context` folder is used instead.
    static var starterContext: URL? {
        let fm = FileManager.default
        if let bundled = Bundle.main.resourceURL?.appendingPathComponent("StarterContext", isDirectory: true),
           fm.fileExists(atPath: bundled.path) {
            return bundled
        }
        let repo = URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent() // Storage
            .deletingLastPathComponent() // Undertone
            .deletingLastPathComponent() // Sources
            .deletingLastPathComponent() // mac
            .deletingLastPathComponent() // repository
            .appendingPathComponent("context", isDirectory: true)
        return fm.fileExists(atPath: repo.path) ? repo : nil
    }

    /// Copies the starter files into the context folder the first time the app runs.
    @discardableResult
    static func seedContextIfNeeded(_ settings: UndertoneSettings) -> Bool {
        let folder = contextFolder(settings)
        guard !FileManager.default.fileExists(atPath: folder.path) else { return false }
        return copyStarterFiles(into: folder) > 0
    }

    /// Copies any starter file that is missing from `folder`. Never overwrites
    /// your own edits. Returns how many files were copied.
    @discardableResult
    static func copyStarterFiles(into folder: URL) -> Int {
        let fm = FileManager.default
        guard let starter = starterContext,
              let enumerator = fm.enumerator(at: starter, includingPropertiesForKeys: [.isRegularFileKey]) else { return 0 }
        try? fm.createDirectory(at: folder, withIntermediateDirectories: true)
        var copied = 0
        let base = starter.standardizedFileURL.path
        for case let url as URL in enumerator {
            guard (try? url.resourceValues(forKeys: [.isRegularFileKey]))?.isRegularFile == true else { continue }
            var relative = url.standardizedFileURL.path
            guard relative.hasPrefix(base) else { continue }
            relative = String(relative.dropFirst(base.count)).trimmingCharacters(in: CharacterSet(charactersIn: "/"))
            let target = folder.appendingPathComponent(relative)
            guard !fm.fileExists(atPath: target.path) else { continue }
            try? fm.createDirectory(at: target.deletingLastPathComponent(), withIntermediateDirectories: true)
            if (try? fm.copyItem(at: url, to: target)) != nil { copied += 1 }
        }
        return copied
    }
}

/// Settings are kept as JSON in the app's preferences.
enum SettingsStore {
    private static let key = "settings.v1"

    static func load() -> UndertoneSettings {
        guard let data = UserDefaults.standard.data(forKey: key),
              let settings = try? JSONDecoder().decode(UndertoneSettings.self, from: data) else {
            return UndertoneSettings()
        }
        return settings
    }

    static func save(_ settings: UndertoneSettings) {
        if let data = try? JSONEncoder().encode(settings) {
            UserDefaults.standard.set(data, forKey: key)
        }
    }
}

/// API keys live in the macOS Keychain, never in a file.
enum Keychain {
    static let service = "Undertone"
    static let anthropicAccount = "anthropic-api-key"
    static let localAccount = "local-api-key"

    static func read(_ account: String) -> String? {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account,
            kSecReturnData as String: true,
            kSecMatchLimit as String: kSecMatchLimitOne,
        ]
        var item: CFTypeRef?
        guard SecItemCopyMatching(query as CFDictionary, &item) == errSecSuccess,
              let data = item as? Data,
              let value = String(data: data, encoding: .utf8) else { return nil }
        return value
    }

    /// Saves the value, or deletes it when the value is empty.
    @discardableResult
    static func save(_ value: String, account: String) -> Bool {
        let base: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account,
        ]
        SecItemDelete(base as CFDictionary)
        let trimmed = value.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return true }
        var add = base
        add[kSecValueData as String] = Data(trimmed.utf8)
        add[kSecAttrLabel as String] = "Undertone (\(account))"
        return SecItemAdd(add as CFDictionary, nil) == errSecSuccess
    }
}

/// Reads your context folder. Besides Markdown and text, PDF, Word and
/// RTF files are read as plain text.
enum ContextStore {
    static let readers: [String: @Sendable (URL) -> String?] = [
        "pdf": { url in PDFDocument(url: url)?.string },
        "docx": { url in attributedText(url, type: .officeOpenXML) },
        "rtf": { url in attributedText(url, type: .rtf) },
    ]

    private static func attributedText(_ url: URL, type: NSAttributedString.DocumentType) -> String? {
        try? NSAttributedString(url: url, options: [.documentType: type], documentAttributes: nil).string
    }

    static func load(from folder: URL) -> ContextLibrary {
        ContextLibrary.load(from: folder, extraReaders: readers)
    }
}

/// A saved meeting, for the Recent meetings menu.
struct SavedMeeting: Identifiable, Sendable {
    var folder: URL
    var title: String
    var startedAt: Date
    var hasNotes: Bool
    var id: String { folder.path }
}

/// Saves meetings as plain files, one folder each:
///   transcript.md  the conversation, with times and who spoke
///   notes.md       summary, decisions and the action plan
///   meeting.json   everything, for the app to read back
enum MeetingStore {
    static let recordFile = "meeting.json"
    static let transcriptFile = "transcript.md"
    static let notesFile = "notes.md"

    static func createFolder(in root: URL, startedAt: Date) throws -> URL {
        let fm = FileManager.default
        try fm.createDirectory(at: root, withIntermediateDirectories: true)
        let name = MeetingNaming.folderName(startedAt: startedAt, title: nil)
        var folder = root.appendingPathComponent(name, isDirectory: true)
        var n = 2
        while fm.fileExists(atPath: folder.path) {
            folder = root.appendingPathComponent("\(name) \(n)", isDirectory: true)
            n += 1
        }
        try fm.createDirectory(at: folder, withIntermediateDirectories: true)
        return folder
    }

    static func save(_ record: MeetingRecord, to folder: URL) throws {
        try record.encoded().write(to: folder.appendingPathComponent(recordFile), options: .atomic)
        let markdown = TranscriptFormatter.markdown(
            title: record.title,
            startedAt: record.startedAt,
            duration: record.duration,
            segments: record.segments
        )
        try Data(markdown.utf8).write(to: folder.appendingPathComponent(transcriptFile), options: .atomic)
    }

    static func load(_ folder: URL) -> MeetingRecord? {
        guard let data = try? Data(contentsOf: folder.appendingPathComponent(recordFile)) else { return nil }
        return try? MeetingRecord.decode(data)
    }

    static func notes(in folder: URL) -> String? {
        try? String(contentsOf: folder.appendingPathComponent(notesFile), encoding: .utf8)
    }

    static func saveNotes(_ markdown: String, to folder: URL) throws {
        try Data(markdown.utf8).write(to: folder.appendingPathComponent(notesFile), options: .atomic)
    }

    /// Renames "2026-12-16 10.15 Meeting" to "2026-12-16 10.15 Pipeline review".
    /// Returns the folder's new location (or the old one if renaming failed).
    static func rename(_ folder: URL, startedAt: Date, title: String) -> URL {
        let fm = FileManager.default
        let name = MeetingNaming.folderName(startedAt: startedAt, title: title)
        guard name != folder.lastPathComponent else { return folder }
        let target = folder.deletingLastPathComponent().appendingPathComponent(name, isDirectory: true)
        guard !fm.fileExists(atPath: target.path) else { return folder }
        do {
            try fm.moveItem(at: folder, to: target)
            return target
        } catch {
            return folder
        }
    }

    static func recent(in root: URL, limit: Int = 10) -> [SavedMeeting] {
        let fm = FileManager.default
        guard let folders = try? fm.contentsOfDirectory(at: root, includingPropertiesForKeys: [.isDirectoryKey],
                                                         options: [.skipsHiddenFiles]) else { return [] }
        // Folder names start with the date, so the newest sort last.
        let newestFirst = folders.sorted { $0.lastPathComponent > $1.lastPathComponent }.prefix(limit * 3)
        var meetings: [SavedMeeting] = []
        for folder in newestFirst {
            guard let record = load(folder) else { continue }
            let hasNotes = fm.fileExists(atPath: folder.appendingPathComponent(notesFile).path)
            meetings.append(SavedMeeting(folder: folder, title: record.title, startedAt: record.startedAt, hasNotes: hasNotes))
        }
        return Array(meetings.sorted { $0.startedAt > $1.startedAt }.prefix(limit))
    }
}
