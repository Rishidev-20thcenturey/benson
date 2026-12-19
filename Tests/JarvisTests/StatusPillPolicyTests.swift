import AppKit
import XCTest
@testable import JarvisCore

final class StatusPillPolicyTests: XCTestCase {

    private func title(
        _ phase: JarvisPhase,
        live: String = "",
        target: String = "",
        error: String? = nil
    ) -> String {
        StatusPillController.resolvedStatusTitle(
            phase: phase,
            liveStatusText: live,
            isScreenRecording: false,
            recordingCountdown: nil,
            isGuideActive: false,
            guideProgressLabel: "",
            liveStatusTarget: target,
            errorLabel: error
        )
    }

    func testPillShowsVerbPlusKnownTargetOnly() {
        XCTAssertEqual(title(.acting, live: "Opening", target: "YouTube"), "Opening YouTube")
        XCTAssertEqual(title(.acting, live: "Opening", target: "Google Chrome"), "Opening Google Chrome")
        XCTAssertEqual(title(.acting, live: "Opening"), "Opening")
        // Only "Opening" carries a target; other verbs stay one word.
        XCTAssertEqual(title(.acting, live: "Clicking", target: "YouTube"), "Clicking")
        // Anything that is not a short plain name is refused, so transcript or screen text can never leak in.
        XCTAssertEqual(title(.acting, live: "Opening", target: "my bank statement for March 2026 please"), "Opening")
        XCTAssertEqual(title(.acting, live: "Opening", target: "https://evil.example/?q=secret"), "Opening")
        XCTAssertEqual(title(.acting, live: "Opening", target: "x"), "Opening")
        // The existing fixed vocabulary still holds.
        XCTAssertEqual(title(.acting, live: "Opening secret.com"), "Working")
        XCTAssertEqual(title(.listening, live: "secret words", target: "YouTube"), "Listening")
        XCTAssertNil(StatusPillController.sanitizedPillTarget("a/b"))
        XCTAssertEqual(StatusPillController.sanitizedPillTarget(" poki.com "), "poki.com")
    }

    func testKnownTargetComesFromTheFixedTable() {
        XCTAssertEqual(StatusPillController.knownTarget(inCommand: "open YouTube"), "YouTube")
        XCTAssertEqual(StatusPillController.knownTarget(inCommand: "Open youtube and find a lofi mix"), "YouTube")
        XCTAssertEqual(StatusPillController.knownTarget(inCommand: "please switch to chrome"), "Google Chrome")
        XCTAssertEqual(StatusPillController.knownTarget(inCommand: "go to github and check my notifications"), "GitHub")
        // Not in the table: no target, however the command is phrased.
        XCTAssertNil(StatusPillController.knownTarget(inCommand: "open my tax return"))
        XCTAssertNil(StatusPillController.knownTarget(inCommand: "email Sarah the report"))
        XCTAssertNil(StatusPillController.knownTarget(inCommand: "if I say open youtube it opens"))
        XCTAssertNil(StatusPillController.knownTarget(inCommand: ""))
    }

    func testErrorStateCanShowInThePill() {
        // The "Error" state used to be unreachable: the pill hid as soon as the phase was .error.
        XCTAssertEqual(title(.error, error: "Key rejected"), "Key rejected")
        XCTAssertEqual(title(.sleeping, error: "Offline"), "Offline")
        XCTAssertEqual(title(.error), "Error")
        XCTAssertEqual(title(.error, error: "  "), "Error")
        // New activity always wins over an old error label.
        XCTAssertEqual(title(.listening, error: "Key rejected"), "Listening")
        XCTAssertEqual(title(.acting, live: "Typing", error: "Key rejected"), "Typing")
        XCTAssertLessThanOrEqual(title(.error, error: String(repeating: "long label ", count: 10)).count, 24)
    }

    func testOpenMicIndicatorVisibility() {
        func shows(
            phase: JarvisPhase = .sleeping,
            awake: Bool = true,
            listening: Bool = true,
            paused: Bool = false,
            other: Bool = false
        ) -> Bool {
            StatusPillController.showsOpenMicIndicator(
                phase: phase,
                isSessionAwake: awake,
                isListeningEnabled: listening,
                isPausedForLock: paused,
                hasOtherPillContent: other
            )
        }
        XCTAssertTrue(shows(), "Follow-ups without the wake word are being accepted: say so on screen")
        XCTAssertFalse(shows(awake: false), "Dormant: nothing to indicate")
        XCTAssertFalse(shows(listening: false))
        XCTAssertFalse(shows(paused: true))
        XCTAssertFalse(shows(phase: .acting), "The full pill is up while working")
        XCTAssertFalse(shows(phase: .listening))
        XCTAssertFalse(shows(other: true), "The undo chip, an error or a confirmation takes the slot")
    }

