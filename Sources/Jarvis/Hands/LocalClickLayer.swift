import AppKit
import CoreGraphics
import Foundation
import ImageIO
import ScreenCaptureKit
import UniformTypeIdentifiers

/// The optional local click layer: asks the on-device model (Swooplet-Omni-2B) which element or point
/// a command means. It only proposes a target. Every click it proposes still goes through the same
/// SafetyGate checks and confirmations as any other click, in the orchestrator.
public enum LocalClickLayer {
    public static let defaultsKey = "jarvis.localClickModel"

    /// The Settings switch (off by default).
    public static var isSwitchedOn: Bool { UserDefaults.standard.bool(forKey: defaultsKey) }

    public static let allClicksDefaultsKey = "jarvis.localClickAllClicks"

    /// Experiment (off by default): the local model is asked first for every click target, even when
    /// accessibility has an exact match, and the log compares both choices.
    public static var allClicksExperiment: Bool {
        isSwitchedOn && UserDefaults.standard.bool(forKey: allClicksDefaultsKey)
    }

    /// Switched on and the model files are installed and verified.
    public static var isEnabled: Bool { isSwitchedOn && LocalClickModelFiles.installedPaths() != nil }

    /// How long a click step may wait for the server to start (it is prewarmed when a command begins).
    public static let serverWaitSeconds: TimeInterval = 20

    // MARK: - List mode

    public struct ListResult: Sendable {
        public let decision: LocalClickPolicy.ListDecision
        public let answer: String
        public let confidence: Double
        public let ms: Int
    }

    /// Asks which listed element `command` means. Nil when the layer is off, the list is empty or the
    /// server is not available within `serverWait` seconds.
    public static func pickFromList(
        command: String,
        elements: [AXNodeSnapshot],
        allowedNodeIDs: Set<Int>?,
        minConfidence: Double,
        serverWait: TimeInterval = serverWaitSeconds
    ) async -> ListResult? {
        guard isEnabled else { return nil }
        let items = LocalClickList.build(from: elements, mustInclude: allowedNodeIDs ?? [])
        guard !items.isEmpty else { return nil }
        let started = Date()
        guard let ep = await LocalClickServer.shared.endpoint(waitingUpTo: serverWait) else { return nil }
        let result = await runList(command: command, items: items, endpoint: ep, allowedNodeIDs: allowedNodeIDs, minConfidence: minConfidence, started: started)
        if case .reject(let why) = result.decision, why.hasPrefix("request failed") {
            await LocalClickServer.shared.noteRequestFailure()
        } else {
            await LocalClickServer.shared.noteUse()
        }
        return result
    }

    public static func runList(
        command: String,
        items: [LocalClickListItem],
        endpoint: LlamaServerClient.Endpoint,
        allowedNodeIDs: Set<Int>?,
        minConfidence: Double,
        started: Date = Date(),
        client: LlamaServerClient? = nil
    ) async -> ListResult {
        let prompt = LocalClickPrompt.list(lines: items.map(\.line), said: command)
        do {
            let c = try await (client ?? LlamaServerClient(endpoint: endpoint)).complete(prompt: prompt, nPredict: 12, timeout: 8)
            let parsed = LocalClickParser.parse(c.text)
            let confidence = LocalClickConfidence.answerProbability(c.tokens)
            let decision = LocalClickPolicy.decideList(
                parsed: parsed,
                confidence: confidence,
                items: items,
                allowedNodeIDs: allowedNodeIDs,
                minConfidence: minConfidence
            )
            return ListResult(decision: decision, answer: c.text, confidence: confidence, ms: elapsedMs(since: started))
        } catch {
            return ListResult(decision: .reject("request failed (\(error))"), answer: "", confidence: 0, ms: elapsedMs(since: started))
        }
    }

    // MARK: - Screenshot mode

    public struct ScreenResult: Sendable {
        /// Global logical point (top-left origin) after the close-up, or nil when there is no usable answer.
        public let point: CGPoint?
        public let firstPoint: CGPoint?
        /// The lower of the two passes (for the log).
        public let confidence: Double
        public let firstConfidence: Double
        public let closeUpConfidence: Double
        public let answer: String
        public let ms: Int
        public let note: String
        /// Time per phase: screen capture, first look, close-up (ms).
        public var captureMs: Int = 0
        public var firstMs: Int = 0
        public var closeUpMs: Int = 0

