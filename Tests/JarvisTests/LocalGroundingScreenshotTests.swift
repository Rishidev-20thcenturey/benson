import Foundation
import XCTest
@testable import JarvisCore

/// The local click model's readiness signal in the screenshot decision: a first turn whose first step presses
/// a control the accessibility list names may go without a planner screenshot, and nothing else changes.
final class LocalGroundingScreenshotTests: XCTestCase {

    private func target(
        _ command: String,
        turn: Int = 1,
        ready: Bool = true,
        forced: Bool = false,
        recovering: Bool = false
    ) -> String? {
        ScreenshotPolicy.localGroundingTarget(
            command: command,
            turn: turn,
            localGroundingReady: ready,
            forced: forced,
            recovering: recovering
        )
    }

    // MARK: - Which control the first step presses

    func testFirstPressTargetReadsTheFirstNamedControl() {
        XCTAssertEqual(ScreenshotPolicy.firstPressTarget(inCommand: "click Subscribe and then turn on notifications"), "subscribe")
        XCTAssertEqual(ScreenshotPolicy.firstPressTarget(inCommand: "Please click the Save button then close the window"), "save")
        XCTAssertEqual(ScreenshotPolicy.firstPressTarget(inCommand: "turn on Wi-Fi and open Safari"), "wi-fi")
        XCTAssertEqual(ScreenshotPolicy.firstPressTarget(inCommand: "tap on Downloads in the sidebar"), "downloads")
        XCTAssertEqual(ScreenshotPolicy.firstPressTarget(inCommand: "press play, then turn the volume up"), "play")
    }

    func testFirstPressTargetRefusesKeysVagueTargetsAndScreenQuestions() {
        XCTAssertNil(ScreenshotPolicy.firstPressTarget(inCommand: "press enter and wait"))
        XCTAssertNil(ScreenshotPolicy.firstPressTarget(inCommand: "press cmd+s and close it"))
        XCTAssertNil(ScreenshotPolicy.firstPressTarget(inCommand: "click this and then save"))
        XCTAssertNil(ScreenshotPolicy.firstPressTarget(inCommand: "click that button and then the next one"))
        XCTAssertNil(ScreenshotPolicy.firstPressTarget(inCommand: "click Download Original Full Resolution Image Files and close"))
        XCTAssertNil(ScreenshotPolicy.firstPressTarget(inCommand: "click what's on screen and describe it"))
        XCTAssertNil(ScreenshotPolicy.firstPressTarget(inCommand: "open youtube and play lofi"))
        XCTAssertNil(ScreenshotPolicy.firstPressTarget(inCommand: "write an email to Sam"))
        XCTAssertNil(ScreenshotPolicy.firstPressTarget(inCommand: ""))
    }

    // MARK: - When the skip may apply

    func testOnlyAReadyModelOnAFirstTurnThatIsNotStuckOrForced() {
        let command = "click Subscribe and then turn on notifications"
        XCTAssertEqual(target(command), "subscribe")
        XCTAssertNil(target(command, ready: false), "not ready: the screenshot stays")
        XCTAssertNil(target(command, turn: 2), "later turns keep their screenshot")
        XCTAssertNil(target(command, forced: true), "a screenshot that was asked for stays")
        XCTAssertNil(target(command, recovering: true), "stuck and recovery turns keep their screenshot")
    }

    func testOneClickCommandsKeepTheScreenshotBecauseTheLocalFastPathAlreadyTriedThem() {
        // The local fast path tries these before the planner; reaching the planner means it could not settle them.
        XCTAssertNil(target("click Subscribe"))
        XCTAssertNil(target("press the Play button"))
        XCTAssertNotNil(target("click Subscribe and then ring the bell"))
    }

    // MARK: - The accessibility list must name the control once

    func testLabelsNamingMatchesCloseLabelsOnly() {
        XCTAssertEqual(ScreenshotPolicy.labelsNaming("subscribe", in: ["Subscribe", "Share", "Save"]), 1)
        XCTAssertEqual(ScreenshotPolicy.labelsNaming("subscribe", in: ["Subscribe to channel"]), 1)
        XCTAssertEqual(ScreenshotPolicy.labelsNaming("wi-fi", in: ["Wi-Fi", "Bluetooth"]), 1)
        XCTAssertEqual(
            ScreenshotPolicy.labelsNaming("subscribe", in: ["Remember to subscribe to the channel for weekly videos and updates"]),
            0,
            "a paragraph that mentions the word is not the control"
        )
        XCTAssertEqual(ScreenshotPolicy.labelsNaming("save", in: ["Cancel", "Open"]), 0)
    }

    func testSkipHoldsOnlyWhenExactlyOneControlIsNamedAndTheListIsNotOpaque() {
        XCTAssertTrue(ScreenshotPolicy.keepsLocalGroundingSkip(target: "subscribe", labels: ["Subscribe", "Share"], isVisuallyOpaque: false))
        XCTAssertFalse(
            ScreenshotPolicy.keepsLocalGroundingSkip(target: "reply", labels: ["Reply", "Reply", "Forward"], isVisuallyOpaque: false),
            "two controls with the name: the planner needs to see which one"
        )
        XCTAssertFalse(ScreenshotPolicy.keepsLocalGroundingSkip(target: "subscribe", labels: ["Share"], isVisuallyOpaque: false))
        XCTAssertFalse(ScreenshotPolicy.keepsLocalGroundingSkip(target: "subscribe", labels: ["Subscribe"], isVisuallyOpaque: true))
    }

    // MARK: - The readiness signal itself

    func testReadinessFollowsTheSwitchTheServerAndRecentLookups() {
        let fine: [LocalGroundingReadiness.Outcome] = [.usable, .usable, .usable, .notUsable, .usable]
        XCTAssertTrue(LocalGroundingReadiness.evaluate(switchedOn: true, serverLoaded: true, outcomes: fine).isReady)
        XCTAssertFalse(LocalGroundingReadiness.evaluate(switchedOn: true, serverLoaded: false, outcomes: fine).isReady)
        XCTAssertFalse(LocalGroundingReadiness.evaluate(switchedOn: true, serverLoaded: true, outcomes: fine + [.failed]).isReady)
    }

    func testSkipReasonNamesTheControl() {
        XCTAssertEqual(ScreenshotPolicy.localGroundingSkipReason(target: "subscribe"), "the local click model can find \"subscribe\"")
    }
}
