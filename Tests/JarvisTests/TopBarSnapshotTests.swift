import AppKit
import SwiftUI
import XCTest
@testable import JarvisCore

/// Renders the real top bar window in each state and captures it exactly as the window server
/// draws it (no `.boundsIgnoreFraming`, so a window shadow would be captured too), then saves it
/// composited on white and on black, in light and dark mode. It also checks every capture: no soft
/// halo (a shadow) and no square corner (a backdrop) outside the bar's own shape. Opt-in, because
/// it opens windows:
///
///     BENSON_TOPBAR_SNAPSHOT_DIR=/path/to/folder swift test --filter TopBarSnapshotTests
///
/// The bar is placed on made-up displays far off screen (one with a 185 x 32 pt notch, one
/// without), so the renders do not depend on the Mac running them.
@MainActor
final class TopBarSnapshotTests: XCTestCase {

    private struct Scenario {
        let name: String
        var display: Display = .notch
        var spot: TopBarSpot = .topCenter
        var hovered = false
        /// Only the bar is showing (no card), so the capture must be exactly the bar's rect.
        var barOnly = true
        var expectedForm: TopBarForm?
        let apply: (AppState) -> Void
    }

    private enum Display {
        case notch, plain

        var screen: TopBarScreen {
            switch self {
            case .notch:
                let frame = CGRect(x: -9_000, y: 4_000, width: 1512, height: 982)
                return TopBarScreen(key: "snapshot-notch", frame: frame,
                                    visibleFrame: CGRect(x: frame.minX, y: frame.minY + 81, width: 1512, height: 868),
                                    safeAreaTop: 32)
            case .plain:
                let frame = CGRect(x: -9_000, y: 7_000, width: 1512, height: 982)
                return TopBarScreen(key: "snapshot-plain", frame: frame,
                                    visibleFrame: CGRect(x: frame.minX, y: frame.minY + 81, width: 1512, height: 876))
            }
        }

        var notchWidth: CGFloat { self == .notch ? 185 : 0 }
    }

