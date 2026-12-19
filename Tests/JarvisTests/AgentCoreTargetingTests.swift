import CoreGraphics
import Foundation
import XCTest
@testable import JarvisCore

/// Targets named by the model and found when the step runs, plus local waiting.
final class AgentCoreTargetingTests: XCTestCase {

    private func node(
        _ id: Int,
        _ role: String,
        _ title: String,
        x: Int,
        y: Int,
        w: Int = 80,
        h: Int = 28,
        value: String? = nil,
        enabled: Bool? = nil
    ) -> AXNodeSnapshot {
        AXNodeSnapshot(id: id, role: role, title: title, value: value, x: x, y: y, w: w, h: h, isEnabled: enabled)
    }

    // MARK: - Label matching

    func testExactTitleBeatsPartialMatches() throws {
        let elements = [
            node(1, "Button", "Send feedback", x: 10, y: 10),
            node(2, "Button", "Send", x: 300, y: 500),
            node(3, "StaticText", "Sending is disabled", x: 10, y: 60)
        ]
        let match = try XCTUnwrap(TargetResolver.bestMatch(label: "send", in: elements))
        XCTAssertEqual(match.node.id, 2)
        XCTAssertEqual(match.ties, 0)
    }

    func testRoleNarrowsTheMatch() throws {
        let elements = [
            node(1, "StaticText", "Search", x: 10, y: 10),
            node(2, "TextField", "Search", x: 10, y: 40, w: 300),
            node(3, "Button", "Search", x: 320, y: 40)
        ]
        XCTAssertEqual(try XCTUnwrap(TargetResolver.bestMatch(label: "Search", role: "field", in: elements)).node.id, 2)
        XCTAssertEqual(try XCTUnwrap(TargetResolver.bestMatch(label: "Search", role: "button", in: elements)).node.id, 3)
        // AX-prefixed roles from a live hit-test normalize the same way.
        XCTAssertEqual(TargetResolver.normalizedRole("AXButton"), "button")
        XCTAssertTrue(TargetResolver.isInteractive(role: "AXPopUpButton"))
        XCTAssertFalse(TargetResolver.isInteractive(role: "AXGroup"))
    }

    func testNearPicksBetweenSameNamedElements() throws {
        // Two "Edit" buttons, one per card.
        let elements = [
            node(1, "StaticText", "Shipping address", x: 40, y: 100, w: 200),
            node(2, "Button", "Edit", x: 600, y: 100),
            node(3, "StaticText", "Billing address", x: 40, y: 400, w: 200),
            node(4, "Button", "Edit", x: 600, y: 400)
        ]
        let ambiguous = try XCTUnwrap(TargetResolver.bestMatch(label: "Edit", in: elements))
        XCTAssertEqual(ambiguous.ties, 1, "without `near` the caller is told the label was ambiguous")
        XCTAssertEqual(ambiguous.node.id, 2, "and the first in reading order is used")

        let billing = try XCTUnwrap(TargetResolver.bestMatch(label: "Edit", near: "Billing address", in: elements))
        XCTAssertEqual(billing.node.id, 4)
        XCTAssertEqual(billing.ties, 0)
        let shipping = try XCTUnwrap(TargetResolver.bestMatch(label: "Edit", near: "Shipping", in: elements))
        XCTAssertEqual(shipping.node.id, 2)
    }

    func testDisabledAndUnrelatedElementsDoNotMatch() {
        let elements = [
            node(1, "Button", "Submit", x: 10, y: 10, enabled: false),
            node(2, "Button", "Cancel", x: 100, y: 10)
        ]
        XCTAssertNil(TargetResolver.bestMatch(label: "Export", in: elements))
        XCTAssertNil(TargetResolver.bestMatch(label: "", in: elements))
        // A disabled exact match is still found (the press then reports what happened), but it loses to an enabled one.
        let both = [
            node(1, "Button", "Save", x: 10, y: 10, enabled: false),
            node(2, "Button", "Save", x: 10, y: 300, enabled: true)
        ]
        XCTAssertEqual(TargetResolver.bestMatch(label: "Save", in: both)?.node.id, 2)
    }

