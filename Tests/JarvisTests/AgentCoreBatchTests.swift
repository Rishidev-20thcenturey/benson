import CoreGraphics
import Foundation
import XCTest
@testable import JarvisCore

/// Batch execution rules: stop at the first failed step, label results, and never press keys after a dead click.
final class AgentCoreBatchTests: XCTestCase {

    func testResultLinesArePrefixedOKOrERR() {
        XCTAssertEqual(
            BatchExecutionPolicy.resultLine(op: "click", detail: "click (512,300)", failed: false),
            "OK click: click (512,300)"
        )
        XCTAssertEqual(
            BatchExecutionPolicy.resultLine(op: "ocr_click", detail: "OCR did not find 'Search'", failed: true),
            "ERR ocr_click: OCR did not find 'Search'"
        )
    }

    func testRemainingStepsAreReportedAsNotExecuted() {
        let rest = [
            ActionStep(op: "type_text", text: "hello"),
            ActionStep(op: "key", key: "return")
        ]
        let lines = BatchExecutionPolicy.notExecutedLines(for: rest)
        XCTAssertEqual(lines.count, 2)
        XCTAssertEqual(lines[0], "ERR type_text: not executed: an earlier step in this batch failed")
        XCTAssertEqual(lines[1], "ERR key: not executed: an earlier step in this batch failed")
        XCTAssertTrue(BatchExecutionPolicy.notExecutedLines(for: []).isEmpty)
    }

    func testKeysAreHeldBackAfterAClickThatChangedNothing() {
        // The click missed (pixels unchanged) and nothing editable has focus: Return would land elsewhere.
        XCTAssertTrue(BatchExecutionPolicy.shouldStopBeforeKeys(
            previousClickUnchanged: true, nextOp: "key", focusIsTextInput: false
        ))
        XCTAssertTrue(BatchExecutionPolicy.shouldStopBeforeKeys(
            previousClickUnchanged: true, nextOp: "hotkey", focusIsTextInput: false
        ))
        // Clicking an already-focused field changes no pixels, and the keys are still wanted.
        XCTAssertFalse(BatchExecutionPolicy.shouldStopBeforeKeys(
            previousClickUnchanged: true, nextOp: "hotkey", focusIsTextInput: true
        ))
        // A click that changed the screen never blocks the keys that follow.
        XCTAssertFalse(BatchExecutionPolicy.shouldStopBeforeKeys(
            previousClickUnchanged: false, nextOp: "key", focusIsTextInput: false
        ))
        // Non-key steps are covered by their own guards (type_text has the focus check).
        XCTAssertFalse(BatchExecutionPolicy.shouldStopBeforeKeys(
            previousClickUnchanged: true, nextOp: "type_text", focusIsTextInput: false
        ))
        XCTAssertFalse(BatchExecutionPolicy.shouldStopBeforeKeys(
            previousClickUnchanged: true, nextOp: "scroll", focusIsTextInput: false
        ))
    }
}
