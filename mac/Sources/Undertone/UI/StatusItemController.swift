import AppKit
import UndertoneCore

/// A menu item that runs a closure.
final class ActionMenuItem: NSMenuItem {
    private let handler: () -> Void

    init(_ title: String, key: String = "", modifiers: NSEvent.ModifierFlags = [.command], handler: @escaping () -> Void) {
        self.handler = handler
        super.init(title: title, action: #selector(run), keyEquivalent: key)
        keyEquivalentModifierMask = modifiers
        target = self
    }

    @available(*, unavailable)
    required init(coder: NSCoder) {
        fatalError("init(coder:) is not used")
    }

    @objc private func run() { handler() }
}

/// The waveform icon in the menu bar, and its menu.
@MainActor
final class StatusItemController: NSObject, NSMenuDelegate {
    private unowned let model: AppModel
    private let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
    private let menu = NSMenu()

    init(model: AppModel) {
        self.model = model
        super.init()
        menu.delegate = self
        menu.autoenablesItems = false
        item.menu = menu
        refresh()
    }

    /// Updates the icon: a waveform when idle, a red dot and the time while recording.
    func refresh() {
        guard let button = item.button else { return }
        if let session = model.session, session.isActive {
            let image = NSImage(systemSymbolName: "record.circle.fill", accessibilityDescription: "Recording")
            let config = NSImage.SymbolConfiguration(paletteColors: [.systemRed])
            button.image = image?.withSymbolConfiguration(config)
            button.imagePosition = .imageLeading
            button.title = " " + TranscriptFormatter.clock(session.elapsed)
            button.font = NSFont.monospacedDigitSystemFont(ofSize: NSFont.systemFontSize, weight: .regular)
        } else {
            let image = NSImage(systemSymbolName: "waveform", accessibilityDescription: "Undertone")
            image?.isTemplate = true
            button.image = image
            button.title = ""
            button.imagePosition = .imageOnly
        }
    }

    func menuNeedsUpdate(_ menu: NSMenu) {
        menu.removeAllItems()
        let settings = model.settings
        let toggleShortcut = settings.shortcut(for: .toggleRecording)

        if let session = model.session, session.isActive {
            let header = NSMenuItem(title: "Recording \(session.mode.displayName.lowercased()) · \(TranscriptFormatter.clock(session.elapsed))", action: nil, keyEquivalent: "")
            header.isEnabled = false
            menu.addItem(header)
            menu.addItem(shortcutItem("Stop and write notes", toggleShortcut) { [weak self] in
                Task { await self?.model.stopMeeting() }
            })
            menu.addItem(shortcutItem("Answer the last question", settings.shortcut(for: .answerNow)) { [weak self] in
                self?.model.perform(.answerNow)
            })
            menu.addItem(shortcutItem(model.windows.isPanelVisible ? "Hide live panel" : "Show live panel",
                                      settings.shortcut(for: .togglePanel)) { [weak self] in
                self?.model.perform(.togglePanel)
            })
        } else {
            let online = shortcutItem("Start online meeting", settings.lastMode == .online ? toggleShortcut : nil) { [weak self] in
                self?.model.startMeeting(.online)
            }
            let inPerson = shortcutItem("Start in-person meeting", settings.lastMode == .inPerson ? toggleShortcut : nil) { [weak self] in
                self?.model.startMeeting(.inPerson)
            }
            menu.addItem(online)
            menu.addItem(inPerson)
            let hint = NSMenuItem(title: "Online records your mic and the call's sound", action: nil, keyEquivalent: "")
            hint.isEnabled = false
            menu.addItem(hint)
        }

        menu.addItem(.separator())

        let recent = NSMenuItem(title: "Recent meetings", action: nil, keyEquivalent: "")
        let submenu = NSMenu()
        if model.recentMeetings.isEmpty {
            let none = NSMenuItem(title: "No meetings yet", action: nil, keyEquivalent: "")
            none.isEnabled = false
            submenu.addItem(none)
        } else {
            let formatter = DateFormatter()
            formatter.dateFormat = "d MMM, HH:mm"
            for meeting in model.recentMeetings {
                let title = "\(formatter.string(from: meeting.startedAt))  \(meeting.title)"
                submenu.addItem(ActionMenuItem(title) { [weak self] in self?.model.openMeeting(meeting) })
            }
        }
        recent.submenu = submenu
        menu.addItem(recent)
        menu.addItem(ActionMenuItem("Open meetings folder") { [weak self] in
            guard let self else { return }
            let folder = AppPaths.meetingsFolder(self.model.settings)
            try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
            NSWorkspace.shared.open(folder)
        })
        menu.addItem(ActionMenuItem("Open context folder") { [weak self] in
            guard let self else { return }
            let folder = AppPaths.contextFolder(self.model.settings)
            try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
            NSWorkspace.shared.open(folder)
        })

        menu.addItem(.separator())
        menu.addItem(ActionMenuItem("Settings…", key: ",") { [weak self] in self?.model.windows.showSettings() })
        menu.addItem(ActionMenuItem("Quit Undertone", key: "q") {
            NSApp.terminate(nil)
        })
    }

    private func shortcutItem(_ title: String, _ shortcut: Shortcut?, handler: @escaping () -> Void) -> NSMenuItem {
        guard let shortcut, let key = KeyNames.menuKey(shortcut) else {
            return ActionMenuItem(title, modifiers: [], handler: handler)
        }
        return ActionMenuItem(title, key: key, modifiers: KeyNames.menuModifiers(shortcut), handler: handler)
    }
}
