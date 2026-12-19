import AppKit
import XCTest
@testable import JarvisCore

final class RestingTypeBarTests: XCTestCase {
    private typealias Policy = RestingTypeBarPolicy
    private typealias Layout = RestingTypeBarLayout

    // 14-inch MacBook Pro (notch), a 1080p external display beside it, and a small display.
    private let laptop = NSRect(x: 0, y: 0, width: 1512, height: 982)
    private let laptopNotchTop: CGFloat = 32
    private let laptopNotchWidth: CGFloat = 188
    private let external = NSRect(x: 1512, y: 0, width: 1920, height: 1080)
    private let small = NSRect(x: 0, y: 0, width: 900, height: 700)

    private func restingFrame(_ screen: NSRect, notchTop: CGFloat = 0, notchWidth: CGFloat = 0) -> CGRect {
        Layout.barFrame(screenFrame: screen, notchTop: notchTop, notchWidth: notchWidth)
    }

    private var laptopResting: CGRect {
        restingFrame(laptop, notchTop: laptopNotchTop, notchWidth: laptopNotchWidth)
    }

    private func idle(on resting: CGRect? = nil) -> Policy.Inputs {
        Policy.Inputs(isEnabled: true, restingFrame: resting ?? laptopResting)
    }

    private func slot(_ placement: StatusPillPlacement, on screen: NSRect, notchTop: CGFloat = 0) -> CGRect {
        Layout.pillSlotFrame(placement: placement, screenFrame: screen, notchTop: notchTop)
    }

    // MARK: Setting

    func testSettingIsOnByDefaultAndStoredInUserDefaults() throws {
        XCTAssertEqual(RestingTypeBarSettings.defaultsKey, "jarvis.alwaysShowTypeBar")
        XCTAssertTrue(RestingTypeBarSettings.defaultValue)
        let suite = "RestingTypeBarTests.\(UUID().uuidString)"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        XCTAssertTrue(RestingTypeBarSettings.isEnabled(in: defaults))
        defaults.set(false, forKey: RestingTypeBarSettings.defaultsKey)
        XCTAssertFalse(RestingTypeBarSettings.isEnabled(in: defaults))
        defaults.set(true, forKey: RestingTypeBarSettings.defaultsKey)
        XCTAssertTrue(RestingTypeBarSettings.isEnabled(in: defaults))
    }

    func testUnifiedBarDisplayModePriorityAndPersistence() {
        // Dormant follows alwaysShowCommandBar.
        XCTAssertEqual(
            StatusPillController.resolvedUnifiedBarMode(
                isTyping: false, isSteeringTyping: false, alwaysShowCommandBar: true,
                phase: .sleeping, isSessionAwake: false, isListeningEnabled: true, isPausedForLock: false,
                hasPendingConfirmation: false, isScreenRecording: false, recordingCountdown: nil,
                canUndoLastTask: false, errorPillLabel: nil, pausedByUserTakeover: false, isGuideActive: false
            ),
            .ready(isOpenMic: false)
        )
        XCTAssertEqual(
            StatusPillController.resolvedUnifiedBarMode(
                isTyping: false, isSteeringTyping: false, alwaysShowCommandBar: false,
                phase: .sleeping, isSessionAwake: false, isListeningEnabled: true, isPausedForLock: false,
                hasPendingConfirmation: false, isScreenRecording: false, recordingCountdown: nil,
                canUndoLastTask: false, errorPillLabel: nil, pausedByUserTakeover: false, isGuideActive: false
            ),
            .hidden
        )

        // Open-mic shows ready(isOpenMic: true) even when alwaysShowCommandBar is off.
        XCTAssertEqual(
            StatusPillController.resolvedUnifiedBarMode(
                isTyping: false, isSteeringTyping: false, alwaysShowCommandBar: false,
                phase: .sleeping, isSessionAwake: true, isListeningEnabled: true, isPausedForLock: false,
                hasPendingConfirmation: false, isScreenRecording: false, recordingCountdown: nil,
                canUndoLastTask: false, errorPillLabel: nil, pausedByUserTakeover: false, isGuideActive: false
            ),
            .ready(isOpenMic: true)
        )

        // Active working phase, error, pause, confirmation, and guide take priority over ready/open-mic.
        XCTAssertEqual(
            StatusPillController.resolvedUnifiedBarMode(
                isTyping: false, isSteeringTyping: false, alwaysShowCommandBar: true,
                phase: .thinking, isSessionAwake: true, isListeningEnabled: true, isPausedForLock: false,
                hasPendingConfirmation: false, isScreenRecording: false, recordingCountdown: nil,
                canUndoLastTask: false, errorPillLabel: nil, pausedByUserTakeover: false, isGuideActive: false
            ),
            .working
        )
        XCTAssertEqual(
            StatusPillController.resolvedUnifiedBarMode(
                isTyping: false, isSteeringTyping: false, alwaysShowCommandBar: true,
                phase: .sleeping, isSessionAwake: true, isListeningEnabled: true, isPausedForLock: false,
                hasPendingConfirmation: false, isScreenRecording: false, recordingCountdown: nil,
                canUndoLastTask: true, errorPillLabel: nil, pausedByUserTakeover: false, isGuideActive: false
            ),
            .undoChip
        )

        // Inline typing & steering always win while open.
        XCTAssertEqual(
            StatusPillController.resolvedUnifiedBarMode(
                isTyping: true, isSteeringTyping: true, alwaysShowCommandBar: false,
                phase: .acting, isSessionAwake: true, isListeningEnabled: true, isPausedForLock: false,
                hasPendingConfirmation: false, isScreenRecording: false, recordingCountdown: nil,
                canUndoLastTask: false, errorPillLabel: nil, pausedByUserTakeover: false, isGuideActive: false
            ),
            .typing(isSteering: true)
        )
    }

