import XCTest
@testable import UndertoneCore

final class RequestBuilderTests: XCTestCase {
    func request(model: String, fast: Bool = true, schema: JSONValue? = nil) -> ChatRequest {
        ChatRequest(model: model, instructions: "Be brief.", context: "<company_context>facts</company_context>",
                    user: "Question?", maxTokens: 500, effort: "low", fastMode: fast, jsonSchema: schema)
    }

    func testOpusBodyHasCacheFastModeAndFallback() {
        let r = request(model: "claude-opus-5-5")
        let body = AnthropicAPI.body(for: r)
        XCTAssertEqual(body["model"], "claude-opus-5-5")
        XCTAssertEqual(body["max_tokens"], 500)
        XCTAssertEqual(body["stream"], true)
        XCTAssertEqual(body["speed"], "fast")
        XCTAssertEqual(body["fallbacks"], "default")
        XCTAssertEqual(body["output_config"]?["effort"], "low")
        XCTAssertNil(body["thinking"], "Opus 5.5 thinking cannot be turned off; effort is the control")
        XCTAssertNil(body["temperature"])
        // Instructions first, then the cached context block.
        XCTAssertEqual(body["system"]?[0]?["text"], "Be brief.")
        XCTAssertNil(body["system"]?[0]?["cache_control"])
        XCTAssertEqual(body["system"]?[1]?["cache_control"]?["type"], "ephemeral")
        XCTAssertEqual(body["messages"]?[0]?["content"], "Question?")
        let headers = AnthropicAPI.headers(apiKey: "k", for: r)
        XCTAssertEqual(headers["anthropic-version"], "2026-10-21")
        XCTAssertEqual(headers["anthropic-beta"], "server-side-fallback-2026-07-01")
        XCTAssertEqual(headers["x-api-key"], "k")
    }

    func testHaikuSkipsFastModeAndFallback() {
        let r = request(model: "claude-haiku-5-5", schema: Prompts.explainSchema)
        let body = AnthropicAPI.body(for: r)
        XCTAssertNil(body["speed"])
        XCTAssertNil(body["fallbacks"])
        XCTAssertEqual(body["output_config"]?["effort"], "low")
        XCTAssertEqual(body["output_config"]?["format"]?["type"], "json_schema")
        XCTAssertNil(AnthropicAPI.headers(apiKey: "k", for: r)["anthropic-beta"])
    }

    func testOldModelGetsNoEffort() {
        let body = AnthropicAPI.body(for: request(model: "claude-haiku-4-5"))
        XCTAssertNil(body["output_config"])
    }

    func testPrewarmBody() {
        let body = AnthropicAPI.body(for: request(model: "claude-opus-5-5", schema: Prompts.explainSchema), prewarm: true)
        XCTAssertEqual(body["max_tokens"], 0)
        XCTAssertNil(body["stream"], "max_tokens 0 is rejected together with stream")
        XCTAssertNil(body["output_config"]?["format"], "max_tokens 0 is rejected together with a format")
        XCTAssertEqual(body["system"], AnthropicAPI.body(for: request(model: "claude-opus-5-5"))["system"], "same cached prefix")
    }

    func testBodyIsStableBytes() {
        let a = AnthropicAPI.body(for: request(model: "claude-opus-5-5")).encodedString()
        let b = AnthropicAPI.body(for: request(model: "claude-opus-5-5")).encodedString()
        XCTAssertEqual(a, b)
        XCTAssertTrue(a.hasPrefix("{\"fallbacks\":\"default\",\"max_tokens\":500"))
    }

    func testOpenAICompatibleBody() {
        let r = request(model: "qwen3:8b", schema: Prompts.explainSchema)
        let body = OpenAICompatibleAPI.body(for: r)
        XCTAssertEqual(body["model"], "qwen3:8b")
        XCTAssertEqual(body["messages"]?[0]?["role"], "system")
        // Context first, so answers and explanations share the start of the prompt (local servers cache it).
        XCTAssertEqual(body["messages"]?[0]?["content"], "<company_context>facts</company_context>\n\nBe brief.")
        XCTAssertNil(body["response_format"])
        XCTAssertEqual(OpenAICompatibleAPI.body(for: r, structuredOutput: true)["response_format"]?["type"], "json_schema")
        XCTAssertEqual(body["messages"]?[1]?["content"]?.stringValue?.hasSuffix("Reply with JSON only, no other text."), true)
        XCTAssertEqual(OpenAICompatibleAPI.endpoint(baseURL: "http://localhost:11434/v1/")?.absoluteString,
                       "http://localhost:11434/v1/chat/completions")
        XCTAssertEqual(OpenAICompatibleAPI.endpoint(baseURL: "http://spark.local:8000/v1/chat/completions")?.absoluteString,
                       "http://spark.local:8000/v1/chat/completions")
        XCTAssertNil(OpenAICompatibleAPI.headers(apiKey: "")["authorization"])
        XCTAssertEqual(OpenAICompatibleAPI.headers(apiKey: "abc")["authorization"], "Bearer abc")
    }
}

