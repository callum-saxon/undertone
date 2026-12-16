import XCTest
@testable import UndertoneCore

final class GlossaryTests: XCTestCase {
    let markdown = """
    # Glossary, in plain words
    - **Gut microbiome:** the bacteria living in the gut.
    - **Antibody-drug conjugate (ADC)** - an antibody that carries a toxic payload to a cancer cell.
    - **Payload / linker:** the poison an ADC carries, and the joint that holds it on.
    - **Phase 1, 2, 3:** the stages of human trials.
    - Bridging study: the extra study a regulator asks for in a new region.
    Not an entry: just a sentence.
    """

    func testParsesBoldAndPlainLines() {
        let entries = Glossary.parse(markdown: markdown, source: "glossary.md")
        XCTAssertEqual(entries.map(\.term), ["Gut microbiome", "Antibody-drug conjugate (ADC)", "Payload / linker", "Phase 1, 2, 3", "Bridging study"])
        XCTAssertEqual(entries[1].aliases, ["Antibody-drug conjugate", "ADC"])
        XCTAssertEqual(entries[2].aliases, ["Payload", "linker"])
        XCTAssertEqual(entries[3].aliases, ["Phase 1"])
    }

    func testOnlyGlossarySectionsAreRead() {
        let notes = "# Meeting notes\n- Owner: Alex\n- **Mission:** better medicines, sooner\n## Terms\n- **NPS:** net promoter score\n"
        XCTAssertEqual(Glossary.parse(markdown: notes, source: "notes.md").map(\.term), ["NPS"])
        XCTAssertEqual(Glossary.parse(markdown: "- **Mission:** better medicines, sooner", source: "glossary.md", wholeFileIsGlossary: true).map(\.term), ["Mission"])
    }

    func testMatchesWholeWordsPluralsAndLongestFirst() {
        let g = Glossary(entries: Glossary.parse(markdown: markdown, source: "glossary.md")
            + [GlossaryEntry(term: "Microbiome", aliases: ["Microbiome"], explanation: "all the microbes", source: "x")])
        let found = g.matches(in: "So the ADCs behave differently because the gut microbiome differs, and the linker breaks.")
        XCTAssertEqual(found.map(\.term), ["Antibody-drug conjugate (ADC)", "Gut microbiome", "Payload / linker"])
        // "microbiome" on its own matches the shorter entry.
        XCTAssertEqual(g.matches(in: "their microbiome data").map(\.term), ["Microbiome"])
        // Already shown terms are skipped; partial words never match.
        XCTAssertEqual(g.matches(in: "the gut microbiome", excluding: ["gut microbiome"]).map(\.term), ["Microbiome"])
        XCTAssertTrue(g.matches(in: "the gut microbiome", excluding: ["gut microbiome", "microbiome"]).isEmpty)
        XCTAssertTrue(g.matches(in: "adcomplex readout").isEmpty)
    }
}

final class ContextLibraryTests: XCTestCase {
    func testSortedAndWrapped() {
        let lib = ContextLibrary(documents: [
            ContextDocument(path: "b.md", text: "Bee"),
            ContextDocument(path: "a.md", text: "Ay"),
            ContextDocument(path: "empty.md", text: "   "),
        ])
        XCTAssertEqual(lib.documents.map(\.path), ["a.md", "b.md"])
        XCTAssertEqual(lib.fullText(), "<document path=\"a.md\">\nAy\n</document>\n\n<document path=\"b.md\">\nBee\n</document>")
        XCTAssertEqual(lib.text(for: "anything", budget: 10_000), lib.fullText())
    }

    func testRelevantPiecesWhenOverBudget() {
        let filler = String(repeating: "Office plants need water every week. ", count: 40)
        let lib = ContextLibrary(documents: [
            ContextDocument(path: "plants.md", text: filler),
            ContextDocument(path: "science.md", text: "Beta-glucuronidase is a bacterial enzyme that can switch SN-38 back on in the gut."),
            ContextDocument(path: "people.md", text: "Priya Shah is the CTO. Tom Reed is the CEO."),
        ])
        let text = lib.text(for: "what does beta-glucuronidase do to SN-38", budget: 400)
        XCTAssertTrue(text.contains("science.md"))
        XCTAssertFalse(text.contains("plants.md"))
        XCTAssertLessThanOrEqual(text.count, 520)
        XCTAssertEqual(lib.rankedChunks(for: "who is the CTO").first?.path, "people.md")
    }

    func testFrontMatterStripped() {
        let note = "---\narea: x\nupdated: 2026\n---\n# Title\nBody"
        XCTAssertEqual(ContextLibrary.stripFrontMatter(note), "# Title\nBody")
        XCTAssertEqual(ContextLibrary.stripFrontMatter("# No front matter"), "# No front matter")
    }

    func testLoadsFolderRecursively() throws {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: dir.appendingPathComponent("sub"), withIntermediateDirectories: true)
        try "Top".write(to: dir.appendingPathComponent("top.md"), atomically: true, encoding: .utf8)
        try "Nested".write(to: dir.appendingPathComponent("sub/nested.txt"), atomically: true, encoding: .utf8)
        try "skip".write(to: dir.appendingPathComponent("image.png"), atomically: true, encoding: .utf8)
        try "hidden".write(to: dir.appendingPathComponent(".hidden.md"), atomically: true, encoding: .utf8)
        let lib = ContextLibrary.load(from: dir)
        XCTAssertEqual(lib.documents.map(\.path), ["sub/nested.txt", "top.md"])
        try? FileManager.default.removeItem(at: dir)
    }

    /// The starter pack that ships with the app must load and carry a real glossary.
    func testStarterContextPack() throws {
        // Tests/UndertoneCoreTests/ContextTests.swift -> mac/ -> repository
        let repoRoot = URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
            .deletingLastPathComponent()
        let folder = repoRoot.appendingPathComponent("context")
        let lib = ContextLibrary.load(from: folder)
        XCTAssertGreaterThanOrEqual(lib.documents.count, 4, "starter pack files")
        XCTAssertLessThan(lib.totalCharacters, UndertoneSettings().claudeContextCharacters, "starter pack fits the cache budget")
        let glossary = Glossary.from(documents: lib.documents)
        XCTAssertGreaterThanOrEqual(glossary.entries.count, 50, "glossary entries")
        let hits = glossary.matches(in: "Churn is up, so we need the SOW signed before the proof of concept starts.")
        XCTAssertTrue(hits.contains { $0.term.lowercased().contains("churn") }, "churn found: \(hits.map(\.term))")
        XCTAssertTrue(hits.contains { $0.term.lowercased().contains("statement of work") })
        XCTAssertTrue(hits.contains { $0.term.lowercased().contains("proof of concept") })
    }
}