    func testPillPlacementAndDragSnapping() {
        let screen = NSRect(x: 100, y: 0, width: 1500, height: 900)
        let width: CGFloat = 368
        XCTAssertEqual(StatusPillController.panelOriginX(placement: .topCenter, screenFrame: screen, panelWidth: width), 100 + 750 - 184)
        XCTAssertEqual(StatusPillController.panelOriginX(placement: .topLeft, screenFrame: screen, panelWidth: width), 108)
        XCTAssertEqual(StatusPillController.panelOriginX(placement: .topRight, screenFrame: screen, panelWidth: width), 1600 - 368 - 8)

        XCTAssertEqual(StatusPillController.placement(forCenterX: 200, screenFrame: screen), .topLeft)
        XCTAssertEqual(StatusPillController.placement(forCenterX: 850, screenFrame: screen), .topCenter)
        XCTAssertEqual(StatusPillController.placement(forCenterX: 1500, screenFrame: screen), .topRight)
        XCTAssertEqual(StatusPillController.placement(forCenterX: 0, screenFrame: .zero), .topCenter)

        // Dropping the pill where a placement puts it snaps back to that placement.
        for slot in StatusPillPlacement.allCases {
            let originX = StatusPillController.panelOriginX(placement: slot, screenFrame: screen, panelWidth: width)
            XCTAssertEqual(StatusPillController.placement(forCenterX: originX + width / 2, screenFrame: screen), slot)
        }
    }

    func testPillAppearsOnTheDisplayInUse() {
        let primary = NSRect(x: 0, y: 0, width: 1512, height: 982)
        let external = NSRect(x: 1512, y: 0, width: 2560, height: 1440)
        XCTAssertEqual(
            StatusPillController.screenFrameInUse(mouseLocation: NSPoint(x: 2000, y: 500), screenFrames: [primary, external]),
            external,
            "Working on the external display: the status and Stop button belong there"
        )
        XCTAssertEqual(
            StatusPillController.screenFrameInUse(mouseLocation: NSPoint(x: 300, y: 500), screenFrames: [primary, external]),
            primary
        )
        // Pointer between displays or no match: fall back to the first screen.
        XCTAssertEqual(
            StatusPillController.screenFrameInUse(mouseLocation: NSPoint(x: -50, y: -50), screenFrames: [primary, external]),
            primary
        )
        XCTAssertNil(StatusPillController.screenFrameInUse(mouseLocation: .zero, screenFrames: []))
    }

    func testGuideDoneButtonPlaysTheDoneChime() {
        XCTAssertEqual(GuideModeController.endCue(completed: false, dismissedByUser: true), .done)
        XCTAssertEqual(GuideModeController.endCue(completed: true, dismissedByUser: false), .done)
        XCTAssertEqual(GuideModeController.endCue(completed: false, dismissedByUser: false), .abort, "A cancelled guide still sounds cancelled")
    }

    func testErrorAndUserPauseTakePriorityOverUndoChipAndOpenMic() {
        XCTAssertTrue(StatusPillController.showsUndoChipOnly(
            phase: .sleeping,
            canUndoLastTask: true,
            hasPendingConfirmation: false,
            isScreenRecording: false,
            recordingCountdown: nil,
            isGuideActive: false,
            errorPillLabel: nil,
            pausedByUserTakeover: false
        ))
        XCTAssertFalse(StatusPillController.showsUndoChipOnly(
            phase: .sleeping,
            canUndoLastTask: true,
            hasPendingConfirmation: false,
            isScreenRecording: false,
            recordingCountdown: nil,
            isGuideActive: false,
            errorPillLabel: "Key rejected",
            pausedByUserTakeover: false
        ), "An error pill must never be masked by the undo chip")
        XCTAssertFalse(StatusPillController.showsUndoChipOnly(
            phase: .sleeping,
            canUndoLastTask: true,
            hasPendingConfirmation: false,
            isScreenRecording: false,
            recordingCountdown: nil,
            isGuideActive: false,
            errorPillLabel: nil,
            pausedByUserTakeover: true
        ), "A paused takeover state must never be masked by the undo chip")

        let errorBlocksOpenMic = StatusPillController.hasBlockingPillContent(
            phase: .sleeping,
            hasPendingConfirmation: false,
            isScreenRecording: false,
            recordingCountdown: nil,
            canUndoLastTask: false,
            errorPillLabel: "Offline",
            pausedByUserTakeover: false,
            isGuideActive: false
        )
        XCTAssertTrue(errorBlocksOpenMic)
        XCTAssertFalse(StatusPillController.showsOpenMicIndicator(
            phase: .sleeping,
            isSessionAwake: true,
            isListeningEnabled: true,
            isPausedForLock: false,
            hasOtherPillContent: errorBlocksOpenMic
        ))

        let pauseBlocksOpenMic = StatusPillController.hasBlockingPillContent(
            phase: .sleeping,
            hasPendingConfirmation: false,
            isScreenRecording: false,
            recordingCountdown: nil,
            canUndoLastTask: false,
            errorPillLabel: nil,
            pausedByUserTakeover: true,
            isGuideActive: false
        )
        XCTAssertTrue(pauseBlocksOpenMic)
        XCTAssertFalse(StatusPillController.showsOpenMicIndicator(
            phase: .sleeping,
            isSessionAwake: true,
            isListeningEnabled: true,
            isPausedForLock: false,
            hasOtherPillContent: pauseBlocksOpenMic
        ))

        let clear = StatusPillController.hasBlockingPillContent(
            phase: .sleeping,
            hasPendingConfirmation: false,
            isScreenRecording: false,
            recordingCountdown: nil,
            canUndoLastTask: false,
            errorPillLabel: nil,
            pausedByUserTakeover: false,
            isGuideActive: false
        )
        XCTAssertFalse(clear)
        XCTAssertTrue(StatusPillController.showsOpenMicIndicator(
            phase: .sleeping,
            isSessionAwake: true,
            isListeningEnabled: true,
            isPausedForLock: false,
            hasOtherPillContent: clear
        ))
    }
}
