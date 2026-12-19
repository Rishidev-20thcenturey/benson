import CoreGraphics
import Foundation
import XCTest
@testable import JarvisCore

/// Pins the rule that keeps Benson's agent cursor from being left on screen: every move arms a hide
/// timer, a later move re-arms it, and `hideAgentCursor()` clears the point at once.
final class AgentCursorHideTests: XCTestCase {

    @MainActor
    private func waitUntil(timeout: TimeInterval, _ condition: () -> Bool) async -> Bool {
        let deadline = Date().addingTimeInterval(timeout)
        while Date() < deadline {
            if condition() { return true }
            try? await Task.sleep(nanoseconds: 10_000_000)
        }
        return condition()
    }

    @MainActor
    func testMoveAutoHidesAndBothAccessorsStayInStep() async {
        let state = AppState.shared
        state.hideAgentCursor()
        defer { state.hideAgentCursor() }

        state.moveAgentCursor(to: CGPoint(x: 40, y: 900), clicked: false, autoHideAfter: 0.05)
        XCTAssertEqual(state.agentCursorPoint, CGPoint(x: 40, y: 900))
        XCTAssertEqual(CursorOverlayState.shared.agentCursorPoint, CGPoint(x: 40, y: 900))

        let hidden = await waitUntil(timeout: 2.0) { CursorOverlayState.shared.agentCursorPoint == nil }
        XCTAssertTrue(hidden, "A move must always schedule its own hide")
        XCTAssertNil(state.agentCursorPoint)
    }

    @MainActor
    func testLaterMoveRearmsTheHideTimer() async {
        let state = AppState.shared
        state.hideAgentCursor()
        defer { state.hideAgentCursor() }

        state.moveAgentCursor(to: CGPoint(x: 10, y: 10), autoHideAfter: 0.05)
        // A glide frame that lands after the first one replaces its timer rather than leaving none.
        state.moveAgentCursor(to: CGPoint(x: 20, y: 20), autoHideAfter: 0.3)
        try? await Task.sleep(nanoseconds: 120_000_000)
        XCTAssertEqual(state.agentCursorPoint, CGPoint(x: 20, y: 20), "The newer timer decides")

        let hidden = await waitUntil(timeout: 2.0) { state.agentCursorPoint == nil }
        XCTAssertTrue(hidden)
    }

    @MainActor
    func testHideClearsAtOnceAndAMoveAfterwardsStillHidesItself() async {
        let state = AppState.shared
        state.hideAgentCursor()
        defer { state.hideAgentCursor() }

        state.moveAgentCursor(to: CGPoint(x: 5, y: 5), clicked: true, autoHideAfter: 5)
        state.hideAgentCursor()
        XCTAssertNil(state.agentCursorPoint)
        XCTAssertNil(CursorOverlayState.shared.agentCursorPoint)

        // A late glide frame arriving after the final hide shows the cursor only until its own timer fires.
        state.moveAgentCursor(to: CGPoint(x: 6, y: 6), autoHideAfter: 0.05)
        let hidden = await waitUntil(timeout: 2.0) { state.agentCursorPoint == nil }
        XCTAssertTrue(hidden)
    }
}
