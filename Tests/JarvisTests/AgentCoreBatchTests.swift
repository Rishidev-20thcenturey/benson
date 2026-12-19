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

/// Targets given as an element id, and clicks that fall back to a remembered position.
final class AgentCoreTargetTests: XCTestCase {

    private func node(id: Int = 7, role: String = "Button", title: String = "Send") -> AXNodeSnapshot {
        AXNodeSnapshot(id: id, role: role, title: title, value: nil, x: 600, y: 400, w: 80, h: 30)
    }

    private func frame() -> CapturedFrame {
        CapturedFrame(
            jpegData: Data(),
            logicalBounds: CGRect(x: 0, y: 0, width: 1512, height: 982),
            encodedSize: CGSize(width: 1024, height: 665),
            dHash: 0,
            captureMs: 1,
            isWindowCrop: false,
            redactedCount: 0,
            cursorInImage: nil
        )
    }

    func testClickWithAnIDBecomesAnAccessibilityPress() {
        let step = ActionStep(op: "click", id: 7, label: "Send")
        let resolved = JarvisOrchestrator.resolveIDTargetedPointerAction(step, node: node(), frame: frame())
        XCTAssertEqual(resolved.op, "ax_press")
        XCTAssertEqual(resolved.id, 7)
        XCTAssertEqual(resolved.label, "Send")
        XCTAssertNil(resolved.x)
        // Even when the id is not in the cache the step is routed to ax_press, which reports it clearly.
        let unknown = JarvisOrchestrator.resolveIDTargetedPointerAction(step, node: nil, frame: frame())
        XCTAssertEqual(unknown.op, "ax_press")
    }

    func testOtherPointerOpsAimAtTheElementCentreInModelSpace() throws {
        let step = ActionStep(op: "double_click", id: 7)
        let resolved = JarvisOrchestrator.resolveIDTargetedPointerAction(step, node: node(), frame: frame())
        XCTAssertEqual(resolved.op, "double_click")
        // Centre (640, 415) in logical points, projected into the 1024 px wide screenshot.
        let scale = 1024.0 / 1512.0
        XCTAssertEqual(try XCTUnwrap(resolved.x), 640.0 * scale, accuracy: 1.0)
        XCTAssertEqual(try XCTUnwrap(resolved.y), 415.0 * (665.0 / 982.0), accuracy: 1.0)

        // Without a screenshot the model works in logical points already.
        let noFrame = JarvisOrchestrator.resolveIDTargetedPointerAction(ActionStep(op: "hover", id: 7), node: node(), frame: nil)
        XCTAssertEqual(noFrame.x, 640)
        XCTAssertEqual(noFrame.y, 415)

        // Normalized coordinate models get normalized values.
        let normalized = JarvisOrchestrator.resolveIDTargetedPointerAction(
            ActionStep(op: "right_click", id: 7), node: node(), frame: frame(), coordinateSpace: .normalized1000
        )
        XCTAssertEqual(try XCTUnwrap(normalized.x), 640.0 / 1512.0 * 1000.0, accuracy: 2.0)
    }

    func testStepsWithCoordinatesOrWithoutAnIDAreLeftAlone() {
        let withCoords = ActionStep(op: "click", id: 7, x: 10, y: 20)
        XCTAssertEqual(JarvisOrchestrator.resolveIDTargetedPointerAction(withCoords, node: node(), frame: frame()).op, "click")
        let noTarget = ActionStep(op: "click")
        XCTAssertEqual(JarvisOrchestrator.resolveIDTargetedPointerAction(noTarget, node: nil, frame: frame()).op, "click")
        let unknownID = ActionStep(op: "hover", id: 99)
        let unresolved = JarvisOrchestrator.resolveIDTargetedPointerAction(unknownID, node: nil, frame: frame())
        XCTAssertNil(unresolved.x)
        XCTAssertTrue(JarvisOrchestrator.missingPointerTargetDetail(for: unresolved).contains("#99"))
        XCTAssertTrue(JarvisOrchestrator.missingPointerTargetDetail(for: noTarget).contains("missing x/y"))
        // Typing steps carry an id for ax_set_value and must never be rewritten.
        let typing = ActionStep(op: "ax_set_value", id: 7, text: "hi")
        XCTAssertEqual(JarvisOrchestrator.resolveIDTargetedPointerAction(typing, node: node(), frame: frame()).op, "ax_set_value")
    }

