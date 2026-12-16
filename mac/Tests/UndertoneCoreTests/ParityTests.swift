import Foundation
import XCTest
@testable import UndertoneCore

/// The Mac and Windows apps share their logic by keeping two copies of it:
/// this Swift core and the C# core in windows/src/Undertone.Core. These tests
/// write what the Swift core produces for a fixed set of inputs to
/// shared/parity/*.json, and the Windows tests check that the C# core
/// produces exactly the same. So a prompt change on one side that is not
/// made on the other fails a test.
///
/// After changing a prompt or any shared logic on purpose, rewrite the files:
///     UNDERTONE_WRITE_PARITY=1 swift test --filter ParityTests
/// then make the same change in C# until the Windows tests pass.
final class ParityTests: XCTestCase {
    func testPrompts() throws { try check("prompts", ParityCases.prompts()) }
    func testRequests() throws { try check("requests", ParityCases.requests()) }
    func testGlossary() throws { try check("glossary", ParityCases.glossary()) }
    func testTranscript() throws { try check("transcript", ParityCases.transcript()) }
    func testQuestions() throws { try check("questions", ParityCases.questions()) }
    func testParsing() throws { try check("parsing", ParityCases.parsing()) }
    func testStreaming() throws { try check("streaming", ParityCases.streaming()) }
    func testLogic() throws { try check("logic", ParityCases.logic()) }
    func testContext() throws { try check("context", ParityCases.context(repo: Self.repoRoot)) }
    func testVoices() throws { try check("voices", ParityCases.voices()) }

    static let repoRoot = URL(fileURLWithPath: #filePath)
        .deletingLastPathComponent() // UndertoneCoreTests
        .deletingLastPathComponent() // Tests
        .deletingLastPathComponent() // mac
        .deletingLastPathComponent() // repository

    private func check(_ name: String, _ cases: [String: JSONValue]) throws {
        let folder = Self.repoRoot.appendingPathComponent("shared/parity", isDirectory: true)
        let file = folder.appendingPathComponent("\(name).json")
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]
        let data = try encoder.encode(JSONValue.object(cases))
        let text = String(decoding: data, as: UTF8.self) + "\n"

        if ProcessInfo.processInfo.environment["UNDERTONE_WRITE_PARITY"] == "1" {
            try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
            try Data(text.utf8).write(to: file, options: .atomic)
            return
        }
        guard let saved = try? String(contentsOf: file, encoding: .utf8) else {
            XCTFail("\(file.path) is missing. Run UNDERTONE_WRITE_PARITY=1 swift test --filter ParityTests")
            return
        }
        // Compare after the same parse on both sides (JSON does not keep 1.0 apart from 1).
        guard case .object(let expectedCases)? = JSONValue.parse(saved),
              case .object(let actualCases)? = JSONValue.parse(text) else {
            XCTFail("\(file.path) is not valid JSON")
            return
        }
        XCTAssertEqual(Set(expectedCases.keys), Set(actualCases.keys), "\(name): the case names differ")
        for (key, value) in actualCases.sorted(by: { $0.key < $1.key }) where expectedCases[key] != value {
            XCTFail("\(name) / \(key) changed. If on purpose, rewrite the parity files.")
        }
    }
}

/// The fixed inputs and the cases built from them. The C# test
/// (windows/tests/Undertone.Tests/ParityTests.cs) builds the same cases.
enum ParityCases {
    // MARK: Inputs

    static let utc = TimeZone(identifier: "UTC")!
    /// Wednesday 16 December 2026, 10:15 UTC.
    static let startedAt = Date(timeIntervalSince1970: 1_797_416_100)

    static let profiles: [(String, UserProfile)] = [
        ("full", UserProfile(name: " Alex Morgan ", role: "Software Engineer", company: "Acme",
                             about: "I am a software engineer, not a biologist.")),
        ("roleOnly", UserProfile(name: "", role: "Engineer", company: "", about: "")),
        ("companyOnly", UserProfile(name: "Dana", role: "", company: "Acme", about: "  Keep it short.  ")),
    ]

    static let segments: [Segment] = [
        seg(.them, 0, 3.2, "Morning all, shall we start with the microbiome results?"),
        seg(.me, 3.5, 6, "Yes, I've got the 16S data here."),
        seg(.them, 6.2, 9.9, "Alex, how does the bridging study timeline look?"),
        seg(.room, 65, 70.5, "The gut microbiome and ADCs both came up."),
        seg(.them, 3725, 3730, "Any thoughts on the in-silico trial?"),
    ]

    static func seg(_ speaker: Speaker, _ start: TimeInterval, _ end: TimeInterval, _ text: String) -> Segment {
        Segment(id: UUID(uuidString: "00000000-0000-0000-0000-000000000000")!, speaker: speaker, start: start, end: end, text: text)
    }

    static let glossaryMarkdown = """
    # Glossary, in plain words
    - **Gut microbiome:** the bacteria living in the gut.
    - **Antibody-drug conjugate (ADC)** - an antibody that carries a toxic payload to a cancer cell.
    - **Payload / linker:** the poison an ADC carries, and the joint that holds it on.
    - **Phase 1, 2, 3:** the stages of human trials.
    - **16S rRNA sequencing (16S)** – reading one gene to tell which bacteria are present.
    - Bridging study: the extra study a regulator asks for in a new region.
    - **Bacterium / bacteria:** a single-celled living thing.
    * Assay: a lab test that measures something.
    Not an entry: just a sentence.
    ## Notes
    - **Not a term:** bold words outside a glossary section are ignored.
    """