    func testRenderTopBarSnapshots() throws {
        guard let outDir = ProcessInfo.processInfo.environment["BENSON_TOPBAR_SNAPSHOT_DIR"], !outDir.isEmpty else {
            throw XCTSkip("Set BENSON_TOPBAR_SNAPSHOT_DIR to render top bar snapshots.")
        }
        let folder = URL(fileURLWithPath: outDir, isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)

        _ = NSApplication.shared
        NSApp.setActivationPolicy(.accessory)
        let state = AppState.shared
        let controller = StatusPillController.shared
        let savedListening = state.isWakeListeningEnabled
        let savedPositions = state.topBarPositions
        defer {
            reset(state)
            state.isWakeListeningEnabled = savedListening
            state.topBarPositions = savedPositions
            controller.snapshotScreenOverride = nil
            controller.snapshotForcesPointerOver = false
            controller.isRenderingSnapshot = false
            controller.hide()
            NSApp.appearance = nil
        }
        controller.isRenderingSnapshot = true
        reset(state)
        controller.start(appState: state)
        HUDOverlayController.shared.start(appState: state)

        let lowerRight = TopBarSpot.custom(x: 0.8, y: 0.85)
        let scenarios: [Scenario] = [
            // Resting: notch width at top center with a notch, a small pill otherwise.
            Scenario(name: "resting-notch", expectedForm: .notch) { _ in },
            Scenario(name: "resting-no-notch", display: .plain, expectedForm: .compact) { _ in },
            Scenario(name: "resting-moved", spot: lowerRight, expectedForm: .compact) { _ in },
            // Expanded on hover.
            Scenario(name: "expanded-notch", hovered: true, expectedForm: .full) { _ in },
            Scenario(name: "expanded-no-notch", display: .plain, hovered: true, expectedForm: .full) { _ in },
            // Busy states, all full width.
            Scenario(name: "open-mic", expectedForm: .full) { s in
                s.isWakeListeningEnabled = true
                s.isSessionAwake = true
            },
            Scenario(name: "working", expectedForm: .full) { s in
                s.phase = .acting
                s.liveStatusText = "Waiting"
            },
            Scenario(name: "paused", expectedForm: .full) { s in
                s.pausedByUserTakeover = true
            },
            Scenario(name: "undo", expectedForm: .full) { s in
                s.lastTaskUndoSummary = "Closed 2 tabs"
                s.canUndoLastTask = true
                s.undoChipStartedAt = Date()
            },
            Scenario(name: "typing", expectedForm: .full) { _ in
                StatusPillController.shared.showCommandBar()
            },
            Scenario(name: "reply", expectedForm: .full) { s in
                s.replyText = "The article compares three standing desks and recommends the cheapest one."
            },
            Scenario(name: "confirm", barOnly: false, expectedForm: .full) { s in
                s.phase = .confirming
                s.pendingConfirmation = Self.sampleConfirmation
            },
            // Lower half of the screen: cards open above the bar, and it grows upward.
            Scenario(name: "lower-half-confirm", spot: lowerRight, barOnly: false, expectedForm: .full) { s in
                s.phase = .confirming
                s.pendingConfirmation = Self.sampleConfirmation
            },
            Scenario(name: "lower-half-typing", spot: lowerRight, expectedForm: .full) { _ in
                StatusPillController.shared.showCommandBar()
            },
            // Flush against the right edge: the wider typing bar shifts inward, still on screen.
            Scenario(name: "right-edge-typing", spot: .custom(x: 1, y: 0.2), expectedForm: .full) { _ in
                StatusPillController.shared.showCommandBar()
            }
        ]

        // BENSON_TOPBAR_SNAPSHOT_ONLY=reply,typing renders just those.
        let only = ProcessInfo.processInfo.environment["BENSON_TOPBAR_SNAPSHOT_ONLY"]?
            .split(separator: ",").map(String.init) ?? []
        let selected = only.isEmpty ? scenarios : scenarios.filter { only.contains($0.name) }
        var report: [String] = []
        for appearance in [NSAppearance.Name.aqua, .darkAqua] {
            NSApp.appearance = NSAppearance(named: appearance)
            let mode = appearance == .aqua ? "light" : "dark"
            for scenario in selected {
                reset(state)
                let screen = scenario.display.screen
                controller.snapshotScreenOverride = (screen, scenario.display.notchWidth)
                var positions = TopBarPositions.standard
                positions.setSpot(scenario.spot, forDisplay: screen.key)
                state.topBarPositions = positions
                controller.snapshotForcesPointerOver = scenario.hovered
                controller.syncNow(appState: state)
                spin(1.6)
                scenario.apply(state)
                controller.syncNow(appState: state)
                spin(1.0)

                guard let window = controller.snapshotWindow, window.isVisible else {
                    XCTFail("The top bar is not on screen for \(scenario.name)")
                    continue
                }
                if let expected = scenario.expectedForm {
                    XCTAssertEqual(controller.snapshotForm, expected, "\(scenario.name): form")
                }
                // Everything stays on screen: the bar (outside the notch) and its cards.
                let bounds = TopBarGeometry.bounds(on: screen).insetBy(dx: -0.5, dy: -0.5)
                if controller.snapshotForm != .notch, let barRect = controller.snapshotBarRect {
                    XCTAssertTrue(bounds.contains(barRect), "\(scenario.name): bar \(barRect) leaves \(bounds)")
                }
                if let cardRect = controller.snapshotCardRect {
                    XCTAssertTrue(screen.visibleFrame.contains(cardRect), "\(scenario.name): card \(cardRect) leaves the screen")
                }
                let name = "topbar-\(scenario.name)-\(mode)"
                guard let image = try save(window, as: name, in: folder) else { continue }
                let check = Self.inspect(image, cornersSquareAtTop: controller.snapshotForm == .notch)
                report.append("\(name): painted \(check.paintedWidth)x\(check.paintedHeight) px, halo pixels \(check.haloPixels), clear corners \(check.cornersClear)")
                XCTAssertEqual(check.haloPixels, 0, "\(name): something soft (a shadow) is painted outside the bar")
                XCTAssertTrue(check.cornersClear, "\(name): a square corner is painted outside the bar's rounded shape")
                if scenario.barOnly, let bar = controller.snapshotBarRectInWindow {
                    // Nothing at all outside the bar: the capture is cropped to what is painted.
                    let scale = window.backingScaleFactor
                    XCTAssertEqual(CGFloat(check.paintedWidth), (bar.width * scale).rounded(), accuracy: 2, "\(name): painted width")
                    XCTAssertEqual(CGFloat(check.paintedHeight), (bar.height * scale).rounded(), accuracy: 2, "\(name): painted height")
                }
                if scenario.name == "reply", let reply = Self.replyWindow() {
                    var card = try save(reply, as: "topbar-reply-card-\(mode)", in: folder, failIfEmpty: false)
                    if card == nil {
                        // The reply window's first showing in a test run can come up empty
                        // (seen before this change too): show the reply again.
                        let text = state.replyText
                        state.replyText = nil
                        spin(0.6)
                        state.replyText = text
                        spin(1.2)
                        card = try save(reply, as: "topbar-reply-card-\(mode)", in: folder)
                    }
                    if let card {
                        // The card keeps a soft shadow that follows its rounded shape. It must fade
                        // out inside the window, or the window edge cuts it into a straight line.
                        let scale = reply.backingScaleFactor
                        XCTAssertLessThan(CGFloat(card.width), reply.frame.width * scale - 4, "Reply card shadow cut off at the sides")
                        XCTAssertLessThan(CGFloat(card.height), reply.frame.height * scale - 4, "Reply card shadow cut off at the top or bottom")
                    }
                }
            }
        }
        try report.joined(separator: "\n").write(to: folder.appendingPathComponent("topbar-checks.txt"), atomically: true, encoding: .utf8)
    }

