import AppKit
import CoreGraphics
import CoreText
import Foundation
import XCTest
@testable import JarvisCore

/// When a turn gets a screenshot, how big it is, and an offline bench of what each size costs to prepare.
final class AgentCoreScreenshotTests: XCTestCase {

    // MARK: - Every-turn default and reading cues

    func testScreenshotOnEveryInteractiveTurnByDefault() {
        // TextEdit, Notes, Mail, Finder: not in the visual-first list, still get a screenshot.
        XCTAssertTrue(ScreenshotPolicy.turnWantsScreenshot(pureNonVisual: false, everyTurn: true, appIsVisual: false, forced: false))
        // The one exception: a pure factual first-turn command ("who is Ada Lovelace").
        XCTAssertFalse(ScreenshotPolicy.turnWantsScreenshot(pureNonVisual: true, everyTurn: true, appIsVisual: true, forced: true))
        // Setting off: the old rule (visual-first apps, or a turn that asked for one).
        XCTAssertFalse(ScreenshotPolicy.turnWantsScreenshot(pureNonVisual: false, everyTurn: false, appIsVisual: false, forced: false))
        XCTAssertTrue(ScreenshotPolicy.turnWantsScreenshot(pureNonVisual: false, everyTurn: false, appIsVisual: true, forced: false))
        XCTAssertTrue(ScreenshotPolicy.turnWantsScreenshot(pureNonVisual: false, everyTurn: false, appIsVisual: false, forced: true))
    }

    func testReadingQuestionsAskForAScreenshotOnTurnOne() {
        for command in [
            "what does this email say",
            "summarize this document",
            "read this to me",
            "what's in this file",
            "translate this paragraph",
            "who sent this",
            "proofread my reply",
            "what's wrong with this code",
            "tell me what this error means"
        ] {
            XCTAssertTrue(ScreenshotPolicy.commandWantsVision(command), command)
        }
        // The original visual cues still work.
        XCTAssertTrue(ScreenshotPolicy.commandWantsVision("circle the total"))
        XCTAssertTrue(ScreenshotPolicy.commandWantsVision("what\u{2019}s on my screen"))
        // Plain actions and facts do not force one by cue.
        for command in ["open Spotify", "set a timer for ten minutes", "who is Ada Lovelace", "play some jazz"] {
            XCTAssertFalse(ScreenshotPolicy.commandWantsVision(command), command)
        }
    }

    // MARK: - High-resolution tier sizing

    func testImageTokenEstimateMatchesAnthropicFormula() {
        XCTAssertEqual(ScreenshotPolicy.estimatedImageTokens(width: 1024, height: 665), 888)
        XCTAssertEqual(ScreenshotPolicy.estimatedImageTokens(width: 1512, height: 982), 1944)
        XCTAssertEqual(ScreenshotPolicy.estimatedImageTokens(width: 2560, height: 1440), 4784)
        XCTAssertEqual(ScreenshotPolicy.estimatedImageTokens(width: 0, height: 100), 0)
    }

    func testHighResWidthIsNativeUpToTheLimits() {
        // A 14-inch MacBook Pro at default scaling: one image pixel per point.
        XCTAssertEqual(ScreenshotPolicy.highResMaxWidth(displayLogicalSize: CGSize(width: 1512, height: 982)), 1512)
        // A 2560 x 1440 display lands exactly on the token limit.
        XCTAssertEqual(ScreenshotPolicy.highResMaxWidth(displayLogicalSize: CGSize(width: 2560, height: 1440)), 2560)
        // Wider than the long-edge limit: capped at 2,576.
        let wide = ScreenshotPolicy.highResMaxWidth(displayLogicalSize: CGSize(width: 3440, height: 1440))
        XCTAssertEqual(wide, 2576)
        // A 4:3 display hits the token limit before the long-edge limit and is reduced until it fits.
        let fourThree = CGSize(width: 2732, height: 2048)
        let w = ScreenshotPolicy.highResMaxWidth(displayLogicalSize: fourThree)
        let h = Int((Double(w) * 2048.0 / 2732.0).rounded(.down))
        XCTAssertLessThanOrEqual(w, 2576)
        XCTAssertLessThanOrEqual(ScreenshotPolicy.estimatedImageTokens(width: w, height: h), ScreenshotPolicy.highResMaxImageTokens)
        XCTAssertGreaterThan(w, 1800, "it is not reduced further than the limits require")
    }