        public init(point: CGPoint?, firstPoint: CGPoint?, confidence: Double, firstConfidence: Double = 0,
                    closeUpConfidence: Double = 0, answer: String, ms: Int, note: String) {
            self.point = point
            self.firstPoint = firstPoint
            self.confidence = confidence
            self.firstConfidence = firstConfidence
            self.closeUpConfidence = closeUpConfidence
            self.answer = answer
            self.ms = ms
            self.note = note
        }

        /// "capture 150 ms, first look 1.1 s, close-up 0.5 s".
        public var phases: String {
            func t(_ ms: Int) -> String { ms >= 1000 ? String(format: "%.1f s", Double(ms) / 1000) : "\(ms) ms" }
            return "capture \(t(captureMs)), first look \(t(firstMs)), close-up \(t(closeUpMs))"
        }
    }

    /// Looks at the display under `hintPoint` (or the main display), finds the target for `command`,
    /// then looks again at a close-up around it. Nil when the layer is off or the server is unavailable.
    public static func locateOnScreen(
        command: String,
        hintPoint: CGPoint?,
        privacyShieldEnabled: Bool,
        excludedAppNames: Set<String>,
        serverWait: TimeInterval = serverWaitSeconds
    ) async -> ScreenResult? {
        guard isEnabled else { return nil }
        let started = Date()
        guard let ep = await LocalClickServer.shared.endpoint(waitingUpTo: serverWait) else { return nil }
        let shot: (image: CGImage, frame: CGRect)
        let captureStart = Date()
        do {
            shot = try await captureDisplay(containing: hintPoint, privacyShieldEnabled: privacyShieldEnabled, excludedAppNames: excludedAppNames)
        } catch {
            return ScreenResult(point: nil, firstPoint: nil, confidence: 0, answer: "", ms: elapsedMs(since: started), note: "screen capture failed")
        }
        let captureMs = elapsedMs(since: captureStart)
        var result = await runScreenshot(command: command, image: shot.image, displayFrame: shot.frame, endpoint: ep, started: started)
        result.captureMs = captureMs
        if result.note.hasPrefix("request failed") {
            await LocalClickServer.shared.noteRequestFailure()
        } else {
            await LocalClickServer.shared.noteUse()
        }
        return result
    }

    /// Both passes on an image that shows exactly `displayFrame` (global logical points).
    public static func runScreenshot(
        command: String,
        image: CGImage,
        displayFrame: CGRect,
        endpoint: LlamaServerClient.Endpoint,
        started: Date = Date(),
        client injected: LlamaServerClient? = nil
    ) async -> ScreenResult {
        func fail(_ note: String, answer: String = "", first: CGPoint? = nil, confidence: Double = 0) -> ScreenResult {
            ScreenResult(point: nil, firstPoint: first, confidence: confidence, answer: answer, ms: elapsedMs(since: started), note: note)
        }
        let client = injected ?? LlamaServerClient(endpoint: endpoint)
        let prompt = LocalClickPrompt.screenshot(mediaMarker: endpoint.mediaMarker, said: command)
        guard let firstJPEG = jpeg(image, maxPixels: LocalClickPolicy.firstLookMaxPixels) else { return fail("could not encode the screenshot") }

        let first: LlamaServerClient.Completion
        let firstStart = Date()
        do {
            first = try await client.complete(prompt: prompt, images: [firstJPEG], nPredict: 16, timeout: 15)
        } catch {
            return fail("request failed (\(error))")
        }
        let firstMs = elapsedMs(since: firstStart)
        guard let parsed1 = LocalClickParser.parse(first.text) else { return fail("malformed answer", answer: first.text) }
        guard case .point(.click, let x1, let y1) = parsed1.answer, !parsed1.hasMoreSteps else {
            return fail("not a single click", answer: first.text)
        }
        let p1 = LocalClickGrid.point(x: x1, y: y1, in: displayFrame)
        let conf1 = LocalClickConfidence.pointConfidence(first.tokens, spreadScale: LocalClickPolicy.firstLookSpreadScale)

        let closeRect = LocalClickGrid.closeUpRect(around: p1, display: displayFrame, fraction: LocalClickPolicy.closeUpFraction)
        let pixelRect = LocalClickGrid.pixelRect(
            forLogical: closeRect,
            display: displayFrame,
            imagePixelSize: CGSize(width: image.width, height: image.height)
        )
        guard pixelRect.width >= 16, pixelRect.height >= 16,
              let crop = image.cropping(to: pixelRect),
              let closeJPEG = jpeg(crop, maxPixels: LocalClickPolicy.closeUpMaxPixels) else {
            return fail("could not cut the close-up", answer: first.text, first: p1, confidence: conf1)
        }
        let second: LlamaServerClient.Completion
        let closeStart = Date()
        do {
            second = try await client.complete(prompt: prompt, images: [closeJPEG], nPredict: 16, timeout: 10)
        } catch {
            return fail("request failed (\(error))", answer: first.text, first: p1, confidence: conf1)
        }
        let closeMs = elapsedMs(since: closeStart)
        let answers = first.text + " | " + second.text
        guard let parsed2 = LocalClickParser.parse(second.text),
              case .point(.click, let x2, let y2) = parsed2.answer else {
            return fail("close-up was not a click", answer: answers, first: p1, confidence: 0)
        }
        let p2 = LocalClickGrid.point(x: x2, y: y2, in: closeRect)
        let conf2 = LocalClickConfidence.pointConfidence(second.tokens, spreadScale: LocalClickPolicy.closeUpSpreadScale)
        var result = ScreenResult(
            point: p2,
            firstPoint: p1,
            confidence: min(conf1, conf2),
            firstConfidence: conf1,
            closeUpConfidence: conf2,
            answer: answers,
            ms: elapsedMs(since: started),
            note: String(format: "first %.2f, close-up %.2f", conf1, conf2)
        )
        result.firstMs = firstMs
        result.closeUpMs = closeMs
        return result
    }