    func testSettingOffKeepsTodaysBehaviour() {
        var inputs = idle()
        inputs.isEnabled = false
        XCTAssertEqual(Policy.decide(inputs), .hide(.disabled))
        // Off wins over everything, idle or not.
        inputs.phase = .acting
        XCTAssertEqual(Policy.decide(inputs), .hide(.disabled))
    }

    // MARK: Showing and stepping aside

    func testRestsWhenIdleWithAndWithoutANotch() {
        XCTAssertEqual(Policy.decide(idle()), .show)
        XCTAssertEqual(Policy.decide(idle(on: restingFrame(external))), .show)
        XCTAssertEqual(Policy.decide(idle(on: restingFrame(small))), .show)
        XCTAssertTrue(Policy.shouldShow(idle()))
    }

    func testNoScreenMeansNoBar() {
        var inputs = idle()
        inputs.restingFrame = nil
        XCTAssertEqual(Policy.decide(inputs), .hide(.noScreen))
        inputs.restingFrame = .zero
        XCTAssertEqual(Policy.decide(inputs), .hide(.noScreen))
    }

    func testFullCommandBarTakesItsPlace() {
        var inputs = idle()
        inputs.isCommandBarOpen = true
        XCTAssertEqual(Policy.decide(inputs), .hide(.commandBarOpen))
    }

    func testStepsAsideWhileBensonWorksWhereverThePillIs() {
        // Even with the pill parked far to the right, Benson's own clicks and lookups near the top
        // must never land on the bar while it works.
        let farSlot = slot(.topRight, on: external)
        for phase in [JarvisPhase.listening, .thinking, .acting, .confirming] {
            var inputs = idle(on: restingFrame(external))
            inputs.phase = phase
            inputs.pillHasContent = true
            inputs.pillSlotFrame = farSlot
            XCTAssertEqual(Policy.decide(inputs), .hide(.bensonWorking), "\(phase)")
        }
        var running = idle()
        running.hasRunningTask = true
        XCTAssertEqual(Policy.decide(running), .hide(.bensonWorking))
        var confirming = idle()
        confirming.hasPendingConfirmation = true
        XCTAssertEqual(Policy.decide(confirming), .hide(.bensonWorking))
        var pointer = idle()
        pointer.isDrivingPointer = true
        XCTAssertEqual(Policy.decide(pointer), .hide(.bensonWorking))
    }

    func testReplyCardShowingHidesTheBar() {
        var inputs = idle()
        inputs.isReplyShowing = true
        XCTAssertEqual(Policy.decide(inputs), .hide(.replyShowing))
    }

