import AppKit
import UndertoneCore
import SwiftUI

/// Writes the notes and action plan for one meeting and keeps them on disk.
@MainActor
final class NotesViewModel: ObservableObject {
    enum State: Equatable {
        case idle
        case writing
        case done
        case failed(String)
    }

    @Published private(set) var folder: URL
    @Published private(set) var record: MeetingRecord
    @Published private(set) var notes = ""
    @Published private(set) var state: State = .idle
    var onTitleChange: ((String) -> Void)?

    private unowned let model: AppModel
    private var task: Task<Void, Never>?

    init(model: AppModel, folder: URL, record: MeetingRecord, generate: Bool) {
        self.model = model
        self.folder = folder
        self.record = record
        if generate {
            // Start on the next turn of the run loop, once the window is up.
            DispatchQueue.main.async { MainActor.assumeIsolated { self.generate() } }
        }
    }

    func loadSavedNotes(_ markdown: String) {
        notes = markdown
        state = .done
    }

    var transcriptMarkdown: String {
        TranscriptFormatter.markdown(title: record.title, startedAt: record.startedAt,
                                     duration: record.duration, segments: record.segments)
    }

    var modelName: String { model.modelName(for: .notes) }

    /// Shown after the notes are written: where they were saved.
    @Published private(set) var savedTo = "Saved in the meeting folder."

    /// Asks the model for the summary, decisions and action plan.
    func generate() {
        task?.cancel()
        guard !record.segments.isEmpty else {
            notes = "# Meeting\n\nNo speech was transcribed, so there is nothing to summarise. Check that the microphone (and, for online meetings, Screen & System Audio Recording) is allowed in System Settings.\n"
            state = .done
            return
        }
        guard model.aiReady else {
            state = .failed(model.aiNotReadyMessage)
            return
        }

        notes = ""
        state = .writing
        let factory = RequestFactory(settings: model.settings, library: model.library)
        let request = factory.notes(transcript: Transcript(segments: record.segments),
                                    startedAt: record.startedAt, mode: record.mode)
        let client = model.makeClient()
        // A model on this computer reads a long transcript more slowly than Claude.
        let timeout: TimeInterval = model.settings.provider.isLocal ? 1_200 : 300
        let owner = model
        owner.beginNotes()
        task = Task { [weak self] in
            defer { owner.endNotes() }
            do {
                let reply = try await client.run(request, timeout: timeout) { [weak self] text in
                    if !Task.isCancelled { self?.notes += text }
                }
                if Task.isCancelled { return }
                self?.finish(ModelText.visible(reply.text), model: reply.model)
            } catch {
                // Cancelled because "Write again" started a new run.
                if Task.isCancelled { return }
                self?.state = .failed(error.localizedDescription)
            }
        }
    }

    private func finish(_ markdown: String, model modelName: String) {
        notes = markdown
        state = .done
        if let title = MeetingNaming.title(fromNotes: markdown) {
            record.title = title
            folder = MeetingStore.rename(folder, startedAt: record.startedAt, title: title)
            onTitleChange?(title)
        }
        record.notesModel = modelName
        try? MeetingStore.save(record, to: folder)
        try? MeetingStore.saveNotes(markdown, to: folder)
        savedTo = "Saved in the meeting folder."
        if model.settings.addMeetingsToContext,
           (try? ContextJournalStore.save(in: AppPaths.contextFolder(model.settings), record: record, notes: markdown,
                                          settings: model.settings)) != nil {
            // Undertone's own section of the company context, so later meetings can draw on this one.
            savedTo = "Saved in the meeting folder and added to the company context."
            model.reloadContext()
        }
        model.refreshRecentMeetings()
    }

    func copyNotes() {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(ModelText.visible(notes), forType: .string)
    }

    /// Just the action plan section, as a checklist.
    func copyActionPlan() {
        var lines: [String] = []
        var inPlan = false
        for line in notes.components(separatedBy: .newlines) {
            let trimmed = line.trimmingCharacters(in: .whitespaces)
            if trimmed.hasPrefix("## ") {
                inPlan = trimmed.lowercased().contains("action")
                continue
            }
            if inPlan && !trimmed.isEmpty { lines.append(line) }
        }
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(lines.isEmpty ? ModelText.visible(notes) : lines.joined(separator: "\n"), forType: .string)
    }

    func copyTranscript() {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(transcriptMarkdown, forType: .string)
    }

    func openFolder() {
        NSWorkspace.shared.open(folder)
    }
}

/// The notes window: notes and action plan, or the full transcript.
struct NotesView: View {
    @ObservedObject var viewModel: NotesViewModel
    @State private var tab = 0