    func testFieldsAreFoundByPlaceholderOrValue() throws {
        let elements = [
            node(1, "TextField", "", x: 10, y: 10, w: 300, value: "Type a message"),
            node(2, "Button", "Attach", x: 320, y: 10)
        ]
        XCTAssertEqual(try XCTUnwrap(TargetResolver.bestMatch(label: "Type a message", in: elements)).node.id, 1)
    }

    func testTextScoreLadder() {
        XCTAssertEqual(TargetResolver.textScore(label: "Send", candidate: "send"), 100)
        XCTAssertEqual(TargetResolver.textScore(label: "Send", candidate: "Send message"), 70)
        XCTAssertEqual(TargetResolver.textScore(label: "message", candidate: "Send message now"), 55)
        XCTAssertEqual(TargetResolver.textScore(label: "end", candidate: "Send"), 40)
        XCTAssertEqual(TargetResolver.textScore(label: "Send message", candidate: "Send"), 35)
        XCTAssertEqual(TargetResolver.textScore(label: "Export", candidate: "Send"), 0)
        XCTAssertEqual(TargetResolver.textScore(label: "Save...", candidate: "Save…"), 100, "trailing dots and ellipses are ignored")
    }

    // MARK: - Snapping near-miss clicks

    func testNearMissClickSnapsOntoTheElement() throws {
        let elements = [node(1, "Button", "Send", x: 600, y: 400, w: 80, h: 30)]
        // 6 pt left of the button.
        let snapped = try XCTUnwrap(TargetResolver.snapTarget(for: CGPoint(x: 594, y: 415), in: elements))
        XCTAssertEqual(snapped.node.id, 1)
        XCTAssertEqual(snapped.distance, 6, accuracy: 0.01)
        XCTAssertTrue(CGRect(x: 600, y: 400, width: 80, height: 30).contains(snapped.point))
        XCTAssertEqual(snapped.point.y, 415, "only the axis that missed moves")
    }

    func testClicksOnOrFarFromElementsAreLeftAlone() {
        let elements = [
            node(1, "Button", "Send", x: 600, y: 400, w: 80, h: 30),
            node(2, "StaticText", "Label", x: 100, y: 100, w: 80, h: 20)
        ]
        XCTAssertNil(TargetResolver.snapTarget(for: CGPoint(x: 640, y: 415), in: elements), "already on the button")
        XCTAssertNil(TargetResolver.snapTarget(for: CGPoint(x: 560, y: 415), in: elements), "40 pt away is a different target")
        XCTAssertNil(TargetResolver.snapTarget(for: CGPoint(x: 95, y: 110), in: elements), "static text is not a click target")
        XCTAssertNil(TargetResolver.snapTarget(for: CGPoint(x: 594, y: 415), in: []))
    }

    func testSnapChoosesTheNearestOfTwoNeighbours() throws {
        let elements = [
            node(1, "Button", "Back", x: 100, y: 100, w: 40, h: 30),
            node(2, "Button", "Next", x: 152, y: 100, w: 40, h: 30)
        ]
        // In the 12 pt gap, 3 pt from Back and 9 pt from Next.
        XCTAssertEqual(try XCTUnwrap(TargetResolver.snapTarget(for: CGPoint(x: 143, y: 115), in: elements)).node.id, 1)
    }

    func testDescribeNamesTheElement() {
        XCTAssertEqual(TargetResolver.describe(role: "AXButton", title: "Send"), "Button \"Send\"")
        XCTAssertEqual(TargetResolver.describe(role: "Link", title: ""), "Link")
        XCTAssertEqual(TargetResolver.describe(role: "", title: "Send"), "\"Send\"")
        XCTAssertEqual(TargetResolver.describe(role: "", title: ""), "")
        let long = TargetResolver.describe(role: "Button", title: String(repeating: "a", count: 90))
        XCTAssertTrue(long.hasSuffix("...\""))
        XCTAssertLessThan(long.count, 60)
    }