    static let documents: [ContextDocument] = [
        ContextDocument(path: "notes/company.md", text: """
        # Acme

        Acme runs clinical trials for new medicines.

        The bridging study for the Japan programme is planned for next spring.

        ## Terms
        - **NPS:** net promoter score.
        """),
        ContextDocument(path: "notes/glossary.md", text: glossaryMarkdown),
        ContextDocument(path: "people.md", text: "Priya is the CTO. Tom runs operations.\n\nAlex joins in January as a software engineer."),
        ContextDocument(path: "empty.md", text: "   \n"),
    ]

    static var settings: UndertoneSettings {
        var s = UndertoneSettings()
        s.userName = "Alex Morgan"
        s.provider = .claude
        return s
    }

    static var builtInSettings: UndertoneSettings {
        var s = settings
        s.provider = .builtIn
        return s
    }

    /// The company notes plus two files from Undertone's own record of past meetings.
    static let journalDocuments: [ContextDocument] = documents + [
        ContextDocument(path: "Undertone/Meetings/2026-12-01 10.00 Japan plan.md", text: """
        # Japan plan (Tuesday 1 December 2026, 10:00)

        ## Decisions
        - The bridging study budget is two million pounds.

        ## Transcript

        **Speaker 1** [0:05]
        We agreed the budget for the bridging study.
        """),
        ContextDocument(path: "Undertone/Meetings/2026-12-02 09.00 Hiring.md", text: "# Hiring\n\nMo wants two more engineers by March."),
    ]

    /// Numbers that look random but are the same on every platform (a 64-bit LCG).
    struct Numbers {
        var state: UInt64
        mutating func next() -> Double {
            state = state &* 6_364_136_223_846_793_005 &+ 1_442_695_040_888_963_407
            return Double(state >> 33) / 2_147_483_648.0 * 2 - 1
        }
        mutating func vector(_ count: Int) -> [Double] { (0..<count).map { _ in next() } }
    }

    static var localSettings: UndertoneSettings {
        var s = settings
        s.provider = .local
        s.localContextCharacters = 600
        return s
    }

    // MARK: Encoding helpers

    static func json(_ r: ChatRequest) -> JSONValue {
        [
            "model": .string(r.model),
            "instructions": .string(r.instructions),
            "context": r.context.map(JSONValue.string) ?? .null,
            "user": .string(r.user),
            "maxTokens": .int(r.maxTokens),
            "effort": r.effort.map(JSONValue.string) ?? .null,
            "fastMode": .bool(r.fastMode),
            "refusalFallback": .bool(r.refusalFallback),
            "jsonSchema": r.jsonSchema ?? .null,
        ]
    }

    static func json(_ e: GlossaryEntry) -> JSONValue {
        ["term": .string(e.term), "aliases": .array(e.aliases.map(JSONValue.string)),
         "explanation": .string(e.explanation), "source": .string(e.source)]
    }

    static func json(_ s: Segment) -> JSONValue {
        var o: [String: JSONValue] = ["speaker": .string(s.speaker.rawValue), "start": .double(s.start), "end": .double(s.end), "text": .string(s.text)]
        if let voice = s.voice { o["voice"] = .int(voice) }
        return .object(o)
    }

    static func json(_ b: MarkdownBlock) -> JSONValue {
        switch b {
        case .heading(let level, let text): return ["type": "heading", "level": .int(level), "text": .string(text)]
        case .bullet(let text, let indent): return ["type": "bullet", "text": .string(text), "indent": .int(indent)]
        case .task(let text, let done, let indent):
            return ["type": "task", "text": .string(text), "done": .bool(done), "indent": .int(indent)]
        case .numbered(let number, let text): return ["type": "numbered", "number": .string(number), "text": .string(text)]
        case .paragraph(let text): return ["type": "paragraph", "text": .string(text)]
        case .rule: return ["type": "rule"]
        }
    }

    static func json(_ d: StreamDelta) -> JSONValue {
        func opt(_ v: Int?) -> JSONValue { v.map(JSONValue.int) ?? .null }
        switch d {
        case .text(let t): return ["type": "text", "text": .string(t)]
        case .usage(let u):
            return ["type": "usage", "inputTokens": opt(u.inputTokens), "outputTokens": opt(u.outputTokens),
                    "cacheReadTokens": opt(u.cacheReadTokens), "cacheWriteTokens": opt(u.cacheWriteTokens)]
        case .stop(let reason): return ["type": "stop", "reason": reason.map(JSONValue.string) ?? .null]
        case .error(let message): return ["type": "error", "message": .string(message)]
        }
    }

    static func strings(_ values: [String]) -> JSONValue { .array(values.map(JSONValue.string)) }

    // MARK: Cases

