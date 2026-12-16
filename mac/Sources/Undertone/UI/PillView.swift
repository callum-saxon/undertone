import UndertoneCore
import SwiftUI

/// A small palette, used plainly: flat fills, no gradients or glows.
enum Theme {
    static let ground = Color(red: 10 / 255, green: 9 / 255, blue: 24 / 255)
    static let raised = Color(red: 24 / 255, green: 23 / 255, blue: 44 / 255)
    static let ink = Color(red: 236 / 255, green: 235 / 255, blue: 246 / 255)
    static let muted = ink.opacity(0.64)
    static let faint = ink.opacity(0.4)
    static let line = ink.opacity(0.12)
    /// Answers.
    static let answer = Color(red: 79 / 255, green: 175 / 255, blue: 248 / 255)
    /// Words explained.
    static let explain = Color(red: 228 / 255, green: 114 / 255, blue: 225 / 255)
    static let recording = Color(red: 1, green: 0.29, blue: 0.25)
}

/// The small floating bar shown while recording, like a dictation pill.
struct PillView: View {
    @ObservedObject var session: MeetingSession
    let model: AppModel

    var body: some View {
        HStack(spacing: 10) {
            Circle()
                .fill(dotColor)
                .frame(width: 9, height: 9)
            Text(statusText)
                .font(.system(size: 13, weight: .medium).monospacedDigit())
                .foregroundStyle(Theme.ink)
                .lineLimit(1)
            HStack(spacing: 6) {
                LevelBars(level: session.levels[session.mode.microphoneSpeaker] ?? 0)
                    .help(session.mode == .online ? "Your microphone" : "The room")
                if session.mode == .online {
                    LevelBars(level: session.levels[.them] ?? 0)
                        .help("The call's sound")
                }
            }
            Spacer(minLength: 0)
            Button { model.perform(.answerNow) } label: {
                Image(systemName: "text.bubble")
            }
            .help("Answer the last question (\(shortcutText(.answerNow)))")
            Button { model.perform(.togglePanel) } label: {
                Image(systemName: "sidebar.right")
            }
            .help("Show or hide the live panel (\(shortcutText(.togglePanel)))")
            Button { Task { await model.stopMeeting() } } label: {
                Image(systemName: "stop.fill")
            }
            .help("Stop and write notes (\(shortcutText(.toggleRecording)))")
        }
        .buttonStyle(PillButtonStyle())
        .padding(.horizontal, 14)
        .frame(width: 268, height: 44)
        .background(
            Capsule()
                .fill(Theme.ground.opacity(0.95))
                .gesture(WindowDragGesture())
        )
        .overlay(Capsule().strokeBorder(Theme.line))
    }

    private var dotColor: Color {
        switch session.phase {
        case .recording: return Theme.recording
        case .failed: return .orange
        default: return Theme.faint
        }
    }

    private var statusText: String {
        switch session.phase {
        case .starting: return "Starting…"
        case .recording: return TranscriptFormatter.clock(session.elapsed)
        case .stopping: return "Finishing…"
        case .finished: return "Saved"
        case .failed: return "Stopped"
        }
    }

    private func shortcutText(_ action: ShortcutAction) -> String {
        KeyNames.describe(model.settings.shortcut(for: action))
    }
}

/// Four small bars that show how loud a source is.
struct LevelBars: View {
    var level: Float

    var body: some View {
        HStack(alignment: .center, spacing: 2) {
            ForEach(0..<4, id: \.self) { index in
                RoundedRectangle(cornerRadius: 1)
                    .fill(Float(index) < level * 5 ? Theme.ink : Theme.ink.opacity(0.22))
                    .frame(width: 3, height: CGFloat(6 + index * 3))
            }
        }
        .frame(height: 16)
        .animation(.linear(duration: 0.08), value: level)
    }
}

struct PillButtonStyle: ButtonStyle {
    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .font(.system(size: 13, weight: .medium))
            .foregroundStyle(Theme.ink.opacity(configuration.isPressed ? 0.5 : 0.85))
            .frame(width: 24, height: 24)
            .contentShape(Rectangle())
    }
}
