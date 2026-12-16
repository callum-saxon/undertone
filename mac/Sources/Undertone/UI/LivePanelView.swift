import AppKit
import UndertoneCore
import SwiftUI

/// The live panel: answers and explanations at the top, newest first, a box
/// to ask your own question, and the last few lines of the transcript.
struct LivePanelView: View {
    @ObservedObject var session: MeetingSession
    @ObservedObject var model: AppModel
    @State private var question = ""
    @FocusState private var askFocused: Bool

    var body: some View {
        VStack(spacing: 0) {
            header
            askBox
            Divider().overlay(Theme.line)
            cardList
            Divider().overlay(Theme.line)
            LiveTranscriptView(session: session)
        }
        .background(Theme.ground)
        .foregroundStyle(Theme.ink)
        .environment(\.colorScheme, .dark)
    }

    // MARK: Header

    private var header: some View {
        HStack(spacing: 8) {
            Circle()
                .fill(session.phase == .recording ? Theme.recording : Theme.faint)
                .frame(width: 8, height: 8)
            Text(headerText)
                .font(.system(size: 13, weight: .semibold).monospacedDigit())
            Spacer()
            Button {
                session.answerNow()
            } label: {
                Text("Answer")
                    .font(.system(size: 12, weight: .semibold))
                    .padding(.horizontal, 10)
                    .padding(.vertical, 4)
                    .background(Capsule().fill(Theme.answer))
                    .foregroundStyle(Theme.ground)
            }
            .buttonStyle(.plain)
            .disabled(session.phase != .recording)
            .help("Answer the last question asked (\(KeyNames.describe(model.settings.shortcut(for: .answerNow))))")
            Button {
                Task { await model.stopMeeting() }
            } label: {
                Image(systemName: "stop.fill")
                    .font(.system(size: 11))
                    .frame(width: 24, height: 24)
            }
            .buttonStyle(.plain)
            .help("Stop and write notes")
        }
        .padding(.horizontal, 14)
        .padding(.top, 30) // room for the window's close button
        .padding(.bottom, 10)
    }

    private var headerText: String {
        switch session.phase {
        case .starting: return "Starting the speech model…"
        case .recording: return "\(session.mode.displayName) · \(TranscriptFormatter.clock(session.elapsed))"
        case .stopping: return "Finishing the transcript…"
        case .finished: return "Meeting saved"
        case .failed(let message): return message
        }
    }

    // MARK: Ask

    private var askBox: some View {
        HStack(spacing: 8) {
            TextField("Ask about the meeting or the company…", text: $question)
                .textFieldStyle(.plain)
                .font(.system(size: 13))
                .focused($askFocused)
                .onSubmit(ask)
            if !question.isEmpty {
                Button(action: ask) {
                    Image(systemName: "arrow.up.circle.fill")
                        .font(.system(size: 18))
                        .foregroundStyle(Theme.answer)
                }
                .buttonStyle(.plain)
            }
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 8)
        .background(RoundedRectangle(cornerRadius: 8).fill(Theme.raised))
        .padding(.horizontal, 14)
        .padding(.bottom, 12)
    }

    private func ask() {
        let text = question.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty else { return }
        session.answerNow(question: text)
        question = ""
    }

    // MARK: Cards

    private var cardList: some View {
        ScrollView {
            LazyVStack(alignment: .leading, spacing: 10) {
                if session.cards.isEmpty {
                    EmptyPanelHint(model: model)
                }
                ForEach(session.cards) { card in
                    CardView(card: card) { session.dismiss(card.id) }
                }
            }
            .padding(14)
        }
        .frame(maxHeight: .infinity)
    }
}

/// Shown before anything has happened.
struct EmptyPanelHint: View {
    @ObservedObject var model: AppModel

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text("Listening")
                .font(.system(size: 15, weight: .semibold))
            Text("When someone asks a question, a suggested answer appears here. Words you may not know are explained as they come up.")
                .font(.system(size: 13))
                .foregroundStyle(Theme.muted)
                .fixedSize(horizontal: false, vertical: true)
            Text("Press \(KeyNames.describe(model.settings.shortcut(for: .answerNow))) at any time for an answer to the last question.")
                .font(.system(size: 13))
                .foregroundStyle(Theme.muted)
                .fixedSize(horizontal: false, vertical: true)
        }
        .padding(.vertical, 8)
    }
}

/// One card: an answer, an explanation or a note.
struct CardView: View {
    let card: LiveCard
    var onDismiss: () -> Void

    var body: some View {
        HStack(alignment: .top, spacing: 0) {
            Rectangle()
                .fill(accent)
                .frame(width: 3)
            VStack(alignment: .leading, spacing: 6) {
                content
            }
            .padding(.horizontal, 12)
            .padding(.vertical, 10)
            Spacer(minLength: 0)
        }
        .background(RoundedRectangle(cornerRadius: 8).fill(Theme.raised))
        .clipShape(RoundedRectangle(cornerRadius: 8))
        .contextMenu {
            Button("Copy") { copy() }
            Button("Remove") { onDismiss() }
        }
    }

    private var accent: Color {
        switch card.kind {
        case .answer: return Theme.answer
        case .explainer, .glossary: return Theme.explain
        case .notice: return Theme.faint
        }
    }

    @ViewBuilder
    private var content: some View {
        switch card.kind {
        case .answer: answer
        case .explainer, .glossary: explanation
        case .notice: notice
        }
    }