    static func prompts() -> [String: JSONValue] {
        var c: [String: JSONValue] = [:]
        for (name, p) in profiles {
            c["answerInstructions.\(name)"] = .string(Prompts.answerInstructions(p))
            c["explainInstructions.\(name)"] = .string(Prompts.explainInstructions(p))
            c["notesInstructions.\(name)"] = .string(Prompts.notesInstructions(p))
            c["contextBlock.\(name)"] = Prompts.contextBlock("  <document path=\"a.md\">\nFacts\n</document>\n", profile: p).map(JSONValue.string) ?? .null
            c["answerUser.noQuestion.\(name)"] = .string(Prompts.answerUser(transcript: "[0:01] Them: Hello?", question: nil, profile: p))
            c["profile.displayName.\(name)"] = .string(p.displayName)
            c["profile.who.\(name)"] = .string(p.who)
        }
        let p = profiles[0].1
        c["contextBlock.blank"] = Prompts.contextBlock(" \n ", profile: p).map(JSONValue.string) ?? .null
        c["answerUser.question"] = .string(Prompts.answerUser(transcript: "[0:06] Them: How long?", question: "  How long will it take? ", profile: p))
        c["answerUser.emptyTranscript"] = .string(Prompts.answerUser(transcript: "", question: "   ", profile: p))
        c["answerUser.earlier"] = .string(Prompts.answerUser(transcript: "[0:06] Them: How long?", question: "How long?", profile: p,
                                                             earlier: "  <document path=\"x.md\">\nEarlier\n</document>\n "))
        c["answerUser.earlierBlank"] = .string(Prompts.answerUser(transcript: "[0:06] Them: How long?", question: nil, profile: p, earlier: " \n"))
        c["explainUser.full"] = .string(Prompts.explainUser(earlier: "[0:01] Them: Hi", new: "[0:09] Them: The ADC payload", alreadyExplained: ["Gut microbiome", "ADC"]))
        c["explainUser.empty"] = .string(Prompts.explainUser(earlier: "", new: "", alreadyExplained: []))
        c["notesUser.online"] = .string(Prompts.notesUser(transcript: "[0:01] Them: Hi", startedAt: startedAt, duration: 3725, mode: .online, timeZone: utc))
        c["notesUser.inPerson"] = .string(Prompts.notesUser(transcript: "", startedAt: startedAt, duration: 59.9, mode: .inPerson, timeZone: utc))
        c["explainSchema"] = Prompts.explainSchema
        return c
    }

    static func requests() -> [String: JSONValue] {
        var c: [String: JSONValue] = [:]
        let library = ContextLibrary(documents: documents)
        let transcript = Transcript(segments: segments)
        for (name, s) in [("claude", settings), ("local", localSettings), ("builtIn", builtInSettings)] {
            let f = RequestFactory(settings: s, library: library)
            c["\(name).sendsWholeLibrary"] = .bool(f.sendsWholeLibrary)
            c["\(name).answer"] = json(f.answer(recent: segments, question: "How does the timeline look?"))
            c["\(name).answer.noQuestion"] = json(f.answer(recent: Array(segments.prefix(2)), question: nil))
            c["\(name).answerPrewarm"] = f.answerPrewarm().map(json) ?? .null
            c["\(name).explain"] = json(f.explain(earlier: Array(segments.prefix(2)), new: Array(segments[2...3]),
                                                  alreadyExplained: ["16S rRNA sequencing"]))
            c["\(name).notes"] = json(f.notes(transcript: transcript, startedAt: startedAt, mode: .online, timeZone: utc))
        }
        let empty = RequestFactory(settings: settings, library: ContextLibrary(documents: []))
        c["claude.emptyLibrary.answer"] = json(empty.answer(recent: [], question: nil))
        c["claude.emptyLibrary.answerPrewarm"] = empty.answerPrewarm().map(json) ?? .null

        // Past meetings from Undertone's own record are added to answers that match them.
        let withJournal = ContextLibrary(documents: journalDocuments)
        for (name, s) in [("claude", settings), ("builtIn", builtInSettings)] {
            let f = RequestFactory(settings: s, library: withJournal)
            c["journal.\(name).answer"] = json(f.answer(recent: segments, question: "What is the budget for the bridging study?"))
            c["journal.\(name).answer.noMatch"] = json(f.answer(recent: [], question: "Zebra?"))
            c["journal.\(name).sendsWholeLibrary"] = .bool(f.sendsWholeLibrary)
        }

        // The Anthropic request body for each job.
        let f = RequestFactory(settings: settings, library: library)
        let answer = f.answer(recent: segments, question: "How does the timeline look?")
        let explain = f.explain(earlier: [], new: segments, alreadyExplained: [])
        let notes = f.notes(transcript: transcript, startedAt: startedAt, mode: .inPerson, timeZone: utc)
        c["anthropic.answer"] = AnthropicAPI.body(for: answer)
        c["anthropic.answer.prewarm"] = AnthropicAPI.body(for: answer, stream: false, prewarm: true)
        c["anthropic.explain"] = AnthropicAPI.body(for: explain)
        c["anthropic.notes"] = AnthropicAPI.body(for: notes)
        var old = answer
        old.model = "claude-haiku-4-5"
        c["anthropic.oldModel"] = AnthropicAPI.body(for: old)
        var noExtras = explain
        noExtras.refusalFallback = false
        noExtras.jsonSchema = nil
        c["anthropic.noExtras"] = AnthropicAPI.body(for: noExtras, stream: false)
        c["anthropic.headers.answer"] = .object(AnthropicAPI.headers(apiKey: "test-key", for: answer).mapValues(JSONValue.string))
        c["anthropic.headers.noFallback"] = .object(AnthropicAPI.headers(apiKey: "test-key", for: noExtras).mapValues(JSONValue.string))

        c["openai.answer"] = OpenAICompatibleAPI.body(for: answer)
        c["openai.explain"] = OpenAICompatibleAPI.body(for: explain, stream: false)
        c["openai.explain.structured"] = OpenAICompatibleAPI.body(for: explain, structuredOutput: true)
        c["openai.answer.structured"] = OpenAICompatibleAPI.body(for: answer, structuredOutput: true)
        c["openai.headers.key"] = .object(OpenAICompatibleAPI.headers(apiKey: "local-key").mapValues(JSONValue.string))
        c["openai.headers.noKey"] = .object(OpenAICompatibleAPI.headers(apiKey: "").mapValues(JSONValue.string))
        for (i, base) in ["http://localhost:11434/v1", " http://192.168.1.20:8000/v1/// ", "http://localhost:1234/v1/chat/completions"].enumerated() {
            c["openai.endpoint.\(i)"] = OpenAICompatibleAPI.endpoint(baseURL: base).map { .string($0.absoluteString) } ?? .null
        }

        let models = ["claude-opus-5-5", "claude-fable-5-2", "claude-mythos-5-2", "claude-sonnet-5-5", "claude-haiku-5-5",
                      "claude-opus-5", "claude-opus-4-8", "claude-haiku-4-5", "claude-sonnet-4-5", "claude-3-7-sonnet", "qwen3:8b"]
        for m in models {
            c["capabilities.\(m)"] = [
                "effort": .bool(ModelCapabilities.supportsEffort(m)),
                "fastMode": .bool(ModelCapabilities.supportsFastMode(m)),
                "refusalFallback": .bool(ModelCapabilities.supportsRefusalFallback(m)),
                "structuredOutput": .bool(ModelCapabilities.supportsStructuredOutput(m)),
            ]
        }

        let d = UndertoneSettings()
        c["settings.defaults"] = [
            "userRole": .string(d.userRole), "company": .string(d.company), "aboutYou": .string(d.aboutYou),
            "provider": .string(d.provider.rawValue), "answerModel": .string(d.answerModel),
            "answerEffort": .string(d.answerEffort), "fastAnswers": .bool(d.fastAnswers),
            "explainModel": .string(d.explainModel), "notesModel": .string(d.notesModel),
            "notesEffort": .string(d.notesEffort), "localBaseURL": .string(d.localBaseURL),
            "localModel": .string(d.localModel), "localContextCharacters": .int(d.localContextCharacters),
            "claudeContextCharacters": .int(d.claudeContextCharacters), "lastMode": .string(d.lastMode.rawValue),
            "localeIdentifier": .string(d.localeIdentifier), "autoAnswer": .bool(d.autoAnswer),
            "explainers": .bool(d.explainers), "echoFilter": .bool(d.echoFilter),
            "openPanelOnStart": .bool(d.openPanelOnStart), "hideFromScreenSharing": .bool(d.hideFromScreenSharing),
            "reminderToTellPeople": .bool(d.reminderToTellPeople), "saveAudio": .bool(d.saveAudio),
            "builtInModel": .string(d.builtInModel), "builtInContextCharacters": .int(d.builtInContextCharacters),
            "separateVoices": .bool(d.separateVoices), "addMeetingsToContext": .bool(d.addMeetingsToContext),
            "addTranscriptsToContext": .bool(d.addTranscriptsToContext),
            "providers": .array(AIProvider.allCases.map { ["name": .string($0.rawValue), "display": .string($0.displayName), "isLocal": .bool($0.isLocal)] }),
        ]
        return c
    }