    private static let sampleConfirmation = PendingConfirmation(
        summary: "Send the email to Sarah",
        reason: "Sending can't be undone.",
        commandPreview: ""
    )

    // MARK: - State

    private func reset(_ state: AppState) {
        StatusPillController.shared.hideCommandBar(restoreFocus: false)
        state.replyText = nil
        state.pendingConfirmation = nil
        state.canUndoLastTask = false
        state.lastTaskUndoSummary = ""
        state.undoChipStartedAt = nil
        state.pausedByUserTakeover = false
        state.errorPillLabel = nil
        state.liveStatusText = ""
        state.isSessionAwake = false
        state.phase = .sleeping
    }

    private func spin(_ seconds: TimeInterval) {
        RunLoop.main.run(until: Date().addingTimeInterval(seconds))
    }

    private static func replyWindow() -> NSWindow? {
        NSApp.windows.first {
            $0.isVisible && String(describing: type(of: $0)).contains("HUDPassthroughPanel") && $0.frame.width < 800
        }
    }

    // MARK: - Capture

    private func save(_ window: NSWindow, as name: String, in folder: URL, failIfEmpty: Bool = true) throws -> CGImage? {
        // While typing the bar hides from screen capture on purpose; let this one capture see it.
        let sharing = window.sharingType
        window.sharingType = .readOnly
        defer { window.sharingType = sharing }
        window.displayIfNeeded()
        spin(0.15)
        // The window server crops the capture to what is painted, window shadow included.
        var image: CGImage?
        for _ in 0..<3 where image == nil {
            image = CGWindowListCreateImage(.null, .optionIncludingWindow, CGWindowID(window.windowNumber), [.bestResolution])
            if image == nil { spin(0.3) }
        }
        guard let captured = image else {
            if failIfEmpty {
                XCTFail("Nothing painted in \(name): window \(window.frame), visible \(window.isVisible)")
            }
            return nil
        }
        for (backdrop, label) in [(CGColor(gray: 1, alpha: 1), "white"), (CGColor(gray: 0, alpha: 1), "black")] {
            guard let composed = Self.composite(captured, over: backdrop) else { continue }
            let rep = NSBitmapImageRep(cgImage: composed)
            guard let data = rep.representation(using: .png, properties: [:]) else { continue }
            try data.write(to: folder.appendingPathComponent("\(name)-on-\(label).png"))
        }
        return captured
    }