    func testPillChipAtTopCenterAlwaysClashes() {
        // Undo chip, error, paused chip or open mic: the pill sits right under the notch.
        var notch = idle()
        notch.pillHasContent = true
        notch.pillSlotFrame = slot(.topCenter, on: laptop, notchTop: laptopNotchTop)
        XCTAssertEqual(Policy.decide(notch), .hide(.pillInTheWay))

        var plain = idle(on: restingFrame(external))
        plain.pillHasContent = true
        plain.pillSlotFrame = slot(.topCenter, on: external)
        XCTAssertEqual(Policy.decide(plain), .hide(.pillInTheWay))
    }

    func testPillChipAtTheSideLeavesRoomOnWideScreens() {
        for placement in [StatusPillPlacement.topLeft, .topRight] {
            var inputs = idle()
            inputs.pillHasContent = true
            inputs.pillSlotFrame = slot(placement, on: laptop, notchTop: laptopNotchTop)
            XCTAssertEqual(Policy.decide(inputs), .show, "\(placement)")

            var errorPhase = inputs
            errorPhase.phase = .error
            XCTAssertEqual(Policy.decide(errorPhase), .show, "error at \(placement)")
        }
        // On a small display even the side slots reach the middle.
        var cramped = idle(on: restingFrame(small))
        cramped.pillHasContent = true
        cramped.pillSlotFrame = slot(.topLeft, on: small)
        XCTAssertEqual(Policy.decide(cramped), .hide(.pillInTheWay))
    }

    func testPillChipOnAnotherDisplayLeavesTheBarAlone() {
        var inputs = idle()
        inputs.pillHasContent = true
        inputs.pillSlotFrame = slot(.topCenter, on: external)
        XCTAssertEqual(Policy.decide(inputs), .show)
    }

    func testUnknownPillPositionCountsAsAClash() {
        var inputs = idle()
        inputs.pillHasContent = true
        inputs.pillSlotFrame = nil
        XCTAssertEqual(Policy.decide(inputs), .hide(.pillInTheWay))
    }

    func testDraggedPillOverTheBarClashes() {
        var inputs = idle()
        inputs.pillHasContent = true
        inputs.pillSlotFrame = slot(.topLeft, on: laptop, notchTop: laptopNotchTop)
        inputs.pillVisibleFrame = CGRect(x: laptop.midX - 184, y: laptop.maxY - 162, width: 368, height: 128)
        XCTAssertEqual(Policy.decide(inputs), .hide(.pillInTheWay))
    }

    func testWaitsForAFadingPillToLeave() {
        var inputs = idle()
        inputs.pillVisibleFrame = CGRect(x: laptop.midX - 184, y: laptop.maxY - 162, width: 368, height: 128)
        XCTAssertEqual(Policy.decide(inputs), .hide(.pillStillFading))
        inputs.pillVisibleFrame = CGRect(x: external.midX - 184, y: external.maxY - 154, width: 368, height: 128)
        XCTAssertEqual(Policy.decide(inputs), .show)
    }

    func testComesBackWhenIdleAgain() {
        let center = slot(.topCenter, on: laptop, notchTop: laptopNotchTop)
        var inputs = idle()
        XCTAssertEqual(Policy.decide(inputs), .show)
        inputs.phase = .thinking
        inputs.pillHasContent = true
        inputs.pillSlotFrame = center
        XCTAssertEqual(Policy.decide(inputs), .hide(.bensonWorking))
        inputs.phase = .acting
        XCTAssertEqual(Policy.decide(inputs), .hide(.bensonWorking))
        // Done: the undo chip or open mic still owns the top center.
        inputs.phase = .sleeping
        XCTAssertEqual(Policy.decide(inputs), .hide(.pillInTheWay))
        inputs.pillHasContent = false
        XCTAssertEqual(Policy.decide(inputs), .show)
    }

    // MARK: Geometry

    func testRestingBarSitsFlushAtTopCenter() {
        for (screen, notchTop, notchWidth) in [(laptop, laptopNotchTop, laptopNotchWidth), (external, CGFloat(0), CGFloat(0))] {
            let bar = Layout.barFrame(screenFrame: screen, notchTop: notchTop, notchWidth: notchWidth)
            XCTAssertEqual(bar.maxY, screen.maxY)
            XCTAssertEqual(bar.midX, screen.midX, accuracy: 0.5)
        }
        XCTAssertEqual(Layout.height(notchTop: laptopNotchTop), laptopNotchTop + Layout.rowHeightBelowNotch)
        XCTAssertEqual(Layout.height(notchTop: 0), Layout.heightWithoutNotch)
    }