    static func glossary() -> [String: JSONValue] {
        var c: [String: JSONValue] = [:]
        let entries = Glossary.parse(markdown: glossaryMarkdown, source: "glossary.md")
        c["parse"] = .array(entries.map(json))
        c["parse.wholeFile"] = .array(Glossary.parse(markdown: "- **Mission:** better medicines, sooner\nTerm: no bullet\n- A:b", source: "g.md", wholeFileIsGlossary: true).map(json))
        c["parse.sections"] = .array(Glossary.parse(markdown: "# Meeting notes\n- Owner: Alex\n## Terms\n- **NPS:** net promoter score\n### Acronyms\n- QC: quality control\n# Other\n- **X-ray:** ignored here", source: "notes.md").map(json))
        let fromDocs = Glossary.from(documents: ContextLibrary(documents: documents).documents)
        c["from"] = .array(fromDocs.entries.map(json))
        let g = Glossary(entries: entries)
        let sentences = [
            "The gut microbiome changes how ADCs work.",
            "We ran 16S on the samples; the payload and the linker look fine.",
            "Two bacteria, one bacterium, and an assay or two.",
            "Is the bridging study in phase 1?",
            "Nothing to see here.",
            "",
        ]
        for (i, s) in sentences.enumerated() {
            c["matches.\(i)"] = strings(g.matches(in: s).map(\.term))
        }
        c["matches.excluding"] = strings(g.matches(in: sentences[0], excluding: ["gut microbiome"]).map(\.term))
        for term in ["Antibody-drug conjugate (ADC)", "Payload / linker", "Phase 1, 2, 3", "B", "Cell (biology) / cells, tissue", "(ADC)", "C. diff"] {
            c["aliases.\(term)"] = strings(Glossary.aliasesFor(term))
        }
        for (i, pair) in [("gut", "gut"), ("adcs", "adc"), ("assays", "assay"), ("therapies", "therapy"), ("bacteria", "bacterium"), ("boxes", "box")].enumerated() {
            c["sameWord.\(i)"] = .bool(Glossary.sameWord(pair.0, pair.1))
        }
        return c
    }