    func testTypingResultSaysWhereTheTextWent() {
        XCTAssertEqual(JarvisOrchestrator.typedDetail(charCount: 12, focusName: "TextField \"Message\""), "typed 12 chars into TextField \"Message\"")
        XCTAssertEqual(JarvisOrchestrator.typedDetail(charCount: 12, focusName: nil), "typed 12 chars")
        XCTAssertEqual(JarvisOrchestrator.typedDetail(charCount: 3, focusName: ""), "typed 3 chars")
    }

    // MARK: - Waiting

    func testWaitTimeoutsAreClamped() {
        XCTAssertEqual(WaitPolicy.clampedTimeout(nil, defaultMs: WaitPolicy.defaultWaitForTimeoutMs), 3000)
        XCTAssertEqual(WaitPolicy.clampedTimeout(nil, defaultMs: WaitPolicy.defaultExpectTimeoutMs), 2500)
        XCTAssertEqual(WaitPolicy.clampedTimeout(5, defaultMs: 3000), WaitPolicy.minTimeoutMs)
        XCTAssertEqual(WaitPolicy.clampedTimeout(600_000, defaultMs: 3000), WaitPolicy.maxTimeoutMs)
        XCTAssertEqual(WaitPolicy.clampedTimeout(8000, defaultMs: 3000), 8000)
    }

    // MARK: - Schema and plumbing

    func testNewTargetActionsDecodeAndAreInTheSchema() throws {
        let json = #"{"op":"press","label":"Edit","role":"button","near":"Billing address","expect":"Edit billing address","timeout_ms":4000}"#
        let step = try JSONDecoder().decode(ActionStep.self, from: Data(json.utf8))
        XCTAssertEqual(step.op, "press")
        XCTAssertEqual(step.label, "Edit")
        XCTAssertEqual(step.role, "button")
        XCTAssertEqual(step.near, "Billing address")
        XCTAssertEqual(step.expect, "Edit billing address")
        XCTAssertEqual(step.timeout_ms, 4000)
        // Retargeting keeps the new fields.
        XCTAssertEqual(step.retargeted(op: "press", x: 1, y: 2).expect, "Edit billing address")

        let props = try XCTUnwrap(JarvisPrompts.executeBatchJSONSchema["properties"] as? [String: Any])
        let actions = try XCTUnwrap(props["actions"] as? [String: Any])
        let items = try XCTUnwrap(actions["items"] as? [String: Any])
        let itemProps = try XCTUnwrap(items["properties"] as? [String: Any])
        let ops = try XCTUnwrap((itemProps["op"] as? [String: Any])?["enum"] as? [String])
        XCTAssertTrue(ops.contains("press"))
        XCTAssertTrue(ops.contains("wait_for"))
        for key in ["role", "near", "expect", "timeout_ms"] {
            XCTAssertNotNil(itemProps[key], "\(key) is documented in the schema, not the system prompt")
        }
        XCTAssertLessThan(JarvisPrompts.systemPrompt.count, 2500)
    }

