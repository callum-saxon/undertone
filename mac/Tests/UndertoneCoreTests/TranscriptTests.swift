import XCTest
@testable import UndertoneCore

final class TranscriptTests: XCTestCase {
    func testAppendKeepsTimeOrderAndDropsEmpty() {
        var t = Transcript()
        t.append(Segment(speaker: .them, start: 10, end: 12, text: "Second"))
        t.append(Segment(speaker: .me, start: 2, end: 4, text: "First"))
        t.append(Segment(speaker: .me, start: 20, end: 21, text: "   "))
        t.append(Segment(speaker: .them, start: 30, end: 31, text: " Third "))
        XCTAssertEqual(t.segments.map(\.text), ["First", "Second", "Third"])
        XCTAssertEqual(t.wordCount, 3)
        XCTAssertEqual(t.duration, 31)
    }

    func testTailAndSince() {
        let t = Transcript(segments: [
            Segment(speaker: .me, start: 0, end: 5, text: "a"),
            Segment(speaker: .them, start: 50, end: 55, text: "b"),
            Segment(speaker: .them, start: 100, end: 110, text: "c"),
        ])
        XCTAssertEqual(t.tail(seconds: 60, now: 110).map(\.text), ["b", "c"])
        XCTAssertEqual(t.since(50).map(\.text), ["b", "c"])
        XCTAssertEqual(t.last(1).map(\.text), ["c"])
    }

    func testClock() {
        XCTAssertEqual(TranscriptFormatter.clock(0), "0:00")
        XCTAssertEqual(TranscriptFormatter.clock(65.9), "1:05")
        XCTAssertEqual(TranscriptFormatter.clock(3723), "1:02:03")
        XCTAssertEqual(TranscriptFormatter.clock(-5), "0:00")
    }

    func testLinesAndMarkdownMergeSameSpeaker() {
        let segs = [
            Segment(speaker: .them, start: 1, end: 3, text: "Hello there."),
            Segment(speaker: .them, start: 4, end: 6, text: "How are you?"),
            Segment(speaker: .me, start: 7, end: 9, text: "Good, thanks."),
        ]
        XCTAssertEqual(
            TranscriptFormatter.lines(segs),
            "[0:01] Them: Hello there.\n[0:04] Them: How are you?\n[0:07] Me: Good, thanks."
        )
        let merged = TranscriptFormatter.merged(segs)
        XCTAssertEqual(merged.count, 2)
        XCTAssertEqual(merged[0].text, "Hello there. How are you?")
        let md = TranscriptFormatter.markdown(
            title: "Test", startedAt: Date(timeIntervalSince1970: 0), duration: 9, segments: segs,
            names: SpeakerNames(me: "Alex"), timeZone: TimeZone(identifier: "UTC")!
        )
        XCTAssertTrue(md.hasPrefix("# Test\n"))
        XCTAssertTrue(md.contains("**Alex** [0:07]"))
        XCTAssertTrue(md.contains("Thursday 1 January 1970, 00:00"))
    }

    func testEchoFilterSpotsCopiedSpeech() {
        let them = Segment(speaker: .them, start: 10, end: 14, text: "The gut microbiome changes how the drug works in patients")
        let echo = Segment(speaker: .me, start: 10.5, end: 14.5, text: "the gut microbiome changes how the drug works in patients")
        let mine = Segment(speaker: .me, start: 16, end: 18, text: "Right, so which population did you run first?")
        let lateCopy = Segment(speaker: .me, start: 40, end: 44, text: "The gut microbiome changes how the drug works in patients")
        XCTAssertTrue(EchoFilter.isLikelyEcho(echo, others: [them]))
        XCTAssertFalse(EchoFilter.isLikelyEcho(mine, others: [them]))
        XCTAssertFalse(EchoFilter.isLikelyEcho(lateCopy, others: [them]))
        XCTAssertFalse(EchoFilter.isLikelyEcho(Segment(speaker: .me, start: 10, end: 11, text: "Yes."), others: [them]))
    }

    func testWordsAndClip() {
        XCTAssertEqual(TextTools.words(in: "In-silico ADCs, 16S rRNA!"), ["in", "silico", "adcs", "16s", "rrna"])
        XCTAssertEqual(TextTools.clip("one two three four", to: 9), "one two…")
        XCTAssertEqual(TextTools.keepEnd("line one\nline two\nline three", limit: 15), "line three")
    }
}

final class QuestionDetectorTests: XCTestCase {
    let detector = QuestionDetector(userName: "Alex Morgan")

    func testRealQuestions() {
        XCTAssertTrue(detector.isQuestion("What does the scanner do with the tumour samples?"))
        XCTAssertTrue(detector.isQuestion("How long would it take to build the client console"))
        XCTAssertTrue(detector.isQuestion("Can you walk us through the architecture"))
        XCTAssertTrue(detector.isQuestion("Alex, any thoughts on the data pipeline?"))
        XCTAssertTrue(detector.isQuestion("Is there a way to run this on the Spark?"))
    }

    func testNotQuestions() {
        XCTAssertFalse(detector.isQuestion("Right?"))
        XCTAssertFalse(detector.isQuestion("It works, right?"))
        XCTAssertFalse(detector.isQuestion("We ran the US population last week."))
        XCTAssertFalse(detector.isQuestion("Yeah okay"))
    }

    func testAddressesUserByFirstName() {
        XCTAssertTrue(detector.addressesUser("Alex, what do you think"))
        XCTAssertFalse(detector.addressesUser("Saxophones are loud"))
        XCTAssertGreaterThan(detector.score("Alex, what do you think?"), detector.score("what do you think?") - 0.01)
    }

    func testAutoAnswerPolicy() {
        var policy = AutoAnswerPolicy(cooldown: 20, threshold: 0.6)
        let q = Segment(speaker: .them, start: 5, end: 8, text: "What is the timeline for the first release?")
        XCTAssertTrue(policy.shouldAnswer(q, detector: detector, now: 8))
        // Same question again, or within the cooldown: no.
        XCTAssertFalse(policy.shouldAnswer(q, detector: detector, now: 40))
        let q2 = Segment(speaker: .them, start: 10, end: 12, text: "How many people are on the platform team?")
        XCTAssertFalse(policy.shouldAnswer(q2, detector: detector, now: 12))
        XCTAssertTrue(policy.shouldAnswer(q2, detector: detector, now: 30))
        // Your own questions never trigger an answer.
        let mine = Segment(speaker: .me, start: 50, end: 52, text: "What is the timeline for launch?")
        XCTAssertFalse(policy.shouldAnswer(mine, detector: detector, now: 80))
    }
}
