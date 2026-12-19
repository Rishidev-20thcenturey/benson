import CoreGraphics
import Foundation
import ImageIO
import XCTest
@testable import JarvisCore

final class ScreenHistoryTests: XCTestCase {

    private func makeSyntheticJPEG(width: Int, height: Int, r: CGFloat, g: CGFloat, b: CGFloat) throws -> Data {
        let cs = CGColorSpaceCreateDeviceRGB()
        let ctx = try XCTUnwrap(CGContext(
            data: nil,
            width: width,
            height: height,
            bitsPerComponent: 8,
            bytesPerRow: 0,
            space: cs,
            bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue
        ))
        ctx.setFillColor(CGColor(red: r, green: g, blue: b, alpha: 1.0))
        ctx.fill(CGRect(x: 0, y: 0, width: width, height: height))
        let img = try XCTUnwrap(ctx.makeImage())
        let out = NSMutableData()
        let dest = try XCTUnwrap(CGImageDestinationCreateWithData(out as CFMutableData, "public.jpeg" as CFString, 1, nil))
        CGImageDestinationAddImage(dest, img, [kCGImageDestinationLossyCompressionQuality: 0.7] as CFDictionary)
        XCTAssertTrue(CGImageDestinationFinalize(dest))
        return out as Data
    }

    func testPruneEnforcesMaxTenFramesAndTenSecondExpiry() {
        let now = 100.0
        var frames: [ScreenHistoryKeyframe] = []
        // 15 frames from t=85 to t=99 (t=85..89 are >10s old, t=90..99 are within 10s)
        for i in 0..<15 {
            frames.append(ScreenHistoryKeyframe(
                capturedAt: 85.0 + Double(i),
                dHash: UInt64(i + 1),
                jpegData: Data([0xFF, 0xD8]),
                width: 640,
                height: 360,
                excludedAppsKey: "1|"
            ))
        }
        let pruned = ScreenHistoryPolicy.pruneKeyframes(frames, now: now)
        XCTAssertEqual(pruned.count, ScreenHistoryPolicy.maxFrames)
        XCTAssertEqual(pruned.first?.capturedAt, 90.0)
        XCTAssertEqual(pruned.last?.capturedAt, 99.0)

        // When 12 frames are all inside 10s, strictly cap to newest 10
        let dense = (0..<12).map { i in
            ScreenHistoryKeyframe(
                capturedAt: 94.0 + Double(i) * 0.5,
                dHash: UInt64(i + 1),
                jpegData: Data([0xFF, 0xD8]),
                width: 640,
                height: 360,
                excludedAppsKey: "1|"
            )
        }
        let capped = ScreenHistoryPolicy.pruneKeyframes(dense, now: now)
        XCTAssertEqual(capped.count, 10)
        XCTAssertEqual(capped.first?.capturedAt, 95.0)
        XCTAssertEqual(capped.last?.capturedAt, 99.5)
    }

    func testRecordThrottleSkipsStaticNoiseAndRefreshesPeriodically() {
        XCTAssertTrue(ScreenHistoryPolicy.shouldRecordKeyframe(
            lastRecordedAt: nil, lastDHash: nil, now: 10.0, currentDHash: 0x0F0F
        ))
        // Under 1.0s always skipped even with big visual change
        XCTAssertFalse(ScreenHistoryPolicy.shouldRecordKeyframe(
            lastRecordedAt: 10.0, lastDHash: 0x1000, now: 10.6, currentDHash: 0xFFFF
        ))
        // >= 1.0s with >= 3 bits changed records immediately
        XCTAssertTrue(ScreenHistoryPolicy.shouldRecordKeyframe(
            lastRecordedAt: 10.0, lastDHash: 0x1000, now: 11.0, currentDHash: 0x1007
        ))
        // >= 1.0s with <= 2 bits changed stays skipped while under 3.5s
        XCTAssertFalse(ScreenHistoryPolicy.shouldRecordKeyframe(
            lastRecordedAt: 10.0, lastDHash: 0x1000, now: 12.0, currentDHash: 0x1003
        ))
        // >= 3.5s static refreshes so the ring knows the screen remained still
        XCTAssertTrue(ScreenHistoryPolicy.shouldRecordKeyframe(
            lastRecordedAt: 10.0, lastDHash: 0x1000, now: 13.6, currentDHash: 0x1000
        ))
    }

    func testSelectFilmstripEntriesKeepsEndpointsAndLabelsNow() {
        let now = 50.0
        let timestamps = (0..<10).map { 41.0 + Double($0) }
        let hashes: [UInt64] = [0x01, 0x01, 0xFF, 0xFF, 0xF0F0, 0xF0F0, 0xAAAA, 0xAAAA, 0x5555, 0xFFFF0000]
        let picks = ScreenHistoryPolicy.selectFilmstripEntries(
            timestamps: timestamps,
            dHashes: hashes,
            now: now,
            windowSeconds: 10.0
        )
        XCTAssertEqual(picks.count, ScreenHistoryPolicy.maxFilmstripTiles)
        XCTAssertEqual(picks.first?.index, 0)
        XCTAssertEqual(picks.first?.label, "-9s")
        XCTAssertEqual(picks.last?.index, 9)
        XCTAssertEqual(picks.last?.label, "Now")

        // Fewer than 2 frames returns empty so caller falls back to a normal screenshot
        let single = ScreenHistoryPolicy.selectFilmstripEntries(
            timestamps: [49.5],
            dHashes: [0x1],
            now: now
        )
        XCTAssertTrue(single.isEmpty)
    }