    var body: some View {
        VStack(spacing: 0) {
            toolbar
            Divider()
            ScrollView {
                VStack(alignment: .leading, spacing: 0) {
                    if tab == 0 {
                        notesBody
                    } else {
                        MarkdownView(markdown: viewModel.transcriptMarkdown)
                    }
                }
                .padding(28)
                .frame(maxWidth: 760, alignment: .leading)
                .frame(maxWidth: .infinity)
            }
        }
        .frame(minWidth: 520, minHeight: 480)
    }

    private var toolbar: some View {
        HStack(spacing: 12) {
            Picker("", selection: $tab) {
                Text("Notes and actions").tag(0)
                Text("Transcript").tag(1)
            }
            .pickerStyle(.segmented)
            .labelsHidden()
            .frame(width: 260)
            Spacer()
            statusText
            Menu("Copy") {
                Button("Notes") { viewModel.copyNotes() }
                Button("Action plan") { viewModel.copyActionPlan() }
                Button("Transcript") { viewModel.copyTranscript() }
            }
            .menuStyle(.button)
            .fixedSize()
            Button("Open folder") { viewModel.openFolder() }
            Button(viewModel.state == .writing ? "Writing…" : "Write again") { viewModel.generate() }
                .disabled(viewModel.state == .writing)
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 10)
    }

    @ViewBuilder
    private var statusText: some View {
        switch viewModel.state {
        case .writing:
            HStack(spacing: 6) {
                ProgressView().controlSize(.small)
                Text("Writing with \(viewModel.modelName)")
                    .font(.callout)
                    .foregroundStyle(.secondary)
            }
        case .failed:
            Text("Could not write the notes")
                .font(.callout)
                .foregroundStyle(.orange)
        case .done:
            Text(viewModel.savedTo)
                .font(.callout)
                .foregroundStyle(.secondary)
                .lineLimit(1)
        default:
            EmptyView()
        }
    }

    @ViewBuilder
    private var notesBody: some View {
        if case .failed(let message) = viewModel.state {
            Text(message)
                .foregroundStyle(.orange)
                .padding(.bottom, 16)
                .fixedSize(horizontal: false, vertical: true)
        }
        if viewModel.notes.isEmpty && viewModel.state == .writing {
            Text("Reading the transcript…")
                .foregroundStyle(.secondary)
        } else {
            MarkdownView(markdown: ModelText.visible(viewModel.notes))
        }
    }
}

/// Simple Markdown: headings, paragraphs, bullets, numbered lists and
/// checkboxes, with **bold** and *italic* inside lines.
struct MarkdownView: View {
    let markdown: String

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            ForEach(Array(MarkdownText.blocks(markdown).enumerated()), id: \.offset) { _, block in
                view(for: block)
            }
        }
        .textSelection(.enabled)
        .frame(maxWidth: .infinity, alignment: .leading)
    }

    @ViewBuilder
    private func view(for block: MarkdownBlock) -> some View {
        switch block {
        case .heading(let level, let text):
            inline(text)
                .font(headingFont(level))
                .padding(.top, level == 1 ? 0 : 10)
        case .paragraph(let text):
            inline(text)
                .fixedSize(horizontal: false, vertical: true)
        case .bullet(let text, let indent):
            HStack(alignment: .firstTextBaseline, spacing: 8) {
                Text("•").foregroundStyle(.secondary)
                inline(text).fixedSize(horizontal: false, vertical: true)
            }
            .padding(.leading, CGFloat(indent) * 18)
        case .task(let text, let done, let indent):
            HStack(alignment: .firstTextBaseline, spacing: 8) {
                Image(systemName: done ? "checkmark.square" : "square")
                    .foregroundStyle(.secondary)
                inline(text).fixedSize(horizontal: false, vertical: true)
            }
            .padding(.leading, CGFloat(indent) * 18)
        case .numbered(let number, let text):
            HStack(alignment: .firstTextBaseline, spacing: 8) {
                Text("\(number).").foregroundStyle(.secondary).monospacedDigit()
                inline(text).fixedSize(horizontal: false, vertical: true)
            }
        case .rule:
            Divider().padding(.vertical, 6)
        }
    }

    private func headingFont(_ level: Int) -> Font {
        switch level {
        case 1: return .title.weight(.semibold)
        case 2: return .title3.weight(.semibold)
        default: return .headline
        }
    }

    private func inline(_ text: String) -> Text {
        let options = AttributedString.MarkdownParsingOptions(interpretedSyntax: .inlineOnlyPreservingWhitespace)
        if let attributed = try? AttributedString(markdown: text, options: options) {
            return Text(attributed)
        }
        return Text(text)
    }
}