    static func transcript() -> [String: JSONValue] {
        var c: [String: JSONValue] = [:]
        for (i, text) in ["In-silico trials", "Naïve café's 16S rRNA — done!", "  ", "C. diff & E. coli: 2x", "Über-fast λ-phage 3µm"].enumerated() {
            c["words.\(i)"] = strings(TextTools.words(in: text))
        }
        c["clip.short"] = .string(TextTools.clip("Short text", to: 40))
        c["clip.word"] = .string(TextTools.clip("The quick brown fox jumps over the lazy dog", to: 18))
        c["clip.noSpace"] = .string(TextTools.clip("Supercalifragilistic", to: 5))
        c["keepEnd.short"] = .string(TextTools.keepEnd("one\ntwo", limit: 20))
        c["keepEnd.line"] = .string(TextTools.keepEnd("first line\nsecond line\nthird line", limit: 16))
        c["keepEnd.noLine"] = .string(TextTools.keepEnd("abcdefghij", limit: 4))
        c["clock"] = strings([0, 5.9, 59.99, 60, 245, 3599, 3600, 3725, -3].map(TranscriptFormatter.clock))
        c["lines"] = .string(TranscriptFormatter.lines(segments))
        c["lines.names"] = .string(TranscriptFormatter.lines(segments, names: SpeakerNames(me: "Alex", them: "", room: "Everyone")))
        c["markdown"] = .string(TranscriptFormatter.markdown(title: "Pipeline review", startedAt: startedAt, duration: 3730,
                                                             segments: segments, timeZone: utc))
        c["markdown.empty"] = .string(TranscriptFormatter.markdown(title: "Meeting", startedAt: startedAt, duration: 0,
                                                                   segments: [], timeZone: utc))
        let joinable = [
            seg(.them, 0, 2, "First part."), seg(.them, 5, 7, "Second part."), seg(.them, 11.5, 12, "Too late."),
            seg(.me, 12.5, 13, "Mine."), seg(.them, 13.5, 14, "Back to them."),
        ]
        c["merged"] = .array(TranscriptFormatter.merged(joinable).map(json))
        c["dateLong"] = .string(DateText.long(startedAt, timeZone: utc))
        c["folderStamp"] = .string(DateText.folderStamp(startedAt, timeZone: utc))

        var t = Transcript()
        t.append(seg(.them, 5, 6, " Later "))
        t.append(seg(.me, 1, 2, "Earlier"))
        t.append(seg(.room, 3, 4, "   "))
        t.append(seg(.them, 5.5, 7, "Middle"))
        t.append(seg(.me, 8, 7, "End before start"))
        c["transcript.append"] = .array(t.segments.map(json))
        c["transcript.wordCount"] = .int(t.wordCount)
        c["transcript.duration"] = .double(t.duration)
        c["transcript.tail"] = .array(t.tail(seconds: 2, now: 8).map(json))
        c["transcript.since"] = .array(t.since(5).map(json))
        c["transcript.last"] = .array(t.last(2).map(json))

        let them = seg(.them, 10, 14, "We should look at the microbiome results next week")
        let echoes = [
            seg(.me, 11, 15, "we should look at the microbiome results next week"),
            seg(.me, 12, 13, "look at the microbiome results"),
            seg(.me, 30, 33, "we should look at the microbiome results next week"),
            seg(.me, 11, 12, "Yes, sounds good"),
            seg(.me, 11, 12, "microbiome results"),
        ]
        c["echo"] = .array(echoes.map { .bool(EchoFilter.isLikelyEcho($0, others: [them])) })
        c["speakerNames"] = strings(Speaker.allCases.map { SpeakerNames(me: "", them: "Team", room: "").name(for: $0) })

        // Voices told apart: "Speaker 2" on the call or in the room, never for "Me".
        var voiced = [
            seg(.them, 0, 2, "Hello from one."), seg(.them, 3, 4, "Still one."), seg(.them, 5, 6, "Now two."),
            seg(.me, 6.5, 7, "Me."), seg(.room, 8, 9, "Room, no voice."), seg(.room, 9.5, 10, "Room voice three."),
        ]
        voiced[0].voice = 1
        voiced[1].voice = 1
        voiced[2].voice = 2
        voiced[3].voice = 1
        voiced[5].voice = 3
        c["voices.lines"] = .string(TranscriptFormatter.lines(voiced))
        c["voices.merged"] = .array(TranscriptFormatter.merged(voiced).map(json))
        c["voices.markdown"] = .string(TranscriptFormatter.markdown(title: "Voices", startedAt: startedAt, duration: 10, segments: voiced, timeZone: utc))
        let record = MeetingRecord(id: UUID(uuidString: "12345678-1234-1234-1234-123456789012")!, title: "Voices",
                                   startedAt: startedAt, mode: .online, segments: Array(voiced.prefix(3)))
        c["voices.record"] = try! JSONDecoder().decode(JSONValue.self, from: record.encoded())
        return c
    }

    static func questions() -> [String: JSONValue] {
        var c: [String: JSONValue] = [:]
        let detector = QuestionDetector(userName: "Alex Morgan")
        let texts = [
            "What is the timeline for the bridging study?",
            "Alex, can you walk us through the data",
            "This works, right?",
            "Yes.",
            "Can you share the slides?",
            "Tell me about the gut microbiome results",
            "I think we should move on to the next item",
            "So the warehouse holds two hundred thousand items, you know?",
            "Why did the assay fail, right?",
            "Any thoughts on the pricing for Japan?",
            "Is there a way to speed this up",
            "Alex mentioned the API yesterday.",
            "how would you handle the data pipeline",
            "Thoughts on that?",
            "Does anyone know when Priya is back?",
            "",
        ]
        for (i, text) in texts.enumerated() {
            c["score.\(i)"] = .double(detector.score(text))
            c["isQuestion.\(i)"] = .bool(detector.isQuestion(text))
            c["addressesUser.\(i)"] = .bool(detector.addressesUser(text))
        }
        c["noName.addressesUser"] = .bool(QuestionDetector(userName: "").addressesUser("Alex, a question"))
        c["shortName.addressesUser"] = .bool(QuestionDetector(userName: "J Smith").addressesUser("J, a question"))
        return c
    }