final class StreamingTests: XCTestCase {
    func testAnthropicStream() {
        let stream = """
        event: message_start
        data: {"type":"message_start","message":{"id":"msg_1","usage":{"input_tokens":12,"cache_read_input_tokens":3000,"cache_creation_input_tokens":0}}}

        event: content_block_start
        data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":""}}

        event: ping
        data: {"type": "ping"}

        event: content_block_delta
        data: {"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"SAY: Hello"}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":" there."}}

        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":7}}

        event: message_stop
        data: {"type":"message_stop"}
        """
        var parser = SSELineParser()
        let deltas = parser.feed(text: stream).flatMap(AnthropicStreamDecoder.decode)
        let text = deltas.compactMap { if case .text(let t) = $0 { return t } else { return nil } }.joined()
        XCTAssertEqual(text, "SAY: Hello there.")
        XCTAssertTrue(deltas.contains(.stop(reason: "end_turn")))
        XCTAssertTrue(deltas.contains(.usage(StreamUsage(inputTokens: 12, cacheReadTokens: 3000, cacheWriteTokens: 0))))
        XCTAssertTrue(deltas.contains(.usage(StreamUsage(outputTokens: 7))))
    }

    func testAnthropicErrorAndRefusal() {
        var parser = SSELineParser()
        let events = parser.feed(text: """
        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"refusal"}}
        event: error
        data: {"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}
        """)
        let deltas = events.flatMap(AnthropicStreamDecoder.decode)
        XCTAssertEqual(deltas, [.stop(reason: "refusal"), .error("Overloaded")])
    }

    func testOpenAIStreamWithCRLF() {
        var parser = SSELineParser()
        let events = parser.feed(text: "data: {\"choices\":[{\"delta\":{\"content\":\"Hi\"}}]}\r\n\r\ndata: {\"choices\":[{\"delta\":{},\"finish_reason\":\"length\"}]}\r\n\r\ndata: [DONE]\r\n")
        let deltas = events.flatMap(OpenAIStreamDecoder.decode)
        XCTAssertEqual(deltas, [.text("Hi"), .stop(reason: "max_tokens"), .stop(reason: nil)])
    }

    func testErrorText() {
        XCTAssertTrue(APIErrorText.message(status: 401, body: "").contains("API key"))
        XCTAssertEqual(APIErrorText.message(status: 400, body: "{\"type\":\"error\",\"error\":{\"message\":\"bad field\"}}"), "bad field")
        XCTAssertTrue(APIErrorText.message(status: 529, body: "").contains("529"))
    }
}

final class ParsingTests: XCTestCase {
    func testExplainerJSONStrictAndMessy() {
        let strict = #"{"cards":[{"term":"16S sequencing","plain_english":"Reading one gene to list which bacteria are present.","company_link":""}]}"#
        XCTAssertEqual(ExplainerParser.parse(strict), [ExplainerCard(term: "16S sequencing", plainEnglish: "Reading one gene to list which bacteria are present.")])
        let messy = "Sure! Here you go:\n```json\n[{\"term\": \"ADC\", \"explanation\": \"A guided missile drug {not code}.\"}]\n```"
        XCTAssertEqual(ExplainerParser.parse(messy).first?.term, "ADC")
        XCTAssertEqual(ExplainerParser.parse("{\"cards\": []}"), [])
        XCTAssertEqual(ExplainerParser.parse("nothing here"), [])
    }

    func testAnswerParts() {
        let parts = AnswerParts.parse("SAY: We run the **US** population first.\n- It has the most samples.\n- Japan is next\n  in the queue.\nCHECK: Don't promise dates.")
        XCTAssertEqual(parts.say, "We run the US population first.")
        XCTAssertEqual(parts.points, ["It has the most samples.", "Japan is next in the queue."])
        XCTAssertEqual(parts.check, "Don't promise dates.")
        XCTAssertEqual(AnswerParts.parse("Plain reply with no shape.").say, "Plain reply with no shape.")
    }