    // MARK: - Pixels

    /// One capture of a whole display at its native resolution, without Benson's own windows and without
    /// the apps Privacy Shield hides. The image goes only to the local model.
    static func captureDisplay(
        containing hint: CGPoint?,
        privacyShieldEnabled: Bool,
        excludedAppNames: Set<String>
    ) async throws -> (image: CGImage, frame: CGRect) {
        let content = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: true)
        let display = hint.flatMap { h in content.displays.first { $0.frame.contains(h) } }
            ?? content.displays.first { CGDisplayIsMain($0.displayID) != 0 }
            ?? content.displays.first
        guard let display else { throw CocoaError(.featureUnsupported) }
        let blocked = ScreenVisionEngine.computeBlockedApplications(
            from: content.applications,
            privacyShieldEnabled: privacyShieldEnabled,
            excludedAppNames: excludedAppNames
        )
        let filter = SCContentFilter(display: display, excludingApplications: blocked, exceptingWindows: [])
        let scale = max(1, CGFloat(filter.pointPixelScale))
        let config = SCStreamConfiguration()
        config.width = Int((display.frame.width * scale).rounded())
        config.height = Int((display.frame.height * scale).rounded())
        config.showsCursor = false
        config.scalesToFit = true
        config.colorSpaceName = CGColorSpace.sRGB
        let image = try await SCScreenshotManager.captureImage(contentFilter: filter, configuration: config)
        return (image, display.frame)
    }

    /// JPEG (quality 0.9) of `image`, scaled down to at most `maxPixels`.
    public static func jpeg(_ image: CGImage, maxPixels: Double) -> Data? {
        let target = LocalClickGrid.fittedSize(CGSize(width: image.width, height: image.height), maxPixels: maxPixels)
        guard target.width >= 1, target.height >= 1 else { return nil }
        var source = image
        if Int(target.width) < image.width || Int(target.height) < image.height {
            guard let space = CGColorSpace(name: CGColorSpace.sRGB),
                  let ctx = CGContext(
                      data: nil,
                      width: Int(target.width),
                      height: Int(target.height),
                      bitsPerComponent: 8,
                      bytesPerRow: 0,
                      space: space,
                      bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue
                  ) else {
                return nil
            }
            ctx.interpolationQuality = .high
            ctx.draw(image, in: CGRect(origin: .zero, size: target))
            guard let scaled = ctx.makeImage() else { return nil }
            source = scaled
        }
        let data = NSMutableData()
        guard let dest = CGImageDestinationCreateWithData(data as CFMutableData, UTType.jpeg.identifier as CFString, 1, nil) else {
            return nil
        }
        CGImageDestinationAddImage(dest, source, [kCGImageDestinationLossyCompressionQuality: 0.9] as CFDictionary)
        guard CGImageDestinationFinalize(dest) else { return nil }
        return data as Data
    }

    static func elapsedMs(since start: Date) -> Int {
        max(0, Int((Date().timeIntervalSince(start) * 1000).rounded()))
    }
}