    static func parsing() -> [String: JSONValue] {
        var c: [String: JSONValue] = [:]
        let replies = [
            "{\"cards\":[{\"term\":\"16S\",\"plain_english\":\"A way to tell which bacteria are present.\",\"company_link\":\"Used in the data.\"}]}",
            "Here you go:\n```json\n[{\"term\": \"ADC\", \"explanation\": \"A drug with a payload.\"}, {\"term\": \"\", \"plain_english\": \"x\"}]\n```",
            "{\"cards\": []}",
            "no json here",
            "Text {\"cards\":[{\"term\":\"Brace } in text\",\"plain_english\":\"Quote \\\" and brace {\"}]} trailing",
            "{broken {\"cards\":[{\"term\":\"Second\",\"plain_english\":\"Found after a broken start.\"}]}",
        ]
        for (i, reply) in replies.enumerated() {
            c["explainer.\(i)"] = .array(ExplainerParser.parse(reply).map {
                ["term": .string($0.term), "plainEnglish": .string($0.plainEnglish), "companyLink": .string($0.companyLink)]
            })
        }
        let answers = [
            "SAY: We expect results in **March**.\n- The study has 40 patients\n- Data from `Q1`\nCHECK: Confirm the date with Tom.",
            "We expect results in March.\nThat is the plan.",
            "say: lower case works\n* point one\ncontinues here\n• point two",
            "- Only points\n- Two of them",
            "",
        ]
        for (i, text) in answers.enumerated() {
            let a = AnswerParts.parse(text)
            c["answer.\(i)"] = ["say": .string(a.say), "points": strings(a.points), "check": a.check.map(JSONValue.string) ?? .null]
        }
        let markdown = """
        # Pipeline review

        ## Summary
        - First point with **bold**
          - Nested point
        - [ ] **Me**: send the deck (by Friday)
        - [x] Done item
        1. Numbered one
        12. Numbered twelve
        Plain paragraph line one
        line two.
        ---
        ####### Not a heading
        #
        2.5 is a number, not a list
        """
        c["markdown.blocks"] = .array(MarkdownText.blocks(markdown).map(json))
        c["markdown.stripInline"] = .string(MarkdownText.stripInline("**Bold** and __under__ and `code` and *single*"))
        c["naming.title"] = MeetingNaming.title(fromNotes: "Intro\n#Not\n#  **Pipeline review** \n# Second").map(JSONValue.string) ?? .null
        c["naming.title.none"] = MeetingNaming.title(fromNotes: "## Summary\nNo title").map(JSONValue.string) ?? .null
        c["naming.folder.titled"] = .string(MeetingNaming.folderName(startedAt: startedAt, title: "Pipeline: Q1/Q2 review?", timeZone: utc))
        c["naming.folder.untitled"] = .string(MeetingNaming.folderName(startedAt: startedAt, title: nil, timeZone: utc))
        c["naming.sanitize"] = strings([
            "  A  very\tlong   title...  ", "///", "Café review <draft>",
            String(repeating: "word ", count: 20),
        ].map { MeetingNaming.sanitize($0) })
        c["visible"] = strings([
            "<think>planning</think>SAY: Hello",
            "<think>still going",
            "reasoning</think> Answer",
            "  plain  ",
            "<think>a</think>One<think>b</think>Two",
        ].map(ModelText.visible))
        return c
    }

