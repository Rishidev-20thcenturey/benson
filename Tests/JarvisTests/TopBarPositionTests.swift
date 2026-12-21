import AppKit
import XCTest
@testable import JarvisCore

final class TopBarPositionTests: XCTestCase {

    // A 14" MacBook Pro: 32 pt notch (185 pt wide), 33 pt menu bar, Dock at the bottom.
    private let laptop = TopBarScreen(
        key: "laptop",
        frame: CGRect(x: 0, y: 0, width: 1512, height: 982),
        visibleFrame: CGRect(x: 0, y: 81, width: 1512, height: 868),
        safeAreaTop: 32
    )
    // An external display to the right: 25 pt menu bar, no Dock.
    private let external = TopBarScreen(
        key: "external",
        frame: CGRect(x: 1512, y: 0, width: 2560, height: 1440),
        visibleFrame: CGRect(x: 1512, y: 0, width: 2560, height: 1415)
    )
    private let barSize = CGSize(width: 264, height: 38)

    private func bar(_ spot: TopBarSpot, on screen: TopBarScreen) -> CGRect {
        TopBarGeometry.barFrame(for: spot, barSize: barSize, on: screen)
    }

    private func assertInside(_ rect: CGRect, _ bounds: CGRect, file: StaticString = #filePath, line: UInt = #line) {
        XCTAssertGreaterThanOrEqual(rect.minX, bounds.minX, file: file, line: line)
        XCTAssertLessThanOrEqual(rect.maxX, bounds.maxX, file: file, line: line)
        XCTAssertGreaterThanOrEqual(rect.minY, bounds.minY, file: file, line: line)
        XCTAssertLessThanOrEqual(rect.maxY, bounds.maxY, file: file, line: line)
    }

    // MARK: Where the old placements were

    func testTopCenterSitsUnderTheMenuBarAndTheNotch() {
        let center = bar(.topCenter, on: laptop)
        XCTAssertEqual(center.midX, laptop.frame.midX, "Centered under the notch, not on the visible frame")
        XCTAssertEqual(center.maxY, laptop.visibleFrame.maxY - 8, "8 pt below the menu bar")

        // Without a notch the bar keeps the old 26 pt menu bar allowance: exactly where it was.
        let plain = bar(.topCenter, on: external)
        XCTAssertEqual(plain.midX, external.frame.midX)
        XCTAssertEqual(plain.maxY, external.frame.maxY - 26 - 8)
    }

    func testOldLeftAndRightSlotsKeepTheirPlace() {
        // The old window was 420 pt wide, 8 pt from the edge, with the bar centered in it.
        let left = bar(.topLeft, on: external)
        let right = bar(.topRight, on: external)
        XCTAssertEqual(left.midX, external.frame.minX + 8 + 210)
        XCTAssertEqual(right.midX, external.frame.maxX - 8 - 210)
        XCTAssertEqual(left.maxY, bar(.topCenter, on: external).maxY)
        XCTAssertEqual(right.maxY, bar(.topCenter, on: external).maxY)
    }

    func testOldSettingMigratesWithoutMovingTheBar() throws {
        let suite = "TopBarPositionTests-\(UUID().uuidString)"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }

        XCTAssertEqual(TopBarPositions.load(from: defaults), .standard, "Nothing saved: top center")

        defaults.set("topRight", forKey: TopBarPositions.legacyPlacementKey)
        let migrated = TopBarPositions.load(from: defaults)
        XCTAssertEqual(migrated.fallback, .topRight, "Every display keeps the old right slot")
        XCTAssertTrue(migrated.byDisplay.isEmpty)
        XCTAssertEqual(migrated.spot(forDisplay: "any display"), .topRight)