    func testASmallToggleIsNotReadAsAMissedClick() {
        // Wide 160 pt area barely moved (a checkbox tick is under 1% of it), but the tight area did: it changed.
        XCTAssertFalse(JarvisOrchestrator.clickLeftPixelsUnchanged(wideDiffBits: 0, tightDiffBits: 9))
        XCTAssertFalse(JarvisOrchestrator.clickLeftPixelsUnchanged(wideDiffBits: 1, tightDiffBits: 2))
        // Both areas look the same: the click really did nothing.
        XCTAssertTrue(JarvisOrchestrator.clickLeftPixelsUnchanged(wideDiffBits: 0, tightDiffBits: 0))
        XCTAssertTrue(JarvisOrchestrator.clickLeftPixelsUnchanged(wideDiffBits: 1, tightDiffBits: 1))
        // A wide change always counts, and with no tight reading the wide one decides as before.
        XCTAssertFalse(JarvisOrchestrator.clickLeftPixelsUnchanged(wideDiffBits: 5, tightDiffBits: 0))
        XCTAssertTrue(JarvisOrchestrator.clickLeftPixelsUnchanged(wideDiffBits: 1, tightDiffBits: nil))
        XCTAssertFalse(JarvisOrchestrator.clickLeftPixelsUnchanged(wideDiffBits: 2, tightDiffBits: nil))
    }

    func testARememberedCentreIsOnlyClickedWhenTheSameElementIsStillThere() {
        // Same control (hit-test lands on the label inside the button).
        XCTAssertTrue(AccessibilityEngine.cachedCenterStillMatches(
            snapshotRole: "Button", snapshotTitle: "Send", hitRole: "AXStaticText", hitTitle: "Send"
        ))
        XCTAssertTrue(AccessibilityEngine.cachedCenterStillMatches(
            snapshotRole: "Button", snapshotTitle: "Send message", hitRole: "AXButton", hitTitle: "send"
        ))
        // After a re-render a different control sits at the old spot: refuse.
        XCTAssertFalse(AccessibilityEngine.cachedCenterStillMatches(
            snapshotRole: "Button", snapshotTitle: "Send", hitRole: "AXButton", hitTitle: "Delete"
        ))
        XCTAssertFalse(AccessibilityEngine.cachedCenterStillMatches(
            snapshotRole: "Button", snapshotTitle: "Send", hitRole: "AXGroup", hitTitle: ""
        ))
        // Untitled elements must at least keep their role.
        XCTAssertTrue(AccessibilityEngine.cachedCenterStillMatches(
            snapshotRole: "Button", snapshotTitle: "", hitRole: "AXButton", hitTitle: "anything"
        ))
        XCTAssertFalse(AccessibilityEngine.cachedCenterStillMatches(
            snapshotRole: "Button", snapshotTitle: "", hitRole: "AXLink", hitTitle: ""
        ))
    }
}

/// Background Mode is honest about which steps need the front window.
final class AgentCoreBackgroundModeTests: XCTestCase {

    func testOnlySilentAccessibilityPressesStayInTheBackground() {
        XCTAssertFalse(BackgroundModePolicy.needsForeground(op: "ax_press", detail: " AXPress #12"))
        XCTAssertFalse(BackgroundModePolicy.needsForeground(op: "click", detail: " Background AXPress at (512,300)"))
        XCTAssertFalse(BackgroundModePolicy.needsForeground(op: "open_url", detail: " Opened https://example.com"))
        XCTAssertFalse(BackgroundModePolicy.needsForeground(op: "read_text", detail: " TEXT OF Mail"))
        // Typing and keys always go to the app in front.
        XCTAssertTrue(BackgroundModePolicy.needsForeground(op: "type_text", detail: " typed 12 chars"))
        XCTAssertTrue(BackgroundModePolicy.needsForeground(op: "key", detail: " key return"))
        XCTAssertTrue(BackgroundModePolicy.needsForeground(op: "hotkey", detail: " hotkey cmd+a"))
        // A click that accessibility could not deliver falls back to a real click.
        XCTAssertTrue(BackgroundModePolicy.needsForeground(op: "click", detail: " background click (512,300) (cursor restored)"))
        XCTAssertTrue(BackgroundModePolicy.needsForeground(op: "ax_press", detail: " Background click-and-restore on AX #4"))
    }

    func testForegroundStepsAreCountedFromResultLines() {
        let lines = [
            "OK click: Background AXPress at (512,300)",
            "OK type_text: typed 12 chars into TextField \"Message\"",
            "OK key: key return",
            "ERR hotkey: not executed: an earlier step in this batch failed",
            "NOTE: Pixels immediately around the click did not change"
        ]
        XCTAssertEqual(BackgroundModePolicy.foregroundSteps(inResultLines: lines), 2, "failed and unexecuted steps are not counted")
        XCTAssertEqual(BackgroundModePolicy.foregroundSteps(inResultLines: []), 0)
        XCTAssertEqual(BackgroundModePolicy.logLine(steps: 1), "Background Mode: 1 step needed the front window")
        XCTAssertTrue(BackgroundModePolicy.explanation(steps: 2).contains("2 steps needed the front window"))
        XCTAssertFalse(BackgroundModePolicy.explanation(steps: 2).contains("\u{2014}"))
    }
}