    static func streaming() -> [String: JSONValue] {
        var c: [String: JSONValue] = [:]
        var parser = SSELineParser()
        let stream = "event: message_start\r\ndata: {\"type\":\"message_start\"}\r\n\r\n: comment\ndata:no space\nevent: ping\n\ndata: {\"a\":1}"
        c["sse"] = .array(parser.feed(text: stream).map { ["event": $0.event.map(JSONValue.string) ?? .null, "data": .string($0.data)] })
        let openAI = [
            "{\"choices\":[{\"delta\":{\"content\":\"Hel\"},\"finish_reason\":null}]}",
            "{\"choices\":[{\"delta\":{},\"finish_reason\":\"length\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5}}",
            "{\"choices\":[{\"delta\":{\"content\":\"\"},\"finish_reason\":\"stop\"}]}",
            "[DONE]",
            "{\"error\":{\"message\":\"model not found\"}}",
            "{\"error\":\"plain error\"}",
            "not json",
        ]
        for (i, data) in openAI.enumerated() {
            c["openai.\(i)"] = .array(OpenAIStreamDecoder.decode(SSEEvent(data: data)).map(json))
        }
        let anthropic = [
            "{\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":12,\"cache_read_input_tokens\":3000,\"cache_creation_input_tokens\":0}}}",
            "{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"SAY:\"}}",
            "{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"hmm\"}}",
            "{\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":42}}",
            "{\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"Overloaded\"}}",
        ]
        for (i, data) in anthropic.enumerated() {
            c["anthropic.\(i)"] = .array(AnthropicStreamDecoder.decode(SSEEvent(data: data)).map(json))
        }
        let errors: [(Int, String)] = [
            (401, "{}"), (403, "{\"error\":{\"message\":\"Not allowed for this org\"}}"), (403, ""),
            (404, "{\"error\":{\"message\":\"model: claude-x\"}}"), (413, ""), (429, ""), (529, ""),
            (400, "{\"error\":{\"type\":\"invalid_request_error\",\"message\":\"max_tokens: too large\"}}"),
            (400, "{\"message\":\"top-level message\"}"), (418, "teapot"),
        ]
        for (i, e) in errors.enumerated() {
            c["error.\(i)"] = .string(APIErrorText.message(status: e.0, body: e.1))
        }
        return c
    }

    static func logic() -> [String: JSONValue] {
        var c: [String: JSONValue] = [:]
        // Explainer timing: a run needs 20 seconds since the last one and 25 new words.
        var scheduler = ExplainScheduler()
        var t = Transcript()
        var log: [JSONValue] = []
        let words12 = "one two three four five six seven eight nine ten eleven twelve"
        for (i, now) in [5.0, 10, 15, 22, 30, 45, 50].enumerated() {
            t.append(seg(.them, now - 4, now - 1, "\(words12) \(i)"))
            let run = scheduler.shouldRun(now: now, transcript: t)
            if run { scheduler.markRun(now: now, covering: scheduler.newSegments(in: t)) }
            log.append(["now": .double(now), "run": .bool(run), "newWords": .int(scheduler.newSegments(in: t).reduce(0) { $0 + $1.wordCount })])
        }
        c["explainScheduler"] = .array(log)

        var policy = AutoAnswerPolicy()
        let detector = QuestionDetector(userName: "Alex")
        let said: [(Speaker, Double, String)] = [
            (.me, 1, "What do you think about the timeline?"),
            (.them, 2, "What do you think about the timeline?"),
            (.them, 10, "How many patients are in the study?"),
            (.them, 25, "How many patients are in the study?"),
            (.them, 30, "Alex, the data looks good."),
            (.room, 50, "Alex, can you share the plan"),
            (.them, 80, "It is fine, right?"),
        ]
        var answers: [JSONValue] = []
        for (speaker, now, text) in said {
            answers.append(.bool(policy.shouldAnswer(seg(speaker, now - 1, now, text), detector: detector, now: now)))
        }
        policy.noteManualAnswer(now: 90)
        answers.append(.bool(policy.shouldAnswer(seg(.them, 95, 96, "Why is the model so slow?"), detector: detector, now: 96)))
        answers.append(.bool(policy.shouldAnswer(seg(.them, 115, 116, "Why is the model so slow?"), detector: detector, now: 116)))
        c["autoAnswer"] = .array(answers)

        var settings = UndertoneSettings()
        c["model.builtIn"] = strings(Route.allCases.map { settings.model(for: $0) })
        settings.provider = .claude
        c["model.claude"] = strings(Route.allCases.map { settings.model(for: $0) })
        settings.provider = .local
        c["model.local"] = strings(Route.allCases.map { settings.model(for: $0) })
        c["modes"] = .array(MeetingMode.allCases.map {
            ["name": .string($0.rawValue), "display": .string($0.displayName), "mic": .string($0.microphoneSpeaker.rawValue)]
        })

        // meeting.json: either app can open the other's meetings.
        let id = UUID(uuidString: "12345678-1234-1234-1234-123456789012")!
        let full = MeetingRecord(id: id, title: "Bridging study plan", startedAt: startedAt,
                                 endedAt: startedAt.addingTimeInterval(1800), mode: .online, segments: segments,
                                 cards: [SavedCard(kind: "answer", title: "When?", body: "Next spring.", at: 12.5)],
                                 notesModel: "claude-opus-5-5")
        let open = MeetingRecord(id: id, title: "Meeting", startedAt: startedAt, mode: .inPerson)
        c["record.full"] = try! JSONDecoder().decode(JSONValue.self, from: full.encoded())
        c["record.open"] = try! JSONDecoder().decode(JSONValue.self, from: open.encoded())
        c["record.duration"] = .array([.double(full.duration), .double(open.duration)])
        return c
    }

    static func context(repo: URL) -> [String: JSONValue] {
        var c: [String: JSONValue] = [:]
        let library = ContextLibrary.load(from: repo.appendingPathComponent("context", isDirectory: true))
        c["starter.paths"] = strings(library.documents.map(\.path))
        c["starter.totalCharacters"] = .int(library.totalCharacters)
        c["starter.estimatedTokens"] = .int(library.estimatedTokens)
        c["starter.fullText"] = .string(library.fullText())
        c["starter.chunkCount"] = .int(library.chunks().count)
        let queries = [
            "what is the timeline for the product launch",
            "How do churn and net revenue retention differ?",
            "the the and of",
        ]
        for (i, q) in queries.enumerated() {
            c["starter.ranked.\(i)"] = strings(library.rankedChunks(for: q).prefix(6).map { "\($0.path)#\($0.index)" })
            c["starter.relevant.\(i)"] = .string(library.text(for: q, budget: 3_000))
        }
        let glossary = Glossary.from(documents: library.documents)
        c["starter.glossary.count"] = .int(glossary.entries.count)
        c["starter.glossary.first"] = strings(glossary.entries.prefix(8).map(\.term))
        c["starter.glossary.matches"] = strings(glossary.matches(in: "Our ARR grew but churn rose, so the board wants an MVP and a signed SOW before the Series A.").map(\.term))

        let small = ContextLibrary(documents: documents)
        c["small.paths"] = strings(small.documents.map(\.path))
        c["small.chunks"] = .array(small.chunks(size: 80).map { ["path": .string($0.path), "index": .int($0.index), "text": .string($0.text)] })
        c["small.relevant"] = .string(small.relevantText(for: "bridging study Japan", budget: 400))
        c["small.ranked.noQuery"] = strings(small.rankedChunks(for: "the and", chunkSize: 80).map { "\($0.path)#\($0.index)" })
        c["frontMatter"] = strings([
            "---\ntitle: x\n---\n\nBody text\n",
            "---\r\ntitle: y\r\n---\r\nBody",
            "---\nno end",
            "Plain --- text",
        ].map(ContextLibrary.stripFrontMatter))

        // Undertone's own record of past meetings is kept apart from the company notes.
        let journal = ContextLibrary(documents: journalDocuments)
        c["journal.notes"] = strings(journal.notes.map(\.path))
        c["journal.journal"] = strings(journal.journal.map(\.path))
        c["journal.totalCharacters"] = .int(journal.totalCharacters)
        c["journal.journalCharacters"] = .int(journal.journalCharacters)
        c["journal.fullTextSame"] = .bool(journal.fullText() == small.fullText())
        c["journal.text.match"] = .string(journal.journalText(for: "bridging study budget", budget: 2_000))
        c["journal.text.small"] = .string(journal.journalText(for: "engineers March budget", budget: 150))
        c["journal.text.noMatch"] = .string(journal.journalText(for: "zebra", budget: 2_000))
        c["journal.text.stopWords"] = .string(journal.journalText(for: "the and of", budget: 2_000))
        c["journal.onlyIsEmpty"] = .bool(ContextLibrary(documents: Array(journalDocuments.suffix(2))).isEmpty)
        c["journal.isJournal"] = .array(["Undertone/Meetings/a.md", "Undertone/README.md", "undertone/x.md", "Notes/Undertone/x.md", "Undertone"].map { .bool(ContextLibrary.isJournal($0)) })
        return c
    }

    static func voices() -> [String: JSONValue] {
        var c: [String: JSONValue] = [:]
        // Three made-up people plus one who sounds a lot like the first; each phrase is their voice plus some noise.
        var numbers = Numbers(state: 42)
        let a = numbers.vector(16)
        let b = numbers.vector(16)
        let third = numbers.vector(16)
        let close = zip(a, numbers.vector(16)).map { 0.85 * $0 + 0.15 * $1 }
        let people = [a, b, third, close]
        let script: [(person: Int, seconds: Double)] = [
            (0, 3), (0, 2.5), (1, 4), (0, 1), (1, 0.8), (2, 5), (2, 3), (1, 2), (0, 6), (3, 2), (2, 1.2),
            (3, 3), (1, 0.4), (0, 2), (2, 2.5), (1, 3), (3, 1), (0, 4),
        ]
        var prints: [[Float]] = []
        for line in script {
            let noise = numbers.vector(16)
            prints.append(zip(people[line.person], noise).map { Float($0 + 0.3 * $1) })
        }
        let setups: [(String, Double, Int)] = [("default", 0.5, 8), ("strict", 0.97, 8), ("loose", 0.0, 8), ("two", 0.97, 2)]
        for (name, threshold, maxVoices) in setups {
            var clusterer = VoiceClusterer(threshold: threshold, maxVoices: maxVoices)
            let live = zip(prints, script).map { clusterer.assign($0, seconds: $1.seconds) }
            c["\(name).live"] = .array(live.map(JSONValue.int))
            c["\(name).voiceCount"] = .int(clusterer.voiceCount)
            c["\(name).settled"] = .array(clusterer.settle().map(JSONValue.int))
            c["\(name).settled.merge95"] = .array(clusterer.settle(mergeThreshold: 0.95).map(JSONValue.int))
            c["\(name).settled.keepSmall"] = .array(clusterer.settle(minVoiceSeconds: 0).map(JSONValue.int))
            c["\(name).settled.bigOnly"] = .array(clusterer.settle(minVoiceSeconds: 15).map(JSONValue.int))
        }
        var empty = VoiceClusterer()
        c["empty.settled"] = .array(empty.settle().map(JSONValue.int))
        c["zero.live"] = .int(empty.assign([0, 0, 0], seconds: 2))

        // Undertone's file for a meeting in the company context.
        var voiced = segments
        voiced[0].voice = 1
        voiced[2].voice = 2
        voiced[4].voice = 1
        let record = MeetingRecord(id: UUID(uuidString: "12345678-1234-1234-1234-123456789012")!, title: "Pipeline review",
                                   startedAt: startedAt, endedAt: startedAt.addingTimeInterval(3730), mode: .online, segments: voiced)
        let notes = "<think>plan</think>\n# Pipeline review\n\n## Summary\n- The bridging study is planned for spring.\n\n## Actions\n- [ ] **Me**: send the deck\n"
        c["journal.path"] = .string(ContextJournal.relativePath(startedAt: startedAt, title: "Pipeline: Q1/Q2 review?", timeZone: utc))
        c["journal.markdown"] = .string(ContextJournal.markdown(record: record, notes: notes, includeTranscript: true,
                                                                names: SpeakerNames(me: "Alex"), timeZone: utc))
        c["journal.markdown.notesOnly"] = .string(ContextJournal.markdown(record: record, notes: notes, includeTranscript: false, timeZone: utc))
        c["journal.markdown.noNotes"] = .string(ContextJournal.markdown(record: record, notes: "<think>only thinking", includeTranscript: true, timeZone: utc))
        let untitled = MeetingRecord(id: record.id, title: "Meeting", startedAt: startedAt, mode: .inPerson)
        c["journal.markdown.noTitle"] = .string(ContextJournal.markdown(record: untitled, notes: "\n\n## Summary\nShort.", includeTranscript: true, timeZone: utc))
        c["journal.readMe"] = .string(ContextJournal.readMe)
        return c
    }
}