    func testPressIsCheckedLikeAClickAndCountsForRepetition() throws {
        // A label that names a risky control is caught for `press` exactly as for a click.
        let risk = try XCTUnwrap(SafetyGate.evaluateRisk(
            for: ActionStep(op: "press", label: "Delete account"),
            frontmostApp: "Safari",
            targetElementTitle: "Delete account"
        ))
        XCTAssertFalse(risk.hardBlocked)
        // Pressing Benson's own UI or a Privacy Shield app is refused outright.
        XCTAssertEqual(SafetyGate.evaluateRisk(for: ActionStep(op: "press", label: "OK"), targetBundleID: "com.apple.SecurityAgent")?.hardBlocked, true)
        // Repeating the same press is seen by the repetition breaker; different labels are not the same action.
        let a = JarvisOrchestrator.actionSignature(for: [ActionStep(op: "press", label: "Next")])
        let b = JarvisOrchestrator.actionSignature(for: [ActionStep(op: "press", label: "next")])
        let c = JarvisOrchestrator.actionSignature(for: [ActionStep(op: "press", label: "Back")])
        XCTAssertEqual(a, b)
        XCTAssertNotEqual(a, c)
        XCTAssertEqual(JarvisOrchestrator.narratingStatusLabel(for: ActionStep(op: "press", label: "Next")), "Clicking")
        XCTAssertEqual(JarvisOrchestrator.narratingStatusLabel(for: ActionStep(op: "wait_for", text: "Done")), "Waiting")
        XCTAssertTrue(JarvisOrchestrator.renumberedIDDetail(12).contains("#12"))
    }
}

/// Targets for apps without accessibility data, marks for models that cannot place pixels, and click scoring.
final class AgentCoreGroundingTests: XCTestCase {

    private func frame() -> CapturedFrame {
        CapturedFrame(
            jpegData: Data(),
            logicalBounds: CGRect(x: 0, y: 0, width: 1000, height: 500),
            encodedSize: CGSize(width: 500, height: 250),
            dHash: 0,
            captureMs: 1,
            isWindowCrop: false,
            redactedCount: 0,
            cursorInImage: nil
        )
    }

    private func hit(_ text: String, x: CGFloat, y: CGFloat) -> OCRHit {
        OCRHit(text: text, center: CGPoint(x: x, y: y), frame: CGRect(x: x - 20, y: y - 8, width: 40, height: 16), confidence: 0.9)
    }

    func testOnScreenTextBecomesTargetsInScreenshotCoordinates() throws {
        let hits = [
            hit("Send", x: 800, y: 400),
            hit("File", x: 40, y: 20),
            hit("Edit", x: 120, y: 21),
            hit("x", x: 5, y: 5),
            hit("Send", x: 800, y: 400),
            hit("Off screen", x: 4000, y: 100)
        ]
        let block = try XCTUnwrap(JarvisOrchestrator.formatOCRTargets(hits, frame: frame()))
        let lines = block.split(separator: "\n").map(String.init)
        XCTAssertTrue(lines[0].hasPrefix("ON-SCREEN TEXT"))
        // Reading order, half-scale coordinates (the screenshot is 500 px wide for a 1000 pt screen).
        XCTAssertEqual(Array(lines.dropFirst()), ["\"File\" @(20,10)", "\"Edit\" @(60,11)", "\"Send\" @(400,200)"])
        XCTAssertNil(JarvisOrchestrator.formatOCRTargets([], frame: frame()))
        XCTAssertNil(JarvisOrchestrator.formatOCRTargets([hit("?", x: 1, y: 1)], frame: frame()))
        // Normalized-coordinate models get normalized targets.
        let normalized = try XCTUnwrap(JarvisOrchestrator.formatOCRTargets([hit("Send", x: 800, y: 400)], frame: frame(), coordinateSpace: .normalized1000))
        XCTAssertTrue(normalized.contains("\"Send\" @(800,800)"))
        // The list is capped.
        let many = (0..<120).map { hit("Row \($0)", x: 100, y: CGFloat(10 + $0 * 4)) }
        let capped = try XCTUnwrap(JarvisOrchestrator.formatOCRTargets(many, frame: frame(), maxLines: 40))
        XCTAssertEqual(capped.split(separator: "\n").count, 41)
    }