        // Once the new setting exists it wins over the old one.
        var moved = migrated
        moved.setSpot(.custom(x: 0.25, y: 0.5), forDisplay: "laptop")
        moved.save(to: defaults)
        XCTAssertEqual(TopBarPositions.load(from: defaults), moved)
    }

    // MARK: Per-display storage

    func testEachDisplayRemembersItsOwnSpot() throws {
        var positions = TopBarPositions.standard
        positions.setSpot(.custom(x: 0.1, y: 0.8), forDisplay: "laptop")
        positions.setSpot(.topRight, forDisplay: "external")
        XCTAssertEqual(positions.spot(forDisplay: "laptop"), .custom(x: 0.1, y: 0.8))
        XCTAssertEqual(positions.spot(forDisplay: "external"), .topRight)
        XCTAssertEqual(positions.spot(forDisplay: "projector"), .topCenter, "A display never moved on uses the fallback")
        XCTAssertEqual(positions.spot(forDisplay: nil), .topCenter)
        XCTAssertFalse(positions.isTopCenterEverywhere)

        let data = try JSONEncoder().encode(positions)
        XCTAssertEqual(try JSONDecoder().decode(TopBarPositions.self, from: data), positions)

        XCTAssertEqual(positions.summary(forDisplay: "laptop"), "Moved on 2 displays")
        var one = TopBarPositions.standard
        one.setSpot(.topLeft, forDisplay: "laptop")
        XCTAssertEqual(one.summary(forDisplay: "laptop"), "Top left")
        XCTAssertEqual(TopBarPositions.standard.summary(forDisplay: "laptop"), "Top center")
        XCTAssertTrue(TopBarPositions.standard.isTopCenterEverywhere)
    }

    func testCustomSpotSurvivesAResolutionChange() {
        let area = TopBarGeometry.bounds(on: laptop)
        // Dropped flush against the right edge, halfway down.
        let dropped = CGRect(x: area.maxX - barSize.width, y: area.midY - barSize.height / 2, width: barSize.width, height: barSize.height)
        let spot = TopBarGeometry.spot(forBarFrame: dropped, on: laptop)
        guard case .custom(let x, let y) = spot else { return XCTFail("Expected a custom spot, got \(spot)") }
        XCTAssertEqual(x, 1, accuracy: 0.0001)
        XCTAssertEqual(y, 0.5, accuracy: 0.01)
        XCTAssertEqual(bar(spot, on: laptop), dropped, "Placing the stored spot gives back the dropped frame")

        // "More Space": same display, more points. Still flush right and about halfway down.
        let scaled = TopBarScreen(
            key: "laptop",
            frame: CGRect(x: 0, y: 0, width: 1800, height: 1169),
            visibleFrame: CGRect(x: 0, y: 81, width: 1800, height: 1055),
            safeAreaTop: 32
        )
        let moved = bar(spot, on: scaled)
        let scaledArea = TopBarGeometry.bounds(on: scaled)
        XCTAssertEqual(moved.maxX, scaledArea.maxX)
        XCTAssertEqual(moved.midY, scaledArea.midY, accuracy: 2)
        assertInside(moved, scaledArea)
    }

    // MARK: Clamping

    func testTheBarAlwaysStaysFullyOnScreen() {
        let area = TopBarGeometry.bounds(on: laptop)
        XCTAssertEqual(area.maxY, laptop.visibleFrame.maxY - 8, "Never under the menu bar")
        XCTAssertEqual(area.minY, laptop.visibleFrame.minY + 8, "Never under the Dock")

        let wild: [CGPoint] = [
            CGPoint(x: -500, y: 2000), CGPoint(x: 3000, y: -400), CGPoint(x: 700, y: 990),
            CGPoint(x: 700, y: 10), CGPoint(x: -10, y: 500), CGPoint(x: 1600, y: 500)
        ]
        for origin in wild {
            let proposed = CGRect(origin: origin, size: barSize)
            assertInside(TopBarGeometry.draggedBarFrame(proposed: proposed, on: laptop), area)
            assertInside(bar(TopBarGeometry.spot(forBarFrame: proposed, on: laptop), on: laptop), area)
        }
        for spot in [TopBarSpot.custom(x: 7, y: -3), .custom(x: -1, y: 9), .custom(x: .nan, y: 0.5), .topLeft, .topRight, .topCenter] {
            assertInside(bar(spot, on: laptop), area)
        }

        // The Dock on the left: the old left slot is pushed clear of it.
        let dockLeft = TopBarScreen(
            key: "dock-left",
            frame: CGRect(x: 0, y: 0, width: 1512, height: 982),
            visibleFrame: CGRect(x: 120, y: 0, width: 1392, height: 949),
            safeAreaTop: 32
        )
        assertInside(bar(.topLeft, on: dockLeft), TopBarGeometry.bounds(on: dockLeft))
        XCTAssertEqual(bar(.topCenter, on: dockLeft).midX, dockLeft.frame.midX, "Top center stays under the notch")

        // Wider than the room left: keeps to the left edge instead of running off both sides.
        XCTAssertEqual(TopBarGeometry.clamp(CGRect(x: 50, y: 0, width: 900, height: 10), into: CGRect(x: 0, y: 0, width: 500, height: 100)).minX, 0)
    }

    func testWideContentShiftsInwardNearAnEdge() {
        // Bar resting 140 pt from the right limit: the 456 pt typing bar moves 88 pt left.
        XCTAssertEqual(TopBarGeometry.centeringOffset(width: 456, leftRoom: 900, rightRoom: 140), -88)
        XCTAssertEqual(TopBarGeometry.centeringOffset(width: 456, leftRoom: 140, rightRoom: 900), 88)
        XCTAssertEqual(TopBarGeometry.centeringOffset(width: 264, leftRoom: 600, rightRoom: 600), 0)
    }

    // MARK: Fallback

    func testGoneDisplayFallsBackToTopCenterOnTheMainDisplay() {
        var positions = TopBarPositions.standard
        positions.setSpot(.custom(x: 0.9, y: 0.9), forDisplay: external.key)

        // The external display is unplugged and the pointer is nowhere useful.
        let frames = [laptop.frame]
        let index = TopBarGeometry.screenIndex(pinnedFrame: external.frame, mouseLocation: CGPoint(x: -999, y: -999), frames: frames)
        XCTAssertEqual(index, 0, "The main display")
        let spot = positions.spot(forDisplay: laptop.key)
        XCTAssertEqual(spot, .topCenter)
        XCTAssertEqual(bar(spot, on: laptop).midX, laptop.frame.midX)

        // Still connected: the pinned display wins, then the one under the pointer.
        let both = [laptop.frame, external.frame]
        XCTAssertEqual(TopBarGeometry.screenIndex(pinnedFrame: external.frame, mouseLocation: .zero, frames: both), 1)
        XCTAssertEqual(TopBarGeometry.screenIndex(pinnedFrame: nil, mouseLocation: CGPoint(x: 2000, y: 700), frames: both), 1)
        XCTAssertNil(TopBarGeometry.screenIndex(pinnedFrame: nil, mouseLocation: .zero, frames: []))
        // A bar dragged into the gap between displays belongs to the nearest one.
        XCTAssertEqual(TopBarGeometry.screenIndex(for: CGPoint(x: 1500, y: 1200), in: both), 1)
    }

    // MARK: Snapping

    func testDraggingNearTheOldPlacesSnapsOntoThem() {
        let center = bar(.topCenter, on: laptop)
        let nearCenter = center.offsetBy(dx: 15, dy: -12)
        XCTAssertEqual(TopBarGeometry.draggedBarFrame(proposed: nearCenter, on: laptop), center, "Pulled onto top center")
        XCTAssertEqual(TopBarGeometry.spot(forBarFrame: nearCenter, on: laptop), .topCenter)

        let farFromCenter = center.offsetBy(dx: 40, dy: 0)
        XCTAssertEqual(TopBarGeometry.draggedBarFrame(proposed: farFromCenter, on: laptop), farFromCenter, "Too far: stays where dropped")
        guard case .custom(_, let y) = TopBarGeometry.spot(forBarFrame: farFromCenter, on: laptop) else {
            return XCTFail("Expected a custom spot")
        }
        XCTAssertEqual(y, 0, "Still along the top")

        let left = bar(.topLeft, on: laptop)
        XCTAssertEqual(TopBarGeometry.spot(forBarFrame: left.offsetBy(dx: -10, dy: -10), on: laptop), .topLeft)
        let right = bar(.topRight, on: laptop)
        XCTAssertEqual(TopBarGeometry.spot(forBarFrame: right.offsetBy(dx: 12, dy: 0), on: laptop), .topRight)

        // Nothing snaps in the middle of the screen.
        let middle = CGRect(x: 600, y: 400, width: barSize.width, height: barSize.height)
        XCTAssertNil(TopBarGeometry.snapSpot(near: middle, on: laptop))
    }

    // MARK: Cards above or below

    func testCardsOpenAboveTheBarInTheLowerHalf() {
        XCTAssertFalse(TopBarGeometry.cardsOpenAbove(barFrame: bar(.topCenter, on: laptop), on: laptop))
        XCTAssertTrue(TopBarGeometry.cardsOpenAbove(barFrame: bar(.custom(x: 0.5, y: 1), on: laptop), on: laptop))
        XCTAssertTrue(TopBarGeometry.cardsOpenAbove(barFrame: bar(.custom(x: 0.2, y: 0.7), on: laptop), on: laptop))
        XCTAssertFalse(TopBarGeometry.cardsOpenAbove(barFrame: bar(.custom(x: 0.8, y: 0.3), on: laptop), on: laptop))
    }

    func testReplyCardFollowsTheBar() {
        let screen = CGSize(width: 1512, height: 982)
        let card = CGSize(width: 264, height: 80)
        // Bar near the top (screen-local, top-left coordinates): the card hangs 10 pt below it.
        let high = CGRect(x: 300, y: 41, width: 264, height: 38)
        let below = HUDCanvasView.barAnchoredReplyCenter(barRectLocal: high, opensAbove: false, barVisible: true, cardSize: card, screenSize: screen, notchHeight: 32)
        XCTAssertEqual(below.x, high.midX)
        XCTAssertEqual(below.y - card.height / 2, high.maxY + 10)

        // Bar in the lower half: the card sits 10 pt above it.
        let low = CGRect(x: 900, y: 800, width: 264, height: 38)
        let above = HUDCanvasView.barAnchoredReplyCenter(barRectLocal: low, opensAbove: true, barVisible: true, cardSize: card, screenSize: screen, notchHeight: 32)
        XCTAssertEqual(above.x, low.midX)
        XCTAssertEqual(above.y + card.height / 2, low.minY - 10)

        // The bar not showing: the card takes its place instead of floating below nothing.
        let alone = HUDCanvasView.barAnchoredReplyCenter(barRectLocal: high, opensAbove: false, barVisible: false, cardSize: card, screenSize: screen, notchHeight: 32)
        XCTAssertLessThan(alone.y, below.y)

        // At the edge of the screen the card stays on it.
        let edge = CGRect(x: 1504 - 264, y: 41, width: 264, height: 38)
        let wide = CGSize(width: 340, height: 80)
        let clamped = HUDCanvasView.barAnchoredReplyCenter(barRectLocal: edge, opensAbove: false, barVisible: true, cardSize: wide, screenSize: screen, notchHeight: 32)
        XCTAssertLessThanOrEqual(clamped.x + wide.width / 2, screen.width - 8)

        // Top center keeps the old spot exactly: 56 pt below the menu bar allowance.
        let topCenter = CGRect(x: 624, y: 26 + 8, width: 264, height: 38)
        let classic = HUDCanvasView.barAnchoredReplyCenter(barRectLocal: topCenter, opensAbove: false, barVisible: true, cardSize: card, screenSize: screen, notchHeight: 0)
        XCTAssertEqual(classic.y - card.height / 2, HUDCanvasView.topReplyOffset(notchHeight: 0, statusWidgetActive: true, hasBackgroundPiP: false))
        XCTAssertEqual(classic.x, screen.width / 2)
    }

    // MARK: Menu bar panel

    func testTheBarMovesClearOfTheMenuBarPanel() {
        let area = TopBarGeometry.bounds(on: laptop)
        let panel = CGRect(x: 820, y: 555, width: 340, height: 380)
        // The full bar at top center reaches 888: it moves left until 8 pt clear of the panel.
        let full = CGRect(x: 624, y: 903, width: 264, height: 38)
        let dx = TopBarGeometry.sidewaysClearance(for: full, avoiding: panel, within: area)
        XCTAssertEqual(dx, 812 - 888)
        // The notch-width bar and anything already clear stay put.
        let notch = CGRect(x: 663, y: 945, width: 185, height: 37)
        XCTAssertEqual(TopBarGeometry.sidewaysClearance(for: notch, avoiding: panel, within: area), 0)
        // No room on either side.
        XCTAssertNil(TopBarGeometry.sidewaysClearance(for: CGRect(x: 0, y: 900, width: 1500, height: 38), avoiding: panel, within: area))
    }

    // MARK: Form: notch, compact or full

    private func form(
        _ mode: UnifiedBarDisplayMode,
        spot: TopBarSpot = .topCenter,
        notch: Bool = true,
        pointer: Bool = false,
        held: Bool = false,
        dragging: Bool = false,
        reply: Bool = false,
        menuBarPanel: Bool = false
    ) -> TopBarForm {
        TopBarFormPolicy.form(TopBarFormPolicy.Inputs(
            mode: mode,
            isPointerHolding: pointer,
            isHeldOpen: held,
            isDragging: dragging,
            isReplyShowing: reply,
            isMenuBarPanelOpen: menuBarPanel,
            spot: spot,
            hasNotch: notch
        ))
    }

    func testRestingBarMatchesTheNotchOnlyAtTopCenter() {
        let idle = UnifiedBarDisplayMode.ready(isOpenMic: false)
        XCTAssertEqual(form(idle), .notch, "Idle at top center with a notch: notch width")
        XCTAssertEqual(form(idle, notch: false), .compact, "No notch: a small pill")
        XCTAssertEqual(form(idle, spot: .custom(x: 0.3, y: 0.6)), .compact, "Moved away: a small pill, never notch width")
        XCTAssertEqual(form(idle, spot: .topLeft), .compact)
        XCTAssertEqual(form(idle, spot: .topRight, notch: false), .compact)
    }

    func testTheBarOpensForActivityAndThePointer() {
        let idle = UnifiedBarDisplayMode.ready(isOpenMic: false)
        XCTAssertEqual(form(idle, pointer: true), .full, "Hover opens it")
        XCTAssertEqual(form(idle, held: true), .full, "Waits a moment before shrinking back")
        XCTAssertEqual(form(idle, reply: true), .full, "A reply is showing")
        XCTAssertEqual(form(idle, dragging: true), .full)
        XCTAssertEqual(form(.typing(isSteering: false)), .full, "The hotkey or a click to type")
        XCTAssertEqual(form(.ready(isOpenMic: true)), .full, "Listening for follow-ups")
        XCTAssertEqual(form(.working), .full, "Listening to a command, thinking or working")
        XCTAssertEqual(form(.undoChip), .full)
        XCTAssertEqual(form(.working, spot: .custom(x: 0.5, y: 0.5), notch: false), .full)
    }

    func testTheMenuBarPanelShrinksAnIdleBar() {
        let idle = UnifiedBarDisplayMode.ready(isOpenMic: false)
        XCTAssertEqual(form(idle, pointer: true, menuBarPanel: true), .notch, "Hovered but idle: out of the panel's way")
        XCTAssertEqual(form(idle, held: true, menuBarPanel: true), .notch)
        XCTAssertEqual(form(idle, spot: .topRight, pointer: true, menuBarPanel: true), .compact)
        XCTAssertEqual(form(.working, menuBarPanel: true), .full, "Working stays open; it moves clear instead")
    }

    func testFormSizes() {
        let full = CGSize(width: 264, height: 38)
        XCTAssertEqual(TopBarFormPolicy.size(for: .notch, fullSize: full, notchWidth: 185, notchHeight: 32, topBleed: 1),
                       CGSize(width: 185, height: 1 + 32 + TopBarFormPolicy.notchLip))
        XCTAssertEqual(TopBarFormPolicy.size(for: .compact, fullSize: full, notchWidth: 0, notchHeight: 0, topBleed: 1), TopBarFormPolicy.compactSize)
        XCTAssertEqual(TopBarFormPolicy.size(for: .full, fullSize: full, notchWidth: 185, notchHeight: 32, topBleed: 1), full)
        XCTAssertLessThan(TopBarFormPolicy.compactSize.width, full.width)
        // The full bar's width by state.
        XCTAssertEqual(StatusPillController.fullBarWidth(mode: .ready(isOpenMic: false), notchWidth: 185, isPaused: false), 264)
        XCTAssertEqual(StatusPillController.fullBarWidth(mode: .typing(isSteering: false), notchWidth: 185, isPaused: false), NotchBarLayout.barWidth)
        XCTAssertEqual(StatusPillController.fullBarWidth(mode: .working, notchWidth: 0, isPaused: true), 344)
        XCTAssertEqual(StatusPillController.restingBarWidth(notchWidth: 250), 294, "A wide notch widens the bar")
    }
}
