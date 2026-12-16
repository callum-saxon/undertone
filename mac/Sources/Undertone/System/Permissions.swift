import AppKit
import AVFoundation
import CoreGraphics
import Foundation

/// The two macOS permissions the app needs.
enum PermissionState: Equatable {
    case granted
    case denied
    case notAsked

    var text: String {
        switch self {
        case .granted: return "Allowed"
        case .denied: return "Not allowed"
        case .notAsked: return "Not asked yet"
        }
    }
}

enum Permissions {
    // MARK: Microphone

    static var microphone: PermissionState {
        switch AVCaptureDevice.authorizationStatus(for: .audio) {
        case .authorized: return .granted
        case .notDetermined: return .notAsked
        default: return .denied
        }
    }

    static func requestMicrophone() async -> Bool {
        if microphone == .granted { return true }
        return await AVCaptureDevice.requestAccess(for: .audio)
    }

    // MARK: Computer audio (Screen & System Audio Recording)

    /// macOS only says yes or no here; "no" also covers "not asked yet".
    static var screenAndSystemAudio: PermissionState {
        CGPreflightScreenCaptureAccess() ? .granted : .notAsked
    }

    /// Shows the system prompt the first time. After that macOS only lets
    /// you change it in System Settings, and the app must be reopened.
    @discardableResult
    static func requestScreenAndSystemAudio() -> Bool {
        CGRequestScreenCaptureAccess()
    }

    // MARK: System Settings

    enum Pane: String {
        case microphone = "Privacy_Microphone"
        case screenRecording = "Privacy_ScreenCapture"
    }

    static func openSystemSettings(_ pane: Pane) {
        if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?\(pane.rawValue)") {
            NSWorkspace.shared.open(url)
        }
    }
}