    func testHighResTierModels() {
        for model in ["claude-haiku-5-5", "claude-sonnet-5-5", "claude-opus-5-5", "claude-fable-5-2", "claude-opus-4-7"] {
            XCTAssertTrue(ScreenshotPolicy.supportsHighResTier(modelID: model), model)
        }
        for model in ["claude-haiku-4-5-20251001", "claude-sonnet-4-6", "gpt-6-luna", "qwen3-vl"] {
            XCTAssertFalse(ScreenshotPolicy.supportsHighResTier(modelID: model), model)
        }
        XCTAssertGreaterThan(ScreenshotPolicy.highResJPEGQuality, ScreenshotPolicy.standardJPEGQuality)
    }

    func testMetricsLineCarriesEverythingNeededToCompareSettings() {
        let line = ScreenshotPolicy.metricsLine(width: 1512, height: 982, bytes: 412_672, captureMs: 141, encodeMs: 17.6, highRes: true, reused: false)
        XCTAssertEqual(line, "Screenshot 1512x982 px, capture 141 ms, encode 18 ms, 403 KB, about 1944 image tokens, high-res")
        let cached = ScreenshotPolicy.metricsLine(width: 1024, height: 665, bytes: 150_000, captureMs: 3, encodeMs: nil, highRes: false, reused: true)
        XCTAssertEqual(cached, "Screenshot 1024x665 px, reused, encode cached, 146 KB, about 888 image tokens")
    }

    // MARK: - Offline bench: encode time and size at 1024, 1280 and native

    /// Draws something shaped like a real screen (a toolbar, a sidebar, many lines of small text, a few blocks
    /// of flat colour and a photo-like gradient), so JPEG size and time are in a realistic range.
    private func makeScreenLikeImage(width: Int, height: Int) throws -> CGImage {
        let ctx = try XCTUnwrap(CGContext(
            data: nil,
            width: width,
            height: height,
            bitsPerComponent: 8,
            bytesPerRow: 0,
            space: CGColorSpaceCreateDeviceRGB(),
            bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue
        ))
        ctx.setFillColor(CGColor(red: 0.98, green: 0.98, blue: 0.99, alpha: 1))
        ctx.fill(CGRect(x: 0, y: 0, width: width, height: height))
        // Toolbar and sidebar.
        ctx.setFillColor(CGColor(red: 0.90, green: 0.91, blue: 0.93, alpha: 1))
        ctx.fill(CGRect(x: 0, y: height - 52, width: width, height: 52))
        ctx.setFillColor(CGColor(red: 0.94, green: 0.95, blue: 0.97, alpha: 1))
        ctx.fill(CGRect(x: 0, y: 0, width: 240, height: height - 52))
        // Photo-like gradient block.
        let colors = [CGColor(red: 0.15, green: 0.35, blue: 0.75, alpha: 1), CGColor(red: 0.95, green: 0.55, blue: 0.25, alpha: 1)] as CFArray
        if let gradient = CGGradient(colorsSpace: CGColorSpaceCreateDeviceRGB(), colors: colors, locations: [0, 1]) {
            ctx.saveGState()
            ctx.clip(to: CGRect(x: width - 520, y: height - 420, width: 460, height: 300))
            ctx.drawLinearGradient(gradient, start: CGPoint(x: width - 520, y: height - 420), end: CGPoint(x: width - 60, y: height - 120), options: [])
            ctx.restoreGState()
        }
        // Buttons.
        for i in 0..<8 {
            ctx.setFillColor(CGColor(red: 0.20, green: 0.48, blue: 0.96, alpha: 1))
            ctx.fill(CGRect(x: 260 + i * 110, y: height - 42, width: 92, height: 30))
        }
        // Dense small text, the part JPEG finds expensive.
        let font = NSFont.systemFont(ofSize: 13)
        let words = ["Invoice", "total", "Reply", "Forward", "Archive", "Benson", "Meeting", "Tuesday", "attachment", "Draft", "1,284.50", "Subject:"]
        var y = height - 80
        var lineIndex = 0
        while y > 20 {
            var text = ""
            for w in 0..<14 { text += words[(lineIndex * 3 + w) % words.count] + " " }
            let attributed = NSAttributedString(string: text, attributes: [
                .font: font,
                .foregroundColor: NSColor(calibratedWhite: lineIndex % 5 == 0 ? 0.1 : 0.3, alpha: 1)
            ])
            let line = CTLineCreateWithAttributedString(attributed)
            ctx.textPosition = CGPoint(x: 260, y: y)
            CTLineDraw(line, ctx)
            let sidebar = NSAttributedString(string: words[lineIndex % words.count], attributes: [.font: font, .foregroundColor: NSColor(calibratedWhite: 0.2, alpha: 1)])
            ctx.textPosition = CGPoint(x: 18, y: y)
            CTLineDraw(CTLineCreateWithAttributedString(sidebar), ctx)
            y -= 19
            lineIndex += 1
        }
        return try XCTUnwrap(ctx.makeImage())
    }

