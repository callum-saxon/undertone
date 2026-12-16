import AppKit
import SwiftUI

/// A panel that floats above other apps (including full-screen Zoom or
/// Teams) and does not take focus from them when clicked.
final class FloatingPanel: NSPanel {
    var allowsKey = true
    override var canBecomeKey: Bool { allowsKey }
    override var canBecomeMain: Bool { false }
}

/// A hosting view that reacts to the first click, even when its window is
/// not the active one.
final class FirstClickHostingView<Content: View>: NSHostingView<Content> {
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
}

/// Opens, places and closes the app's windows.
@MainActor
final class WindowManager: NSObject, NSWindowDelegate {
    private unowned let model: AppModel
    private var pill: FloatingPanel?
    private var panel: FloatingPanel?
    private var panelSessionID: UUID?
    private var settingsWindow: NSWindow?
    private var notesWindows: [ObjectIdentifier: (window: NSWindow, viewModel: NotesViewModel)] = [:]

    init(model: AppModel) {
        self.model = model
    }

    // MARK: Recording pill

    func showPill(for session: MeetingSession) {
        let view = PillView(session: session, model: model)
        let size = NSSize(width: 268, height: 44)
        let pill = self.pill ?? makeFloatingPanel(size: size, titled: false)
        pill.allowsKey = false
        pill.contentView = FirstClickHostingView(rootView: view)
        pill.setContentSize(size)
        if self.pill == nil, let screen = NSScreen.main {
            let frame = screen.visibleFrame
            pill.setFrameOrigin(NSPoint(x: frame.midX - size.width / 2, y: frame.minY + 28))
        }
        self.pill = pill
        applyScreenSharingSetting()
        pill.orderFrontRegardless()
    }

    // MARK: Live panel

    func showPanel(for session: MeetingSession) {
        let panel = self.panel ?? makeLivePanel()
        if panelSessionID != session.id {
            panel.contentView = FirstClickHostingView(rootView: LivePanelView(session: session, model: model))
            panelSessionID = session.id
        }
        self.panel = panel
        applyScreenSharingSetting()
        panel.orderFrontRegardless()
    }

    func togglePanel(for session: MeetingSession) {
        if let panel, panel.isVisible, panelSessionID == session.id {
            panel.orderOut(nil)
        } else {
            showPanel(for: session)
        }
    }

    var isPanelVisible: Bool { panel?.isVisible == true }

    /// Closes the pill and the panel when a meeting ends.
    func closeMeetingWindows() {
        pill?.orderOut(nil)
        pill?.contentView = nil
        panel?.orderOut(nil)
        panel?.contentView = nil
        panelSessionID = nil
    }

    /// Keeps the pill and panel out of screen shares and recordings when
    /// that setting is on (most sharing apps respect this; test it once).
    func applyScreenSharingSetting() {
        let sharing: NSWindow.SharingType = model.settings.hideFromScreenSharing ? .none : .readOnly
        pill?.sharingType = sharing
        panel?.sharingType = sharing
    }

    private func makeFloatingPanel(size: NSSize, titled: Bool) -> FloatingPanel {
        var style: NSWindow.StyleMask = [.nonactivatingPanel, .borderless]
        if titled { style = [.nonactivatingPanel, .titled, .closable, .resizable, .fullSizeContentView] }
        let panel = FloatingPanel(contentRect: NSRect(origin: .zero, size: size), styleMask: style,
                                  backing: .buffered, defer: false)
        panel.level = .floating
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .ignoresCycle]
        panel.hidesOnDeactivate = false
        panel.isReleasedWhenClosed = false
        panel.isFloatingPanel = true
        panel.becomesKeyOnlyIfNeeded = true
        if !titled {
            panel.isOpaque = false
            panel.backgroundColor = .clear
            panel.hasShadow = true
            panel.isMovableByWindowBackground = true
        }
        return panel
    }

    private func makeLivePanel() -> FloatingPanel {
        let size = NSSize(width: 400, height: 640)
        let panel = makeFloatingPanel(size: size, titled: true)
        panel.title = "Undertone"
        panel.titlebarAppearsTransparent = true
        panel.titleVisibility = .hidden
        panel.isMovableByWindowBackground = true
        panel.backgroundColor = NSColor(Theme.ground)
        panel.appearance = NSAppearance(named: .darkAqua)
        panel.minSize = NSSize(width: 320, height: 360)
        panel.setFrameAutosaveName("LivePanel")
        if !panel.setFrameUsingName("LivePanel"), let screen = NSScreen.main {
            let frame = screen.visibleFrame
            panel.setFrame(NSRect(x: frame.maxX - size.width - 24, y: frame.maxY - size.height - 24,
                                  width: size.width, height: size.height), display: false)
        }
        return panel
    }

    // MARK: Settings

    func showSettings() {
        if settingsWindow == nil {
            let window = NSWindow(
                contentRect: NSRect(x: 0, y: 0, width: 640, height: 600),
                styleMask: [.titled, .closable, .miniaturizable, .resizable],
                backing: .buffered,
                defer: false
            )
            window.title = "Undertone Settings"
            window.isReleasedWhenClosed = false
            window.contentViewController = NSHostingController(rootView: SettingsView(model: model))
            window.setContentSize(NSSize(width: 640, height: 600))
            window.center()
            settingsWindow = window
        }
        model.refreshPermissions()
        NSApp.activate()
        settingsWindow?.makeKeyAndOrderFront(nil)
    }

    // MARK: Notes

    func showNotes(_ viewModel: NotesViewModel) {
        // One window per meeting folder.
        if let existing = notesWindows.values.first(where: { $0.viewModel.folder == viewModel.folder }) {
            NSApp.activate()
            existing.window.makeKeyAndOrderFront(nil)
            return
        }
        let window = NSWindow(
            contentRect: NSRect(x: 0, y: 0, width: 720, height: 760),
            styleMask: [.titled, .closable, .miniaturizable, .resizable],
            backing: .buffered,
            defer: false
        )
        window.title = viewModel.record.title
        window.isReleasedWhenClosed = false
        window.contentViewController = NSHostingController(rootView: NotesView(viewModel: viewModel))
        window.setContentSize(NSSize(width: 720, height: 760))
        window.center()
        window.delegate = self
        notesWindows[ObjectIdentifier(window)] = (window, viewModel)
        viewModel.onTitleChange = { [weak window] title in window?.title = title }
        NSApp.activate()
        window.makeKeyAndOrderFront(nil)
    }

    func windowWillClose(_ notification: Notification) {
        guard let window = notification.object as? NSWindow else { return }
        notesWindows[ObjectIdentifier(window)] = nil
    }
}