    func testNumberedMarksAreOffUnlessEnabledAndOnlyOnControls() {
        let desktop = DesktopContextSnapshot(
            appName: "App",
            bundleID: "x",
            pid: 1,
            windowTitle: "",
            windowFrame: .zero,
            screenSize: CGSize(width: 1000, height: 500),
            elements: [
                AXNodeSnapshot(id: 1, role: "Button", title: "OK", value: nil, x: 10, y: 10, w: 60, h: 24),
                AXNodeSnapshot(id: 2, role: "StaticText", title: "Hello", value: nil, x: 10, y: 50, w: 60, h: 20),
                AXNodeSnapshot(id: 3, role: "Link", title: "More", value: nil, x: 10, y: 90, w: 60, h: 20),
                AXNodeSnapshot(id: 4, role: "Button", title: "Tiny", value: nil, x: 10, y: 130, w: 2, h: 2)
            ],
            secureFieldRects: [],
            elapsedMs: 1
        )
        XCTAssertTrue(JarvisOrchestrator.buildSoMBadges(from: desktop).isEmpty, "Claude models and the default keep clean screenshots")
        let marks = JarvisOrchestrator.buildSoMBadges(from: desktop, enabled: true)
        XCTAssertEqual(marks.map(\.id), [1, 3], "the mark number is the element id that click {id} accepts")
        XCTAssertEqual(marks.first?.logicalRect, CGRect(x: 10, y: 10, width: 60, height: 24))
    }

    func testClickAccuracyIsScoredPerModel() {
        let samples = [
            ClickSample(model: "claude-haiku-5-5", landedOnControl: true, snapped: false, changedNothing: false, failed: false),
            ClickSample(model: "claude-haiku-5-5", landedOnControl: true, snapped: false, changedNothing: false, failed: false),
            ClickSample(model: "claude-haiku-5-5", landedOnControl: false, snapped: true, changedNothing: false, failed: false),
            ClickSample(model: "qwen3-vl", landedOnControl: false, snapped: false, changedNothing: true, failed: false),
            ClickSample(model: "qwen3-vl", landedOnControl: true, snapped: false, changedNothing: false, failed: false)
        ]
        let scores = ClickAccuracy.summarize(samples)
        XCTAssertEqual(scores["claude-haiku-5-5"]?.clicks, 3)
        XCTAssertEqual(scores["claude-haiku-5-5"]?.onControl, 2)
        XCTAssertEqual(scores["claude-haiku-5-5"]?.snapped, 1)
        XCTAssertEqual(scores["claude-haiku-5-5"]?.onControlRate ?? 0, 2.0 / 3.0, accuracy: 0.001)
        XCTAssertEqual(scores["qwen3-vl"]?.changedNothing, 1)
        XCTAssertEqual(scores["qwen3-vl"]?.troubleRate ?? 0, 0.5, accuracy: 0.001)
        XCTAssertEqual(
            ClickAccuracy.line(model: "claude-haiku-5-5", summary: scores["claude-haiku-5-5"] ?? ClickAccuracySummary()),
            "Click accuracy (claude-haiku-5-5): 3 clicks, 2 on a control, 1 snapped"
        )

        let log = ClickAccuracyLog()
        XCTAssertNil(log.summaryLine(since: 0))
        samples.forEach { log.record($0) }
        XCTAssertEqual(log.count, 5)
        XCTAssertNil(log.summaryLine(since: 5), "a task that clicked nothing logs nothing")
        XCTAssertEqual(log.summaryLine(since: 3), "Click accuracy (qwen3-vl): 2 clicks, 1 on a control, 1 changed nothing")
        log.reset()
        XCTAssertEqual(log.count, 0)
    }

    func testPromptPrefersNamedTargets() {
        XCTAssertTrue(JarvisPrompts.systemPrompt.contains("`press` (a control by its visible label)"))
        XCTAssertTrue(JarvisPrompts.systemPrompt.contains("or an element `id`"))
        XCTAssertLessThan(JarvisPrompts.systemPrompt.count, 2500)
    }
}