    func testGridLayoutBoundsAndDimensions() throws {
        let two = try XCTUnwrap(ScreenHistoryPolicy.computeGridLayout(tileCount: 2, sourceWidth: 640, sourceHeight: 360))
        XCTAssertEqual(two.columns, 2)
        XCTAssertEqual(two.rows, 1)
        XCTAssertLessThanOrEqual(two.canvasSize.width, CGFloat(ScreenHistoryPolicy.filmstripMaxWidth))

        let four = try XCTUnwrap(ScreenHistoryPolicy.computeGridLayout(tileCount: 4, sourceWidth: 640, sourceHeight: 360))
        XCTAssertEqual(four.columns, 2)
        XCTAssertEqual(four.rows, 2)
        XCTAssertEqual(four.tiles.count, 4)
        XCTAssertLessThanOrEqual(four.canvasSize.width, CGFloat(ScreenHistoryPolicy.filmstripMaxWidth))

        let six = try XCTUnwrap(ScreenHistoryPolicy.computeGridLayout(tileCount: 6, sourceWidth: 640, sourceHeight: 360))
        XCTAssertEqual(six.columns, 3)
        XCTAssertEqual(six.rows, 2)
        XCTAssertEqual(six.tiles.count, 6)
        XCTAssertLessThanOrEqual(six.canvasSize.width, CGFloat(ScreenHistoryPolicy.filmstripMaxWidth))
    }

    func testTurn1AutoAttachTriggerMatchesTemporalQueriesAndSkipsDirectActions() {
        XCTAssertTrue(ScreenHistoryPolicy.shouldAutoAttachFilmstripOnTurn1(command: "What just happened?"))
        XCTAssertTrue(ScreenHistoryPolicy.shouldAutoAttachFilmstripOnTurn1(command: "what was that popup a second ago"))
        XCTAssertTrue(ScreenHistoryPolicy.shouldAutoAttachFilmstripOnTurn1(command: "What's happening in this video?"))
        XCTAssertTrue(ScreenHistoryPolicy.shouldAutoAttachFilmstripOnTurn1(command: "Did that finish loading?"))
        XCTAssertTrue(ScreenHistoryPolicy.shouldAutoAttachFilmstripOnTurn1(command: "What flashed on screen?"))

        // Normal static commands & click/edit/draw commands must NOT replace full-res clickable screenshots
        XCTAssertFalse(ScreenHistoryPolicy.shouldAutoAttachFilmstripOnTurn1(command: "Open YouTube"))
        XCTAssertFalse(ScreenHistoryPolicy.shouldAutoAttachFilmstripOnTurn1(command: "Summarize this page"))
        XCTAssertFalse(ScreenHistoryPolicy.shouldAutoAttachFilmstripOnTurn1(command: "Click the popup that just appeared"))
        XCTAssertFalse(ScreenHistoryPolicy.shouldAutoAttachFilmstripOnTurn1(command: "Circle what just changed"))
    }

    func testStitchFilmstripProducesValidContactSheetJPEG() throws {
        let colors: [(CGFloat, CGFloat, CGFloat)] = [
            (0.9, 0.2, 0.2),
            (0.2, 0.8, 0.3),
            (0.2, 0.4, 0.9),
            (0.9, 0.8, 0.2)
        ]
        var keyframes: [ScreenHistoryKeyframe] = []
        for (i, c) in colors.enumerated() {
            let jpg = try makeSyntheticJPEG(width: 640, height: 360, r: c.0, g: c.1, b: c.2)
            keyframes.append(ScreenHistoryKeyframe(
                capturedAt: 100.0 + Double(i * 2),
                dHash: UInt64(1 << (i * 8)),
                jpegData: jpg,
                width: 640,
                height: 360,
                excludedAppsKey: "0|"
            ))
        }

        let strip = try XCTUnwrap(ScreenVisionEngine.stitchFilmstrip(
            from: keyframes,
            now: 106.5,
            windowSeconds: 10.0,
            privacyShieldEnabled: false
        ))
        XCTAssertEqual(strip.frameCount, 4)
        XCTAssertEqual(strip.tileLabels, ["-7s", "-5s", "-3s", "Now"])
        XCTAssertLessThanOrEqual(strip.encodedSize.width, CGFloat(ScreenHistoryPolicy.filmstripMaxWidth))
        XCTAssertGreaterThan(strip.jpegData.count, 1000)
        // Standard JPEG SOI marker (0xFF 0xD8)
        XCTAssertEqual(strip.jpegData[0], 0xFF)
        XCTAssertEqual(strip.jpegData[1], 0xD8)

        let note = ScreenHistoryPolicy.turnPromptNote(for: strip)
        XCTAssertTrue(note.contains("4 frames"))
        XCTAssertTrue(note.contains("NOT clickable pixel coordinates"))
    }

    func testSchemaIncludesScreenHistoryOpAndSeconds() throws {
        let schema = JarvisPrompts.executeBatchJSONSchema
        let props = try XCTUnwrap(schema["properties"] as? [String: Any])
        let actions = try XCTUnwrap(props["actions"] as? [String: Any])
        let items = try XCTUnwrap(actions["items"] as? [String: Any])
        let itemProps = try XCTUnwrap(items["properties"] as? [String: Any])
        let opProp = try XCTUnwrap(itemProps["op"] as? [String: Any])
        let opEnum = try XCTUnwrap(opProp["enum"] as? [String])
        XCTAssertTrue(opEnum.contains("screen_history"))

        let secondsProp = try XCTUnwrap(itemProps["seconds"] as? [String: Any])
        XCTAssertEqual(secondsProp["type"] as? String, "integer")
        XCTAssertTrue(JarvisOrchestrator.observeRequiredOps.contains("screen_history"))
        XCTAssertTrue(JarvisOrchestrator.infoGatheringOps.contains("screen_history"))
    }
}