    private var answer: some View {
        let parts = card.answerParts
        return VStack(alignment: .leading, spacing: 6) {
            Text(card.title)
                .font(.system(size: 12))
                .foregroundStyle(Theme.muted)
                .lineLimit(3)
            if parts.say.isEmpty && card.status == .streaming {
                Text("Thinking…")
                    .font(.system(size: 13))
                    .foregroundStyle(Theme.faint)
            } else if !parts.say.isEmpty {
                Text(parts.say)
                    .font(.system(size: 16, weight: .semibold))
                    .fixedSize(horizontal: false, vertical: true)
                    .textSelection(.enabled)
            }
            ForEach(Array(parts.points.enumerated()), id: \.offset) { _, point in
                HStack(alignment: .firstTextBaseline, spacing: 6) {
                    Text("•").foregroundStyle(Theme.answer)
                    Text(point)
                        .font(.system(size: 13))
                        .fixedSize(horizontal: false, vertical: true)
                        .textSelection(.enabled)
                }
            }
            if let check = parts.check, !check.isEmpty {
                Text(check)
                    .font(.system(size: 12).italic())
                    .foregroundStyle(Theme.muted)
                    .fixedSize(horizontal: false, vertical: true)
            }
            footer
        }
    }

    private var footer: some View {
        HStack(spacing: 8) {
            switch card.status {
            case .failed(let message):
                Text(message)
                    .font(.system(size: 12))
                    .foregroundStyle(.orange)
                    .fixedSize(horizontal: false, vertical: true)
            case .streaming:
                EmptyView()
            case .done:
                if let seconds = card.firstWordAfter {
                    Text(String(format: "First words in %.1f s", seconds))
                        .font(.system(size: 11))
                        .foregroundStyle(Theme.faint)
                }
                Spacer()
                Button("Copy") { copy() }
                    .buttonStyle(.plain)
                    .font(.system(size: 11, weight: .medium))
                    .foregroundStyle(Theme.muted)
            }
        }
    }

    private var explanation: some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(card.title)
                .font(.system(size: 14, weight: .semibold))
            Text(card.body)
                .font(.system(size: 13))
                .fixedSize(horizontal: false, vertical: true)
                .textSelection(.enabled)
            if !card.detail.isEmpty {
                Text(card.detail)
                    .font(.system(size: 12))
                    .foregroundStyle(Theme.muted)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
    }

    private var notice: some View {
        HStack(alignment: .top) {
            Text(card.title)
                .font(.system(size: 12))
                .foregroundStyle(Theme.muted)
                .fixedSize(horizontal: false, vertical: true)
            Spacer(minLength: 8)
            Button(action: onDismiss) {
                Image(systemName: "xmark")
                    .font(.system(size: 10, weight: .semibold))
                    .foregroundStyle(Theme.faint)
            }
            .buttonStyle(.plain)
            .help("Dismiss")
        }
    }

    private func copy() {
        let text: String
        switch card.kind {
        case .answer:
            let parts = card.answerParts
            var lines = [parts.say]
            lines += parts.points.map { "- \($0)" }
            if let check = parts.check { lines.append(check) }
            text = lines.filter { !$0.isEmpty }.joined(separator: "\n")
        case .explainer, .glossary:
            text = "\(card.title): \(card.body)" + (card.detail.isEmpty ? "" : "\n\(card.detail)")
        case .notice:
            text = card.title
        }
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(text, forType: .string)
    }
}

/// The last few lines of the transcript, with words still being heard in grey.
struct LiveTranscriptView: View {
    @ObservedObject var session: MeetingSession

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            let lines = session.transcript.last(4)
            if lines.isEmpty && session.volatile.isEmpty {
                Text(session.phase == .recording ? "Waiting for speech…" : " ")
                    .foregroundStyle(Theme.faint)
            }
            ForEach(lines) { segment in
                line(speaker: SpeakerNames().name(for: segment), color: Self.color(for: segment), text: segment.text, final: true)
            }
            ForEach(Speaker.allCases, id: \.self) { speaker in
                if let text = session.volatile[speaker], !text.isEmpty {
                    line(speaker: speaker.label, color: Theme.muted, text: text, final: false)
                }
            }
        }
        .font(.system(size: 12))
        .frame(maxWidth: .infinity, alignment: .leading)
        .frame(height: 112, alignment: .bottom)
        .clipped()
        .padding(.horizontal, 14)
        .padding(.vertical, 10)
    }

    /// One colour per voice, readable on the dark panel (the same as on Windows).
    private static let voiceColors: [Color] = [
        Color(red: 228 / 255, green: 114 / 255, blue: 225 / 255),
        Color(red: 245 / 255, green: 166 / 255, blue: 35 / 255),
        Color(red: 94 / 255, green: 214 / 255, blue: 160 / 255),
        Color(red: 255 / 255, green: 128 / 255, blue: 112 / 255),
        Color(red: 166 / 255, green: 148 / 255, blue: 255 / 255),
        Color(red: 93 / 255, green: 213 / 255, blue: 230 / 255),
        Color(red: 214 / 255, green: 206 / 255, blue: 98 / 255),
        Color(red: 240 / 255, green: 170 / 255, blue: 205 / 255),
    ]

    private static func color(for segment: Segment) -> Color {
        guard segment.speaker != .me, let voice = segment.voice, voice > 0 else { return Theme.muted }
        return voiceColors[(voice - 1) % voiceColors.count]
    }

    private func line(speaker: String, color: Color, text: String, final: Bool) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 6) {
            Text(speaker)
                .font(.system(size: 11, weight: .semibold))
                .foregroundStyle(color)
                .lineLimit(1)
                .frame(width: 64, alignment: .leading)
            Text(text)
                .foregroundStyle(final ? Theme.ink.opacity(0.85) : Theme.faint)
                .lineLimit(2)
        }
    }
}