    static func composite(_ image: CGImage, over backdrop: CGColor) -> CGImage? {
        guard let context = CGContext(
            data: nil, width: image.width, height: image.height, bitsPerComponent: 8, bytesPerRow: 0,
            space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue
        ) else { return nil }
        let rect = CGRect(x: 0, y: 0, width: image.width, height: image.height)
        context.setFillColor(backdrop)
        context.fill(rect)
        context.draw(image, in: rect)
        return context.makeImage()
    }

    // MARK: - Checks

    struct Inspection {
        /// Partly transparent pixels more than 3 px from anything solid: a shadow or glow.
        var haloPixels: Int
        /// The corners of the painted area are transparent (rounded), except the top two of the
        /// notch-width bar, which meet the top of the screen square like the notch.
        var cornersClear: Bool
        /// Size of everything painted (alpha above 2).
        var paintedWidth: Int
        var paintedHeight: Int
    }

    /// Looks for anything painted outside the bar's own shape. Inside the bar everything sits on
    /// solid black, so the only partly transparent pixels should be the anti-aliased rim.
    static func inspect(_ image: CGImage, cornersSquareAtTop: Bool) -> Inspection {
        let w = image.width
        let h = image.height
        var pixels = [UInt8](repeating: 0, count: w * h * 4)
        guard let context = CGContext(
            data: &pixels, width: w, height: h, bitsPerComponent: 8, bytesPerRow: w * 4,
            space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue
        ) else { return Inspection(haloPixels: -1, cornersClear: false, paintedWidth: 0, paintedHeight: 0) }
        context.draw(image, in: CGRect(x: 0, y: 0, width: w, height: h))
        func alpha(_ x: Int, _ y: Int) -> UInt8 { pixels[(y * w + x) * 4 + 3] }

        // Solid pixels, grown by 3 px in each direction.
        let reach = 3
        var solid = [Bool](repeating: false, count: w * h)
        for y in 0..<h { for x in 0..<w where alpha(x, y) >= 250 { solid[y * w + x] = true } }
        var rows = [Bool](repeating: false, count: w * h)
        for y in 0..<h {
            for x in 0..<w where solid[y * w + x] {
                for dx in max(0, x - reach)...min(w - 1, x + reach) { rows[y * w + dx] = true }
            }
        }
        var near = [Bool](repeating: false, count: w * h)
        for y in 0..<h {
            for x in 0..<w where rows[y * w + x] {
                for dy in max(0, y - reach)...min(h - 1, y + reach) { near[dy * w + x] = true }
            }
        }
        var halo = 0
        for y in 0..<h {
            for x in 0..<w {
                let a = alpha(x, y)
                if a > 2 && a < 250 && !near[y * w + x] { halo += 1 }
            }
        }

        // The painted area (the window server may add a few transparent pixels around it).
        var minX = w, minY = h, maxX = -1, maxY = -1
        for y in 0..<h {
            for x in 0..<w where alpha(x, y) > 2 {
                minX = min(minX, x); maxX = max(maxX, x)
                minY = min(minY, y); maxY = max(maxY, y)
            }
        }
        guard maxX >= minX, maxY >= minY else {
            return Inspection(haloPixels: halo, cornersClear: false, paintedWidth: 0, paintedHeight: 0)
        }
        // Rows are top to bottom in the buffer.
        let open = { (x: Int, y: Int) in alpha(x, y) < 24 }
        let bottomClear = open(minX, maxY) && open(maxX, maxY)
        let topClear = open(minX, minY) && open(maxX, minY)
        let clear = cornersSquareAtTop ? bottomClear : (bottomClear && topClear)
        return Inspection(haloPixels: halo, cornersClear: clear, paintedWidth: maxX - minX + 1, paintedHeight: maxY - minY + 1)
    }
}
