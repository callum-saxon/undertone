import AppKit
import Carbon.HIToolbox
import UndertoneCore

/// System-wide keyboard shortcuts through the Carbon hot key API. They
/// work from any app and need no Accessibility permission.
@MainActor
final class HotKeyCenter {
    static let shared = HotKeyCenter()

    /// Called on the main thread when a shortcut is pressed.
    var onAction: ((ShortcutAction) -> Void)?

    private var refs: [ShortcutAction: EventHotKeyRef] = [:]
    private var handler: EventHandlerRef?
    private static let signature: OSType = 0x554E_4454 // "UNDT"

    private init() {}

    private func installHandlerIfNeeded() {
        guard handler == nil else { return }
        var spec = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
        InstallEventHandler(GetApplicationEventTarget(), hotKeyPressed, 1, &spec, nil, &handler)
    }

    fileprivate func fire(_ number: UInt32) {
        let all = ShortcutAction.allCases
        let index = Int(number) - 1
        guard all.indices.contains(index) else { return }
        onAction?(all[index])
    }

    /// Registers the shortcuts. Returns the actions whose shortcut could not
    /// be registered (usually because another app already uses it).
    @discardableResult
    func register(_ shortcuts: [ShortcutAction: Shortcut]) -> [ShortcutAction] {
        installHandlerIfNeeded()
        unregisterAll()
        var failed: [ShortcutAction] = []
        for (index, action) in ShortcutAction.allCases.enumerated() {
            guard let shortcut = shortcuts[action] else { continue }
            let id = EventHotKeyID(signature: Self.signature, id: UInt32(index + 1))
            var ref: EventHotKeyRef?
            let status = RegisterEventHotKey(shortcut.keyCode, shortcut.modifiers, id, GetApplicationEventTarget(), 0, &ref)
            if status == noErr, let ref {
                refs[action] = ref
            } else {
                failed.append(action)
            }
        }
        return failed
    }

    func unregisterAll() {
        for ref in refs.values { UnregisterEventHotKey(ref) }
        refs.removeAll()
    }
}

/// Called by macOS (through Carbon) when a registered shortcut is pressed.
private func hotKeyPressed(_ next: EventHandlerCallRef?, _ event: EventRef?, _ userData: UnsafeMutableRawPointer?) -> OSStatus {
    guard let event else { return OSStatus(eventNotHandledErr) }
    var id = EventHotKeyID()
    let status = GetEventParameter(
        event,
        EventParamName(kEventParamDirectObject),
        EventParamType(typeEventHotKeyID),
        nil,
        MemoryLayout<EventHotKeyID>.size,
        nil,
        &id
    )
    guard status == noErr else { return status }
    let number = id.id
    DispatchQueue.main.async {
        MainActor.assumeIsolated { HotKeyCenter.shared.fire(number) }
    }
    return noErr
}

/// Turns key codes into names people can read, such as ⌃⌥R.
enum KeyNames {
    private static let names: [UInt32: String] = [
        0x00: "A", 0x0B: "B", 0x08: "C", 0x02: "D", 0x0E: "E", 0x03: "F", 0x05: "G", 0x04: "H",
        0x22: "I", 0x26: "J", 0x28: "K", 0x25: "L", 0x2E: "M", 0x2D: "N", 0x1F: "O", 0x23: "P",
        0x0C: "Q", 0x0F: "R", 0x01: "S", 0x11: "T", 0x20: "U", 0x09: "V", 0x0D: "W", 0x07: "X",
        0x10: "Y", 0x06: "Z",
        0x1D: "0", 0x12: "1", 0x13: "2", 0x14: "3", 0x15: "4", 0x17: "5", 0x16: "6", 0x1A: "7",
        0x1C: "8", 0x19: "9",
        0x31: "Space", 0x24: "Return", 0x30: "Tab", 0x35: "Esc", 0x33: "Delete",
        0x7A: "F1", 0x78: "F2", 0x63: "F3", 0x76: "F4", 0x60: "F5", 0x61: "F6", 0x62: "F7",
        0x64: "F8", 0x65: "F9", 0x6D: "F10", 0x67: "F11", 0x6F: "F12",
        0x7B: "←", 0x7C: "→", 0x7D: "↓", 0x7E: "↑",
        0x18: "=", 0x1B: "-", 0x21: "[", 0x1E: "]", 0x29: ";", 0x27: "'", 0x2B: ",", 0x2F: ".",
        0x2C: "/", 0x2A: "\\", 0x32: "`",
    ]

    static func key(_ code: UInt32) -> String { names[code] ?? "Key \(code)" }

    static func modifiers(_ mods: UInt32) -> String {
        var s = ""
        if mods & Shortcut.control != 0 { s += "⌃" }
        if mods & Shortcut.option != 0 { s += "⌥" }
        if mods & Shortcut.shift != 0 { s += "⇧" }
        if mods & Shortcut.command != 0 { s += "⌘" }
        return s
    }

    static func describe(_ shortcut: Shortcut) -> String {
        modifiers(shortcut.modifiers) + key(shortcut.keyCode)
    }

    /// The single character a menu shows for this shortcut, if it has one.
    static func menuKey(_ shortcut: Shortcut) -> String? {
        let name = key(shortcut.keyCode)
        return name.count == 1 ? name.lowercased() : nil
    }

    static func menuModifiers(_ shortcut: Shortcut) -> NSEvent.ModifierFlags {
        var flags: NSEvent.ModifierFlags = []
        if shortcut.modifiers & Shortcut.control != 0 { flags.insert(.control) }
        if shortcut.modifiers & Shortcut.option != 0 { flags.insert(.option) }
        if shortcut.modifiers & Shortcut.shift != 0 { flags.insert(.shift) }
        if shortcut.modifiers & Shortcut.command != 0 { flags.insert(.command) }
        return flags
    }

    /// From a key press in the shortcut recorder.
    static func shortcut(from event: NSEvent) -> Shortcut? {
        var mods: UInt32 = 0
        let flags = event.modifierFlags
        if flags.contains(.control) { mods |= Shortcut.control }
        if flags.contains(.option) { mods |= Shortcut.option }
        if flags.contains(.shift) { mods |= Shortcut.shift }
        if flags.contains(.command) { mods |= Shortcut.command }
        let code = UInt32(event.keyCode)
        let isFunctionKey = (0x60...0x7A).contains(code) && key(code).hasPrefix("F")
        // A shortcut needs Control, Option or Command, unless it is a function key.
        guard mods & (Shortcut.control | Shortcut.option | Shortcut.command) != 0 || isFunctionKey else { return nil }
        return Shortcut(keyCode: code, modifiers: mods)
    }
}