    func testMarkdownBlocks() {
        let md = "# Title\n\n## Action plan\n- [ ] **Me**: send the deck\n- [x] Book room\n- A bullet\n  - Nested\n1. First\nSome text\nmore text\n\n---"
        XCTAssertEqual(MarkdownText.blocks(md), [
            .heading(level: 1, text: "Title"),
            .heading(level: 2, text: "Action plan"),
            .task(text: "**Me**: send the deck", done: false, indent: 0),
            .task(text: "Book room", done: true, indent: 0),
            .bullet(text: "A bullet", indent: 0),
            .bullet(text: "Nested", indent: 1),
            .numbered(number: "1", text: "First"),
            .paragraph("Some text more text"),
            .rule,
        ])
    }

    func testMeetingNaming() {
        XCTAssertEqual(MeetingNaming.title(fromNotes: "\n# Pipeline review with **Priya**\n## Summary"), "Pipeline review with Priya")
        XCTAssertNil(MeetingNaming.title(fromNotes: "## Summary only"))
        let date = Date(timeIntervalSince1970: 1_797_400_000)
        let utc = TimeZone(identifier: "UTC")!
        XCTAssertEqual(MeetingNaming.folderName(startedAt: date, title: "Q3: plan / budget?", timeZone: utc), "2026-12-16 05.46 Q3 plan budget")
        XCTAssertEqual(MeetingNaming.folderName(startedAt: date, title: nil, timeZone: utc), "2026-12-16 05.46 Meeting")
    }
}

final class SettingsAndPlanningTests: XCTestCase {
    func testSettingsDecodeFillsDefaults() throws {
        let json = #"{"userName":"Alex","provider":"local","shortcuts":{"answerNow":{"keyCode":1,"modifiers":4352}}}"#
        let s = try JSONDecoder().decode(UndertoneSettings.self, from: Data(json.utf8))
        XCTAssertEqual(s.userName, "Alex")
        XCTAssertEqual(s.provider, .local)
        XCTAssertEqual(s.answerModel, "claude-opus-5-5")
        XCTAssertEqual(s.notesModel, "claude-opus-5-5")
        XCTAssertEqual(s.explainModel, "claude-haiku-5-5")
        XCTAssertEqual(s.shortcut(for: .answerNow), Shortcut(keyCode: 1, modifiers: 4352))
        XCTAssertEqual(s.shortcut(for: .toggleRecording), ShortcutAction.toggleRecording.defaultShortcut)
        XCTAssertEqual(s.model(for: .notes), "qwen3:8b")
        let roundTrip = try JSONDecoder().decode(UndertoneSettings.self, from: JSONEncoder().encode(s))
        XCTAssertEqual(roundTrip, s)
    }

    func testRequestFactory() {
        var settings = UndertoneSettings()
        XCTAssertEqual(settings.provider, .builtIn, "Undertone's own model is the default: no key needed")
        settings.userName = "Alex Morgan"
        settings.userRole = "Software Engineer"
        settings.company = "Acme"
        settings.provider = .claude
        let lib = ContextLibrary(documents: [ContextDocument(path: "company.md", text: "Acme runs clinical trials.")])
        let factory = RequestFactory(settings: settings, library: lib)
        let recent = [Segment(speaker: .them, start: 3, end: 6, text: "What is a pilot study?")]
        let answer = factory.answer(recent: recent, question: nil)
        XCTAssertEqual(answer.model, "claude-opus-5-5")
        XCTAssertTrue(answer.fastMode)
        XCTAssertTrue(answer.instructions.contains("Alex, Software Engineer at Acme"))
        XCTAssertTrue(answer.context?.contains("clinical trials") == true)
        XCTAssertTrue(answer.user.contains("[0:03] Them: What is a pilot study?"))
        // The pre-warm request shares the cached prefix (instructions and context).
        let warm = factory.answerPrewarm()
        XCTAssertEqual(warm?.instructions, answer.instructions)
        XCTAssertEqual(warm?.context, answer.context)
        XCTAssertEqual(AnthropicAPI.body(for: warm!, prewarm: true)["system"], AnthropicAPI.body(for: answer)["system"])

        let explain = factory.explain(earlier: [], new: recent, alreadyExplained: ["ADC"])
        XCTAssertEqual(explain.model, "claude-haiku-5-5")
        XCTAssertNotNil(explain.jsonSchema)
        XCTAssertTrue(explain.user.contains("<already_explained>ADC</already_explained>"))

        let notes = factory.notes(transcript: Transcript(segments: recent), startedAt: Date(), mode: .online)
        XCTAssertEqual(notes.model, "claude-opus-5-5")
        XCTAssertEqual(notes.effort, "high")
        XCTAssertTrue(notes.instructions.contains("## Action plan"))

        settings.provider = .local
        let local = RequestFactory(settings: settings, library: lib)
        // Local servers keep a prompt cache too, so the company notes are pre-warmed for them as well.
        XCTAssertEqual(local.answerPrewarm()?.context, local.answer(recent: recent, question: "x").context)
        XCTAssertNil(local.answer(recent: recent, question: "x").effort)
        XCTAssertFalse(local.answer(recent: recent, question: "x").fastMode)
        XCTAssertEqual(local.answer(recent: recent, question: "x").maxTokens, 400)

        settings.provider = .builtIn
        let builtIn = RequestFactory(settings: settings, library: lib)
        XCTAssertEqual(builtIn.answer(recent: recent, question: nil).model, "qwen3-4b-instruct-2507")
        XCTAssertNil(builtIn.notes(transcript: Transcript(segments: recent), startedAt: Date(), mode: .online).effort)
        XCTAssertTrue(builtIn.sendsWholeLibrary)
    }