    private func median(_ values: [Double]) -> Double {
        let sorted = values.sorted()
        return sorted.isEmpty ? 0 : sorted[sorted.count / 2]
    }

    /// Repeatable offline measurement. Run it on its own with
    /// `swift test --filter testScreenshotEncodeBench` and read the BENCH lines.
    /// It measures local preparation only (downscale and JPEG encode); upload and model time are not included.
    func testScreenshotEncodeBench() throws {
        let displays: [(name: String, size: CGSize)] = [
            ("MacBook 1512x982", CGSize(width: 1512, height: 982)),
            ("External 2560x1440", CGSize(width: 2560, height: 1440))
        ]
        print("BENCH screenshot preparation (median of 7 runs; local downscale + JPEG encode only)")
        for display in displays {
            let native = try makeScreenLikeImage(width: Int(display.size.width), height: Int(display.size.height))
            let nativeWidth = ScreenshotPolicy.highResMaxWidth(displayLogicalSize: display.size)
            let cases: [(label: String, maxWidth: Int?, quality: CGFloat)] = [
                ("1024 px q0.65 (routine turns today)", 1024, ScreenshotPolicy.standardJPEGQuality),
                ("1280 px q0.65 (retries and dense apps today)", 1280, ScreenshotPolicy.standardJPEGQuality),
                ("native \(nativeWidth) px q0.65", nativeWidth, ScreenshotPolicy.standardJPEGQuality),
                ("native \(nativeWidth) px q0.80 (high-res setting)", nativeWidth, ScreenshotPolicy.highResJPEGQuality)
            ]
            var bytesByCase: [Int] = []
            for testCase in cases {
                var encodeTimes: [Double] = []
                var downscaleTimes: [Double] = []
                var last: (width: Int, height: Int, bytes: Int, downscaleMs: Double, encodeMs: Double)?
                for _ in 0..<7 {
                    let m = try XCTUnwrap(ScreenVisionEngine.measureEncode(native, maxWidth: testCase.maxWidth, quality: testCase.quality))
                    encodeTimes.append(m.encodeMs)
                    downscaleTimes.append(m.downscaleMs)
                    last = m
                }
                let result = try XCTUnwrap(last)
                let tokens = ScreenshotPolicy.estimatedImageTokens(width: result.width, height: result.height)
                // base64 adds a third to what is uploaded.
                let uploadKB = Double(result.bytes) * 4.0 / 3.0 / 1024.0
                print(String(
                    format: "BENCH %@ | %@ -> %dx%d, %.0f KB JPEG (%.0f KB as base64), prepare %.1f ms (downscale %.1f + encode %.1f), about %d image tokens",
                    display.name, testCase.label, result.width, result.height,
                    Double(result.bytes) / 1024.0, uploadKB,
                    median(downscaleTimes) + median(encodeTimes), median(downscaleTimes), median(encodeTimes), tokens
                ))
                bytesByCase.append(result.bytes)
                XCTAssertGreaterThan(result.bytes, 1000)
                XCTAssertLessThanOrEqual(tokens, ScreenshotPolicy.highResMaxImageTokens)
            }
            XCTAssertGreaterThan(bytesByCase[1], bytesByCase[0], "1280 px is a bigger upload than 1024 px")
            XCTAssertGreaterThan(bytesByCase[2], bytesByCase[1], "native is a bigger upload than 1280 px")
            XCTAssertGreaterThan(bytesByCase[3], bytesByCase[2], "higher JPEG quality is a bigger upload at the same size")
        }
    }

    func testEncodeTimingIsRecordedAndClearedOnRead() throws {
        let image = try makeScreenLikeImage(width: 640, height: 400)
        _ = ScreenVisionEngine.consumeLastEncodeMs()
        XCTAssertNotNil(ScreenVisionEngine.measureEncode(image, maxWidth: nil, quality: 0.65))
        XCTAssertNotNil(ScreenVisionEngine.consumeLastEncodeMs())
        XCTAssertNil(ScreenVisionEngine.consumeLastEncodeMs(), "a frame served from a cached JPEG reports no encode")
        XCTAssertEqual(ScreenVisionEngine.liveRingMaxWidth, 1280)
    }
}