    func testRestingBarIsQuieterThanAndCoveredByTheFullBar() {
        // The full bar opens over the resting one, so it must cover it completely.
        for (screen, notchTop, notchWidth) in [
            (laptop, laptopNotchTop, laptopNotchWidth),
            (laptop, CGFloat(38), CGFloat(240)),
            (external, CGFloat(0), CGFloat(0))
        ] {
            let resting = Layout.barFrame(screenFrame: screen, notchTop: notchTop, notchWidth: notchWidth)
            let full = NotchBarLayout.barFrame(screenFrame: screen, notchTop: notchTop)
            XCTAssertTrue(full.contains(resting), "\(screen) notch \(notchTop)")
            XCTAssertLessThan(resting.width, full.width)
            XCTAssertLessThan(resting.height, full.height)
        }
    }

    func testWidthFollowsTheNotch() {
        XCTAssertEqual(Layout.notchWidth(screenWidth: 1512, notchTop: 32, leftAreaWidth: 662, rightAreaWidth: 662), 188)
        XCTAssertEqual(Layout.notchWidth(screenWidth: 1920, notchTop: 0, leftAreaWidth: nil, rightAreaWidth: nil), 0)
        XCTAssertEqual(Layout.notchWidth(screenWidth: 1512, notchTop: 32, leftAreaWidth: nil, rightAreaWidth: 662), 0)
        XCTAssertEqual(Layout.width(notchWidth: 0), Layout.minimumWidth)
        XCTAssertEqual(Layout.width(notchWidth: 188), Layout.minimumWidth)
        XCTAssertEqual(Layout.width(notchWidth: 240), 240 + Layout.notchMargin)
    }

    func testPanelIsJustTheBarPlusTopBleed() {
        let bar = laptopResting
        let panel = Layout.panelFrame(screenFrame: laptop, notchTop: laptopNotchTop, notchWidth: laptopNotchWidth, topBleed: 1)
        XCTAssertEqual(panel.minX, bar.minX)
        XCTAssertEqual(panel.width, bar.width)
        XCTAssertEqual(panel.minY, bar.minY)
        XCTAssertEqual(panel.height, bar.height + 1)
        let stacked = Layout.panelFrame(screenFrame: laptop, notchTop: laptopNotchTop, notchWidth: laptopNotchWidth, topBleed: 0)
        XCTAssertEqual(stacked, bar)
    }

    func testPillSlotMatchesThePillPlacement() {
        let center = slot(.topCenter, on: external)
        XCTAssertEqual(center.midX, external.midX, accuracy: 0.5)
        XCTAssertEqual(center.width, Layout.pillPanelWidth)
        XCTAssertEqual(center.maxY, external.maxY)
        XCTAssertEqual(center.minY, external.maxY - 24 - 2 - Layout.pillTallestPanelHeight)
        XCTAssertEqual(slot(.topLeft, on: external).minX, external.minX + 8)
        XCTAssertEqual(slot(.topRight, on: external).maxX, external.maxX - 8)
        XCTAssertEqual(
            slot(.topCenter, on: laptop, notchTop: laptopNotchTop).minY,
            laptop.maxY - laptopNotchTop - 2 - Layout.pillTallestPanelHeight
        )
    }

    func testHotkeyHintUsesKeycapSymbols() {
        XCTAssertEqual(Layout.keycapHint(forHotkeyName: NotchBarHotkey.optionSpace.displayName), "⌥ Space")
        XCTAssertEqual(Layout.keycapHint(forHotkeyName: NotchBarHotkey.cmdShiftSpace.displayName), "⇧⌘ Space")
        XCTAssertEqual(Layout.keycapHint(forHotkeyName: NotchBarHotkey.ctrlSpace.displayName), "⌃ Space")
        XCTAssertEqual(Layout.keycapHint(forHotkeyName: NotchBarHotkey.optionJ.displayName), "⌥ J")
        for hotkey in NotchBarHotkey.allCases {
            XCTAssertNotEqual(Layout.keycapHint(forHotkeyName: hotkey.displayName), hotkey.displayName, "\(hotkey)")
        }
        // Anything it does not recognise is shown as written.
        XCTAssertEqual(Layout.keycapHint(forHotkeyName: "F5"), "F5")
        XCTAssertEqual(Layout.keycapHint(forHotkeyName: "Hyper + K"), "Hyper + K")
    }
}