    func testPastMeetingsAreSearchedNotSentWhole() {
        var settings = UndertoneSettings()
        settings.provider = .builtIn
        let lib = ContextLibrary(documents: [
            ContextDocument(path: "company.md", text: "Acme runs clinical trials."),
            ContextDocument(path: "Undertone/Meetings/2026-12-01 10.00 Budget.md", text: "Tom said the trial budget is two million pounds."),
        ])
        let factory = RequestFactory(settings: settings, library: lib)
        let asked = factory.answer(recent: [], question: "What is the trial budget?")
        XCTAssertFalse(asked.context?.contains("two million") ?? true, "past meetings stay out of the cached company notes")
        XCTAssertTrue(asked.user.contains("<earlier_meetings>"))
        XCTAssertTrue(asked.user.contains("two million pounds"))
        let unrelated = factory.answer(recent: [], question: "Who is the CTO?")
        XCTAssertFalse(unrelated.user.contains("<earlier_meetings>"))
    }

    func testExplainScheduler() {
        var scheduler = ExplainScheduler(minInterval: 20, minNewWords: 10)
        var t = Transcript()
        t.append(Segment(speaker: .them, start: 1, end: 3, text: "one two three four five"))
        XCTAssertFalse(scheduler.shouldRun(now: 30, transcript: t))
        t.append(Segment(speaker: .them, start: 4, end: 8, text: "six seven eight nine ten eleven"))
        XCTAssertTrue(scheduler.shouldRun(now: 30, transcript: t))
        scheduler.markRun(now: 30, covering: scheduler.newSegments(in: t))
        XCTAssertTrue(scheduler.newSegments(in: t).isEmpty)
        t.append(Segment(speaker: .me, start: 31, end: 40, text: "a b c d e f g h i j k l"))
        XCTAssertFalse(scheduler.shouldRun(now: 40, transcript: t), "too soon")
        XCTAssertTrue(scheduler.shouldRun(now: 51, transcript: t))
    }

    func testMeetingRecordRoundTrip() throws {
        let record = MeetingRecord(title: "T", startedAt: Date(timeIntervalSince1970: 100), endedAt: Date(timeIntervalSince1970: 160),
                                   mode: .inPerson, segments: [Segment(speaker: .room, start: 1, end: 2, text: "hi")],
                                   cards: [SavedCard(kind: "answer", title: "Q", body: "A", at: 2)])
        let back = try MeetingRecord.decode(record.encoded())
        XCTAssertEqual(back, record)
        XCTAssertEqual(back.duration, 60)
    }
}

final class ModelTextAndTranscriptEditTests: XCTestCase {
    func testThinkingIsHidden() {
        XCTAssertEqual(ModelText.visible("<think>hmm</think>\nSAY: Yes."), "SAY: Yes.")
        XCTAssertEqual(ModelText.visible("SAY: Yes. <think>still going"), "SAY: Yes.")
        XCTAssertEqual(ModelText.visible("reasoning</think>Answer"), "Answer")
        XCTAssertEqual(ModelText.visible("Plain answer"), "Plain answer")
    }

    func testRemovingEchoSegments() {
        var t = Transcript()
        t.append(Segment(speaker: .them, start: 1, end: 2, text: "What is the timeline"))
        t.append(Segment(speaker: .me, start: 1.2, end: 2.1, text: "what is the timeline"))
        t.removeAll { $0.speaker == .me }
        XCTAssertEqual(t.segments.count, 1)
        XCTAssertEqual(t.segments.first?.speaker, .them)
    }
}
