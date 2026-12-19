import AppKit
import CoreText
import Foundation
import XCTest
@testable import JarvisCore

/// `read_text`: the words in a window, page or PDF, read without acting on anything.
final class AgentCoreReadingTests: XCTestCase {

    private func makePDF(pages: [String]) throws -> URL {
        let url = FileManager.default.temporaryDirectory
            .appendingPathComponent("benson-read-\(UUID().uuidString).pdf")
        var box = CGRect(x: 0, y: 0, width: 612, height: 792)
        let ctx = try XCTUnwrap(CGContext(url as CFURL, mediaBox: &box, nil))
        for text in pages {
            ctx.beginPDFPage(nil)
            let attributed = NSAttributedString(string: text, attributes: [.font: NSFont.systemFont(ofSize: 18)])
            let line = CTLineCreateWithAttributedString(attributed)
            ctx.textPosition = CGPoint(x: 72, y: 700)
            CTLineDraw(line, ctx)
            ctx.endPDFPage()
        }
        ctx.closePDF()
        return url
    }

    func testAssembleKeepsReadingOrderDropsRepeatsAndCaps() {
        let joined = WindowTextReader.assemble(["  Inbox  ", "", "Re: Invoice 4471", "Re: Invoice 4471", "Hi Sam,\n\n  the total is $412.  "])
        XCTAssertEqual(joined.text, "Inbox\nRe: Invoice 4471\nHi Sam,\nthe total is $412.")
        XCTAssertFalse(joined.truncated)

        let capped = WindowTextReader.assemble(["aaaaaaaaaa", "bbbbbbbbbb", "cccccccccc"], maxChars: 15)
        XCTAssertTrue(capped.truncated)
        XCTAssertLessThanOrEqual(capped.text.count, 16)
        XCTAssertTrue(capped.text.hasPrefix("aaaaaaaaaa\nbbbb"))
        XCTAssertFalse(capped.text.contains("c"))

        XCTAssertEqual(WindowTextReader.assemble([]).text, "")
        XCTAssertEqual(WindowTextReader.assemble(["   ", "\n"]).text, "")
    }

    func testResultIsLabelledWithWhereItCameFrom() {
        let full = WindowTextReader.ReadResult(ok: true, text: "Hello", source: "accessibility")
        XCTAssertEqual(WindowTextReader.formatted(full, app: "Mail", windowTitle: "Re: Invoice"), "TEXT OF Mail: Re: Invoice (from accessibility):\nHello")
        let cut = WindowTextReader.ReadResult(ok: true, text: "Hello", source: "pdf", truncated: true)
        XCTAssertEqual(WindowTextReader.formatted(cut, app: "Preview", windowTitle: ""), "TEXT OF Preview (from pdf, cut off at 5 characters):\nHello")
    }

    func testPageScriptIsFixedAndReadOnly() {
        let script = WindowTextReader.pageTextScript(maxChars: 8000)
        XCTAssertTrue(script.contains("innerText"))
        XCTAssertTrue(script.contains("8000"))
        // Nothing in it writes, navigates, or talks to the network.
        for forbidden in ["fetch(", "XMLHttpRequest", "cookie", "localStorage", "location", "submit(", "eval(", "="  + ">"] {
            XCTAssertFalse(script.contains(forbidden), forbidden)
        }
        XCTAssertEqual(script, WindowTextReader.pageTextScript(maxChars: 8000), "the same bytes every time")
    }

    func testPDFTextIsReadPageByPage() throws {
        let url = try makePDF(pages: ["Invoice 4471 total due", "Second page terms"])
        defer { try? FileManager.default.removeItem(at: url) }
        let result = try XCTUnwrap(WindowTextReader.readPDFText(at: url))
        XCTAssertTrue(result.ok)
        XCTAssertEqual(result.source, "pdf")
        XCTAssertTrue(result.text.contains("[page 1 of 2]"))
        XCTAssertTrue(result.text.contains("Invoice 4471 total due"))
        XCTAssertTrue(result.text.contains("[page 2 of 2]"))
        XCTAssertTrue(result.text.contains("Second page terms"))
        XCTAssertFalse(result.truncated)

        let capped = try XCTUnwrap(WindowTextReader.readPDFText(at: url, maxChars: 30))
        XCTAssertTrue(capped.truncated)
        XCTAssertLessThanOrEqual(capped.text.count, 31)
    }

    func testNonPDFAndMissingFilesAreNotRead() {
        XCTAssertNil(WindowTextReader.readPDFText(at: URL(fileURLWithPath: "/tmp/notes.txt")))
        XCTAssertNil(WindowTextReader.readPDFText(at: URL(fileURLWithPath: "/nonexistent/\(UUID().uuidString).pdf")))
    }

    func testReadTextIsAnObserveFirstReadOnlyAction() throws {
        // Its output has to be seen on a follow-up turn before the task can finish.
        XCTAssertTrue(JarvisOrchestrator.observeRequiredOps.contains("read_text"))
        XCTAssertTrue(JarvisOrchestrator.shouldForceObserveNext(
            actions: [ActionStep(op: "read_text")],
            ranHover: false,
            ranNavigationOrSearch: false,
            anyActionFailed: false,
            isMultiPartGoal: false,
            planDone: true,
            reusedExistingTab: false,
            turn: 1,
            maxTurns: 30
        ))
        XCTAssertEqual(JarvisOrchestrator.narratingStatusLabel(for: ActionStep(op: "read_text")), "Reading")
        // Reading needs no confirmation, in or out of a tainted session.
        XCTAssertNil(SafetyGate.evaluateRisk(for: ActionStep(op: "read_text"), frontmostApp: "Mail", webTainted: true))
        let props = try XCTUnwrap(JarvisPrompts.executeBatchJSONSchema["properties"] as? [String: Any])
        let items = try XCTUnwrap((props["actions"] as? [String: Any])?["items"] as? [String: Any])
        let ops = try XCTUnwrap(((items["properties"] as? [String: Any])?["op"] as? [String: Any])?["enum"] as? [String])
        XCTAssertTrue(ops.contains("read_text"))
    }
}
