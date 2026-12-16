import AppKit

// `Undertone --self-test` (and the other self-test flags) check the
// app without opening any windows. Used by the GitHub build.
if SelfTest.isRequested(CommandLine.arguments) {
    SelfTest.runAndExit(CommandLine.arguments)
}

MainActor.assumeIsolated {
    let app = NSApplication.shared
    let delegate = AppDelegate()
    app.delegate = delegate
    // A menu bar app: no Dock icon.
    app.setActivationPolicy(.accessory)
    withExtendedLifetime(delegate) {
        app.run()
    }
}
