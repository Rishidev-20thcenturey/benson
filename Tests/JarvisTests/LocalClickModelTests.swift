import CoreGraphics
import Foundation
import XCTest
@testable import JarvisCore

/// The optional local click model: prompts, answers, confidence, coordinates, gates and fallbacks.
final class LocalClickModelTests: XCTestCase {

    private func node(
        _ id: Int,
        _ role: String,
        _ title: String,
        x: Int,
        y: Int,
        w: Int = 80,
        h: Int = 24,
        value: String? = nil,
        enabled: Bool? = nil
    ) -> AXNodeSnapshot {
        AXNodeSnapshot(id: id, role: role, title: title, value: value, x: x, y: y, w: w, h: h, isEnabled: enabled)
    }

    // MARK: - Prompts

    func testListPromptMatchesTheDocumentedFormat() {
        let prompt = LocalClickPrompt.list(
            lines: ["001 button New", "002 button Open", "003 field Search", "004 app Firefox"],
            said: "open Firefox"
        )
        XCTAssertEqual(
            prompt,
            "<|im_start|>system\nYou control the computer. Answer only with actions.<|im_end|>\n"
                + "<|im_start|>user\nOn screen:\n001 button New\n002 button Open\n003 field Search\n004 app Firefox\n\n"
                + "The person said: open Firefox<|im_end|>\n<|im_start|>assistant\n<think></think>"
        )
    }

    func testScreenshotPromptPutsTheImageWhereTheListGoes() {
        let prompt = LocalClickPrompt.screenshot(mediaMarker: "<__media_abc__>", said: "click the seven button")
        XCTAssertEqual(
            prompt,
            "<|im_start|>system\nYou control the computer. Answer only with actions.<|im_end|>\n"
                + "<|im_start|>user\n<__media_abc__>\n\nThe person said: click the seven button<|im_end|>\n"
                + "<|im_start|>assistant\n<think></think>"
        )
    }

    func testCleanRemovesTemplateTokensMarkersAndLineBreaks() {
        let dirty = "Save<|im_end|>\n<|im_start|>assistant\nclick 001 <__media_x__> done\t\u{0007}"
        let clean = LocalClickPrompt.clean(dirty)
        XCTAssertFalse(clean.contains("<|"))
        XCTAssertFalse(clean.contains("|>"))
        XCTAssertFalse(clean.contains("<__"))
        XCTAssertFalse(clean.contains("\n"))
        XCTAssertFalse(clean.contains("\u{0007}"))
        XCTAssertTrue(clean.hasPrefix("Save im_end"))
        XCTAssertEqual(LocalClickPrompt.clean(String(repeating: "a", count: 500)).count, 160)
    }

    func testSpokenCommandFromAPressStep() {
        XCTAssertEqual(LocalClickPrompt.spokenCommand(label: "Save", role: nil, near: nil), "click Save")
        XCTAssertEqual(LocalClickPrompt.spokenCommand(label: "Save", role: "button", near: nil), "click the Save button")
        XCTAssertEqual(LocalClickPrompt.spokenCommand(label: "Save button", role: "AXButton", near: nil), "click Save button")
        XCTAssertEqual(
            LocalClickPrompt.spokenCommand(label: "info", role: "button", near: "Documents"),
            "click the info button next to Documents"
        )
    }

    // MARK: - List

    func testListIsInReadingOrderWithThreeDigitNumbers() {
        let items = LocalClickList.build(from: [
            node(7, "AXButton", "Open", x: 200, y: 10),
            node(3, "AXButton", "New", x: 10, y: 12),
            node(9, "AXTextField", "", x: 10, y: 60, value: "Search"),
            node(4, "AXDockItem", "Firefox", x: 300, y: 900)
        ])
        XCTAssertEqual(items.map(\.line), ["001 button New", "002 button Open", "003 field Search", "004 app Firefox"])
        XCTAssertEqual(items.map(\.nodeID), [3, 7, 9, 4])
    }

    func testListSkipsUnlabelledNonControlsAndZeroSize() {
        let items = LocalClickList.build(from: [
            node(1, "AXGroup", "", x: 0, y: 0),
            node(2, "AXButton", "", x: 10, y: 10),
            node(3, "AXButton", "Hidden", x: 10, y: 20, w: 0, h: 0),
            node(4, "AXStaticText", "Hello", x: 10, y: 30)
        ])
        XCTAssertEqual(items.map(\.line), ["001 button", "002 text Hello"])
    }

    func testListKeepsRequiredElementsBeyondTheCap() {
        var elements: [AXNodeSnapshot] = []
        for i in 0..<20 {
            elements.append(node(i, "AXButton", "Button \(i)", x: 10, y: i * 30))
        }
        let items = LocalClickList.build(from: elements, mustInclude: [19], maxItems: 5)
        XCTAssertEqual(items.count, 5)
        XCTAssertTrue(items.contains { $0.nodeID == 19 })
        XCTAssertEqual(items.last?.line, "005 button Button 19")
    }

    func testRoleWords() {
        XCTAssertEqual(LocalClickList.roleWord(for: "AXButton"), "button")
        XCTAssertEqual(LocalClickList.roleWord(for: "AXSearchField"), "field")
        XCTAssertEqual(LocalClickList.roleWord(for: "AXCheckBox"), "checkbox")
        XCTAssertEqual(LocalClickList.roleWord(for: "AXRadioButton"), "radio button")
        XCTAssertEqual(LocalClickList.roleWord(for: "AXMenuItem"), "menu item")
        XCTAssertEqual(LocalClickList.roleWord(for: "AXSomethingNew"), "item")
    }

    // MARK: - Parsing

    func testParsesListAnswers() {
        XCTAssertEqual(LocalClickParser.parse("click 004"), LocalClickParsed(answer: .item(.click, number: 4), hasMoreSteps: false))
        XCTAssertEqual(LocalClickParser.parse(" double 012 \n"), LocalClickParsed(answer: .item(.double, number: 12), hasMoreSteps: false))
        XCTAssertEqual(LocalClickParser.parse("right 003"), LocalClickParsed(answer: .item(.right, number: 3), hasMoreSteps: false))
        XCTAssertEqual(LocalClickParser.parse("look")?.answer, .look)
        XCTAssertEqual(LocalClickParser.parse("wait")?.answer, .wait)
        XCTAssertEqual(LocalClickParser.parse("key save")?.answer, .other("key save"))
        XCTAssertEqual(LocalClickParser.parse("type hello world")?.answer, .other("type hello world"))
        XCTAssertEqual(LocalClickParser.parse("click 002\nnext type the file name"), LocalClickParsed(answer: .item(.click, number: 2), hasMoreSteps: true))
    }

    func testParsesScreenshotAnswers() {
        XCTAssertEqual(LocalClickParser.parse("click 412 087")?.answer, .point(.click, x: 412, y: 87))
        XCTAssertEqual(LocalClickParser.parse("click 000 999")?.answer, .point(.click, x: 0, y: 999))
        XCTAssertEqual(LocalClickParser.parse("double 500 500")?.answer, .point(.double, x: 500, y: 500))
    }

    func testRejectsGarbage() {
        for garbage in ["", "   ", "hello", "click", "click 12", "click 0002", "click abc", "click 412 87",
                        "click 412 087 100", "<think>", "{\"click\": 4}", "Click the save button", "click 000",
                        "look here", String(repeating: "x", count: 300)] {
            XCTAssertNil(LocalClickParser.parse(garbage), "should reject \(garbage.prefix(30))")
        }
    }

    // MARK: - Confidence

    private func coordToken(_ value: Int, spreadEvery step: Int, count: Int = 20) -> LocalClickToken {
        // A peaked distribution: weights fall off with distance from `value`.
        var alts: [LocalClickToken.Alternative] = []
        for i in 0..<count {
            let offset = (i % 2 == 0 ? 1 : -1) * ((i + 1) / 2) * step
            alts.append(.init(text: String(format: "%03d", value + offset), prob: 0.05 / Double(1 + i / 4)))
        }
        return LocalClickToken(text: String(format: "%03d", value), prob: alts[0].prob, alternatives: alts)
    }

    func testAnswerProbabilityIsTheProduct() {
        let tokens = [
            LocalClickToken(text: "click", prob: 0.99),
            LocalClickToken(text: " ", prob: 1.0),
            LocalClickToken(text: "004", prob: 0.9),
            LocalClickToken(text: "", prob: 1.0)
        ]
        XCTAssertEqual(LocalClickConfidence.answerProbability(tokens), 0.891, accuracy: 1e-9)
        XCTAssertEqual(LocalClickConfidence.answerProbability([]), 0)
    }

    func testCoordinateSpreadSeparatesSharpFromGuessing() {
        let sharp = LocalClickConfidence.coordinateSpread(coordToken(810, spreadEvery: 1))!
        let broad = LocalClickConfidence.coordinateSpread(coordToken(500, spreadEvery: 8))!
        XCTAssertLessThan(sharp, 8)
        XCTAssertGreaterThan(broad, 25)
        XCTAssertGreaterThan(LocalClickConfidence.spreadConfidence(sharp, scale: 10), 0.6)
        XCTAssertLessThan(LocalClickConfidence.spreadConfidence(broad, scale: 10), 0.2)
        XCTAssertEqual(LocalClickConfidence.spreadConfidence(10, scale: 10), 0.5, accuracy: 1e-9)
        XCTAssertNil(LocalClickConfidence.coordinateSpread(LocalClickToken(text: "click", prob: 1)))
    }

    func testPointConfidenceUsesTheWeakestPart() {
        let verb = LocalClickToken(text: "click", prob: 0.999)
        let space = LocalClickToken(text: " ", prob: 1)
        let end = LocalClickToken(text: "", prob: 1)
        let sure = [verb, space, coordToken(810, spreadEvery: 1), space, coordToken(332, spreadEvery: 1), end]
        let unsure = [verb, space, coordToken(810, spreadEvery: 1), space, coordToken(332, spreadEvery: 8), end]
        let sureConf = LocalClickConfidence.pointConfidence(sure, spreadScale: LocalClickPolicy.firstLookSpreadScale)
        let unsureConf = LocalClickConfidence.pointConfidence(unsure, spreadScale: LocalClickPolicy.firstLookSpreadScale)
        XCTAssertGreaterThanOrEqual(sureConf, LocalClickPolicy.screenshotMinConfidence)
        XCTAssertLessThan(unsureConf, LocalClickPolicy.screenshotMinConfidence)
        // Coordinates split into several tokens: fall back to the (low) answer probability.
        let split = [verb, LocalClickToken(text: "8", prob: 0.3), LocalClickToken(text: "10", prob: 0.2)]
        XCTAssertEqual(LocalClickConfidence.pointConfidence(split, spreadScale: 10), 0.999 * 0.3 * 0.2, accuracy: 1e-9)
    }

    // MARK: - Grid mapping

    func testGridMapsToTheMainDisplay() {
        let display = CGRect(x: 0, y: 0, width: 1512, height: 982)
        let p = LocalClickGrid.point(x: 500, y: 500, in: display)
        XCTAssertEqual(p.x, 756.756, accuracy: 0.01)
        XCTAssertEqual(p.y, 491.491, accuracy: 0.01)
        let corner = LocalClickGrid.point(x: 999, y: 0, in: display)
        XCTAssertLessThan(corner.x, display.maxX)
        XCTAssertGreaterThan(corner.y, display.minY)
        // Out-of-range values are clamped onto the grid.
        XCTAssertEqual(LocalClickGrid.point(x: 1500, y: -3, in: display), LocalClickGrid.point(x: 999, y: 0, in: display))
    }

    func testGridMapsToASecondDisplayLeftOfAndAboveTheMainOne() {
        let left = CGRect(x: -1920, y: -200, width: 1920, height: 1080)
        let p = LocalClickGrid.point(x: 250, y: 750, in: left)
        XCTAssertEqual(p.x, -1920 + 250.5 / 1000 * 1920, accuracy: 0.01)
        XCTAssertEqual(p.y, -200 + 750.5 / 1000 * 1080, accuracy: 0.01)
        XCTAssertTrue(left.contains(p))
    }

    func testCloseUpOnARetinaDisplayMapsBackToGlobalPoints() {
        // A 1512 x 982 point display captured at 2x (3024 x 1964 pixels), placed right of the main display.
        let display = CGRect(x: 1440, y: 0, width: 1512, height: 982)
        let imageSize = CGSize(width: 3024, height: 1964)
        let first = LocalClickGrid.point(x: 653, y: 351, in: display)
        let close = LocalClickGrid.closeUpRect(around: first, display: display, fraction: 1.0 / 3.0)
        XCTAssertEqual(close.width, 504)
        XCTAssertEqual(close.height, 327)
        XCTAssertTrue(display.contains(close))
        let pixels = LocalClickGrid.pixelRect(forLogical: close, display: display, imagePixelSize: imageSize)
        XCTAssertEqual(pixels.width, 1008)
        XCTAssertEqual(pixels.height, 654)
        XCTAssertEqual(pixels.minX, (close.minX - display.minX) * 2, accuracy: 1)
        // The close-up's grid maps into its own rect, independent of pixel density.
        let refined = LocalClickGrid.point(x: 500, y: 500, in: close)
        XCTAssertEqual(refined.x, close.midX, accuracy: 0.6)
        XCTAssertEqual(refined.y, close.midY, accuracy: 0.6)
        XCTAssertGreaterThan(refined.x, 1440)
    }

    func testCloseUpStaysInsideTheDisplayAtTheEdges() {
        let display = CGRect(x: 0, y: 0, width: 1512, height: 982)
        let topLeft = LocalClickGrid.closeUpRect(around: CGPoint(x: 3, y: 2), display: display, fraction: 1.0 / 3.0)
        XCTAssertEqual(topLeft.origin, .zero)
        let bottomRight = LocalClickGrid.closeUpRect(around: CGPoint(x: 1510, y: 980), display: display, fraction: 1.0 / 3.0)
        XCTAssertEqual(bottomRight.maxX, display.maxX, accuracy: 0.001)
        XCTAssertEqual(bottomRight.maxY, display.maxY, accuracy: 0.001)
    }

    func testFittedSizeOnlyScalesDown() {
        let big = LocalClickGrid.fittedSize(CGSize(width: 3024, height: 1964), maxPixels: 600_000)
        XCTAssertLessThanOrEqual(big.width * big.height, 600_000)
        XCTAssertEqual(big.width / big.height, 3024.0 / 1964.0, accuracy: 0.01)
        XCTAssertEqual(LocalClickGrid.fittedSize(CGSize(width: 300, height: 200), maxPixels: 600_000), CGSize(width: 300, height: 200))
    }

    // MARK: - Snapping

    func testSnapCentresOnALiveButton() {
        let r = LocalClickSnap.snap(
            point: CGPoint(x: 103, y: 52),
            liveRole: "AXButton",
            liveFrame: CGRect(x: 90, y: 40, width: 40, height: 20),
            elements: []
        )
        XCTAssertEqual(r.point, CGPoint(x: 110, y: 50))
    }

    func testSnapKeepsThePointOnSlidersAndBigRows() {
        let slider = LocalClickSnap.snap(point: CGPoint(x: 30, y: 10), liveRole: "AXSlider", liveFrame: CGRect(x: 0, y: 0, width: 200, height: 20), elements: [])
        XCTAssertEqual(slider.point, CGPoint(x: 30, y: 10))
        let row = LocalClickSnap.snap(point: CGPoint(x: 700, y: 210), liveRole: "AXRow", liveFrame: CGRect(x: 0, y: 200, width: 900, height: 24), elements: [])
        XCTAssertEqual(row.point, CGPoint(x: 700, y: 210))
    }

    func testSnapUsesTheSmallestCachedControlThenNearMisses() {
        let elements = [
            node(1, "AXButton", "Big", x: 0, y: 0, w: 300, h: 100),
            node(2, "AXButton", "i", x: 200, y: 40, w: 20, h: 20)
        ]
        let inside = LocalClickSnap.snap(point: CGPoint(x: 205, y: 45), liveRole: nil, liveFrame: nil, elements: elements)
        XCTAssertEqual(inside.point, CGPoint(x: 210, y: 50))
        let near = LocalClickSnap.snap(point: CGPoint(x: 226, y: 50), liveRole: nil, liveFrame: nil, elements: [elements[1]])
        XCTAssertLessThanOrEqual(near.point.x, 220)
        let far = LocalClickSnap.snap(point: CGPoint(x: 600, y: 600), liveRole: nil, liveFrame: nil, elements: elements)
        XCTAssertEqual(far.point, CGPoint(x: 600, y: 600))
        XCTAssertNil(far.rect)
    }

    // MARK: - Gates

    private let items = [
        LocalClickListItem(number: 1, nodeID: 10, line: "001 button Save"),
        LocalClickListItem(number: 2, nodeID: 11, line: "002 button Save")
    ]

    func testListDecisionAcceptsASureSingleClick() {
        let parsed = LocalClickParser.parse("click 002")
        XCTAssertEqual(
            LocalClickPolicy.decideList(parsed: parsed, confidence: 0.97, items: items, allowedNodeIDs: nil, minConfidence: 0.85),
            .accept(nodeID: 11)
        )
    }

    func testListDecisionFallsBackOnLowConfidenceAndOddAnswers() {
        func decide(_ text: String, _ conf: Double, allowed: Set<Int>? = nil) -> LocalClickPolicy.ListDecision {
            LocalClickPolicy.decideList(parsed: LocalClickParser.parse(text), confidence: conf, items: items, allowedNodeIDs: allowed, minConfidence: 0.85)
        }
        guard case .reject = decide("click 002", 0.5) else { return XCTFail("low confidence must fall back") }
        guard case .reject = decide("click 009", 0.99) else { return XCTFail("unknown number must fall back") }
        guard case .reject = decide("click 002", 0.99, allowed: [10]) else { return XCTFail("outside the candidates must fall back") }
        guard case .reject = decide("double 001", 0.99) else { return XCTFail("only plain clicks") }
        guard case .reject = decide("click 001\nnext type hello", 0.99) else { return XCTFail("more than one step") }
        guard case .reject = decide("click 412 087", 0.99) else { return XCTFail("point in list mode") }
        guard case .reject = decide("key save", 0.99) else { return XCTFail("not a click") }
        guard case .reject = decide("wait", 0.99) else { return XCTFail("wait") }
        guard case .reject = decide("##garbage##", 0.99) else { return XCTFail("garbage") }
        XCTAssertEqual(decide("look", 0.99), .look)
    }

    func testLabelAgreementAtTheClickedPoint() {
        XCTAssertEqual(LocalClickPolicy.labelAgreement(target: "Store in iCloud", hitTitle: "Store in iCloud…", hitRole: "AXButton"), .agrees)
        XCTAssertEqual(LocalClickPolicy.labelAgreement(target: "the Starred button", hitTitle: "Star", hitRole: "AXButton"), .agrees)
        XCTAssertEqual(LocalClickPolicy.labelAgreement(target: "v0.5.11 release", hitTitle: "v0.5.11 Latest", hitRole: "AXLink"), .agrees)
        XCTAssertEqual(LocalClickPolicy.labelAgreement(target: "Delete Account button", hitTitle: "Save", hitRole: "AXButton"), .contradicts)
        // Text inputs and containers, or nothing to compare: no verdict.
        XCTAssertEqual(LocalClickPolicy.labelAgreement(target: "search field", hitTitle: "my query", hitRole: "AXTextField"), .unknown)
        XCTAssertEqual(LocalClickPolicy.labelAgreement(target: "gear", hitTitle: "System Settings", hitRole: "AXWindow"), .unknown)
        XCTAssertEqual(LocalClickPolicy.labelAgreement(target: "info", hitTitle: "", hitRole: "AXButton"), .unknown)
        XCTAssertEqual(LocalClickPolicy.labelAgreement(target: "the button", hitTitle: "OK", hitRole: "AXButton"), .unknown)
        XCTAssertEqual(LocalClickPolicy.labelAgreement(target: "Save", hitTitle: nil, hitRole: nil), .unknown)
    }

    func testScreenshotGate() {
        func gate(_ first: Double, _ close: Double, _ title: String?, _ role: String? = "AXButton", target: String = "Store in iCloud") -> Bool {
            LocalClickPolicy.decideScreenshot(firstConfidence: first, closeUpConfidence: close, target: target, hitTitle: title, hitRole: role).accept
        }
        // A blurry first look is fine when the element under the point has the asked-for name.
        XCTAssertTrue(gate(0.07, 0.86, "Store in iCloud…"))
        // ... but not when it has another name, however sharp the answer.
        XCTAssertFalse(gate(0.9, 0.9, "Save", target: "Delete Account"))
        // No name to check: both looks must be sharp.
        XCTAssertTrue(gate(0.61, 0.84, nil, nil, target: "info"))
        XCTAssertFalse(gate(0.2, 0.9, "", target: "info"))
        // An unsure close-up always falls back.
        XCTAssertFalse(gate(0.9, 0.3, "Store in iCloud…"))
    }

    func testSimpleSingleActionCommands() {
        for ok in ["click Save", "click on the Save button", "open the Downloads folder", "select Wi-Fi", "tap Continue",
                   "turn on Bluetooth", "Press the blue Submit button."] {
            XCTAssertTrue(LocalClickPolicy.isSimpleSingleAction(ok), ok)
        }
        for no in ["click this", "open it", "click", "what is on screen", "can you click save", "click save and close",
                   "open mail then reply to Sam", "save the file", "click save, then quit",
                   "open the third folder from the top on the left side please now", "is this the save button?"] {
            XCTAssertFalse(LocalClickPolicy.isSimpleSingleAction(no), no)
        }
    }

    func testMemoryGate() {
        XCTAssertTrue(LocalClickMemory.allowsStart(pressureLevel: 1, availablePercent: 45))
        XCTAssertTrue(LocalClickMemory.allowsStart(pressureLevel: nil, availablePercent: nil))
        XCTAssertFalse(LocalClickMemory.allowsStart(pressureLevel: 2, availablePercent: 45))
        XCTAssertFalse(LocalClickMemory.allowsStart(pressureLevel: 4, availablePercent: 45))
        XCTAssertFalse(LocalClickMemory.allowsStart(pressureLevel: 1, availablePercent: 8))
    }

    func testBuiltAppUsesOnlyTheBundledServer() {
        let app = URL(fileURLWithPath: "/Applications/Benson.app")
        let none: (String) -> Bool = { _ in false }
        let homebrewOnly: (String) -> Bool = { $0 == "/opt/homebrew/bin/llama-server" }
        let bundled: (String) -> Bool = { $0.hasSuffix("Benson.app/Contents/Helpers/llama-server") || $0.hasPrefix("/opt/homebrew") }
        XCTAssertNil(LocalClickServer.serverBinaryURL(bundleURL: app, environment: [:], isExecutable: none))
        XCTAssertNil(LocalClickServer.serverBinaryURL(bundleURL: app, environment: ["BENSON_LLAMA_SERVER": "/opt/homebrew/bin/llama-server"], isExecutable: homebrewOnly))
        XCTAssertEqual(
            LocalClickServer.serverBinaryURL(bundleURL: app, environment: [:], isExecutable: bundled)?.path,
            "/Applications/Benson.app/Contents/Helpers/llama-server"
        )
        // Outside an app bundle (swift run, tests), a Homebrew build is a dev-only fallback.
        let dev = URL(fileURLWithPath: "/tmp/build/debug")
        XCTAssertEqual(LocalClickServer.serverBinaryURL(bundleURL: dev, environment: [:], isExecutable: homebrewOnly)?.path, "/opt/homebrew/bin/llama-server")
    }

    func testServerArgumentsBindLoopbackOnly() {
        let args = LocalClickServer.serverArguments(weights: "/m.gguf", projector: "/p.gguf", port: 41234, apiKeyFile: "/k")
        let host = args.firstIndex(of: "--host").map { args[$0 + 1] }
        XCTAssertEqual(host, "127.0.0.1")
        XCTAssertEqual(args.firstIndex(of: "--port").map { args[$0 + 1] }, "41234")
        for flag in ["--no-webui", "--no-slots", "--offline", "--api-key-file", "--cache-ram", "--image-max-tokens"] {
            XCTAssertTrue(args.contains(flag), flag)
        }
        XCTAssertFalse(args.contains("0.0.0.0"))
    }

    // MARK: - Server responses

    func testParsesCurrentCompletionFormat() throws {
        let json = """
        {"content":"click 004","timings":{"prompt_n":53},"completion_probabilities":[
          {"id":1,"token":"click","logprob":-0.0001,"top_logprobs":[{"token":"click","logprob":-0.0001},{"token":"look","logprob":-9.4}]},
          {"id":2,"token":" ","logprob":0.0,"top_logprobs":[{"token":" ","logprob":0.0}]},
          {"id":3,"token":"004","logprob":-0.00001,"top_logprobs":[{"token":"004","logprob":-0.00001},{"token":"003","logprob":-12.3}]},
          {"id":4,"token":"","logprob":0.0,"top_logprobs":[]}
        ]}
        """
        let c = try XCTUnwrap(LlamaServerClient.parseCompletion(Data(json.utf8), elapsedMs: 120))
        XCTAssertEqual(c.text, "click 004")
        XCTAssertEqual(c.tokens.count, 4)
        XCTAssertEqual(c.promptTokens, 53)
        XCTAssertEqual(c.tokens[0].alternatives.count, 2)
        XCTAssertGreaterThan(LocalClickConfidence.answerProbability(c.tokens), 0.99)
    }

    func testParsesOlderCompletionFormat() throws {
        let json = """
        {"content":"wait","completion_probabilities":[{"content":"wait","probs":[{"tok_str":"wait","prob":0.8},{"tok_str":"click","prob":0.15}]}]}
        """
        let c = try XCTUnwrap(LlamaServerClient.parseCompletion(Data(json.utf8), elapsedMs: 1))
        XCTAssertEqual(c.tokens.first?.prob ?? 0, 0.8, accuracy: 1e-9)
        XCTAssertNil(LlamaServerClient.parseCompletion(Data("not json".utf8), elapsedMs: 1))
        XCTAssertNil(LlamaServerClient.parseCompletion(Data("{\"error\":{}}".utf8), elapsedMs: 1))
    }

    func testCompletionBodyIsGreedyWithProbabilities() {
        let body = LlamaServerClient.completionBody(prompt: "p", images: [Data([1, 2, 3])], nPredict: 12, nProbs: 20)
        XCTAssertEqual(body["temperature"] as? Int, 0)
        XCTAssertEqual(body["n_probs"] as? Int, 20)
        let prompt = body["prompt"] as? [String: Any]
        XCTAssertEqual(prompt?["prompt_string"] as? String, "p")
        XCTAssertEqual(prompt?["multimodal_data"] as? [String], [Data([1, 2, 3]).base64EncodedString()])
        XCTAssertEqual(LlamaServerClient.completionBody(prompt: "p", images: [], nPredict: 1, nProbs: 1)["prompt"] as? String, "p")
    }

    func testMediaMarkerFromProps() {
        XCTAssertEqual(LlamaServerClient.parseMediaMarker(Data(#"{"media_marker":"<__media_abc__>"}"#.utf8)), "<__media_abc__>")
        XCTAssertNil(LlamaServerClient.parseMediaMarker(Data(#"{"total_slots":1}"#.utf8)))
    }

    // MARK: - Fallback through the layer (stubbed server)

    private func stubbedClient(_ responses: [StubLlamaProtocol.Reply]) -> (LlamaServerClient, LlamaServerClient.Endpoint) {
        StubLlamaProtocol.queue.withLock { $0 = responses }
        let cfg = URLSessionConfiguration.ephemeral
        cfg.protocolClasses = [StubLlamaProtocol.self]
        let ep = LlamaServerClient.Endpoint(port: 1, apiKey: "k", mediaMarker: "<__media_t__>")
        return (LlamaServerClient(endpoint: ep, configuration: cfg), ep)
    }

    private static func completionJSON(_ content: String, tokenProb: Double) -> Data {
        let lp = log(tokenProb)
        let obj: [String: Any] = [
            "content": content,
            "completion_probabilities": content.split(separator: " ").map { tok -> [String: Any] in
                ["token": String(tok), "logprob": lp, "top_logprobs": [["token": String(tok), "logprob": lp]]]
            }
        ]
        return try! JSONSerialization.data(withJSONObject: obj)
    }

    func testListFallsBackOnGarbageLowConfidenceAndServerErrors() async {
        let list = [LocalClickListItem(number: 1, nodeID: 5, line: "001 button Save")]
        let cases: [(StubLlamaProtocol.Reply, String)] = [
            (.init(status: 200, body: Self.completionJSON("I think you want Save", tokenProb: 0.9)), "garbage"),
            (.init(status: 200, body: Self.completionJSON("click 001", tokenProb: 0.5)), "low confidence"),
            (.init(status: 500, body: Data()), "server error"),
            (.init(status: 200, body: Data("{oops".utf8)), "bad json")
        ]
        for (reply, label) in cases {
            let (client, ep) = stubbedClient([reply])
            let r = await LocalClickLayer.runList(command: "click Save", items: list, endpoint: ep, allowedNodeIDs: nil, minConfidence: 0.8, client: client)
            guard case .reject = r.decision else { return XCTFail("\(label) must fall back, got \(r.decision)") }
        }
        let (client, ep) = stubbedClient([.init(status: 200, body: Self.completionJSON("click 001", tokenProb: 0.999))])
        let ok = await LocalClickLayer.runList(command: "click Save", items: list, endpoint: ep, allowedNodeIDs: nil, minConfidence: 0.8, client: client)
        XCTAssertEqual(ok.decision, .accept(nodeID: 5))
    }

    func testScreenshotFallsBackWhenTheAnswerIsNotAClick() async throws {
        let image = try XCTUnwrap(Self.solidImage(width: 400, height: 260))
        let frame = CGRect(x: 0, y: 0, width: 200, height: 130)
        for body in [Self.completionJSON("wait", tokenProb: 0.99), Data("{}".utf8), Self.completionJSON("click 12", tokenProb: 0.99)] {
            let (client, ep) = stubbedClient([.init(status: 200, body: body)])
            let r = await LocalClickLayer.runScreenshot(command: "click Save", image: image, displayFrame: frame, endpoint: ep, client: client)
            XCTAssertNil(r.point)
            XCTAssertEqual(r.confidence, 0)
        }
        // A first look that is fine but a close-up that is not: no point.
        let (client, ep) = stubbedClient([
            .init(status: 200, body: Self.completionJSON("click 500 500", tokenProb: 0.99)),
            .init(status: 200, body: Self.completionJSON("look", tokenProb: 0.99))
        ])
        let r = await LocalClickLayer.runScreenshot(command: "click Save", image: image, displayFrame: frame, endpoint: ep, client: client)
        XCTAssertNil(r.point)
        XCTAssertNotNil(r.firstPoint)
    }

    func testScreenshotMapsBothPassesToGlobalPoints() async throws {
        let image = try XCTUnwrap(Self.solidImage(width: 600, height: 400))
        let frame = CGRect(x: -300, y: 50, width: 300, height: 200)
        let (client, ep) = stubbedClient([
            .init(status: 200, body: Self.completionJSON("click 500 500", tokenProb: 0.99)),
            .init(status: 200, body: Self.completionJSON("click 500 500", tokenProb: 0.99))
        ])
        let r = await LocalClickLayer.runScreenshot(command: "click Save", image: image, displayFrame: frame, endpoint: ep, client: client)
        let p = try XCTUnwrap(r.point)
        XCTAssertEqual(p.x, frame.midX, accuracy: 1)
        XCTAssertEqual(p.y, frame.midY, accuracy: 1)
    }

    private static func solidImage(width: Int, height: Int) -> CGImage? {
        guard let ctx = CGContext(data: nil, width: width, height: height, bitsPerComponent: 8, bytesPerRow: 0,
                                  space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue) else { return nil }
        ctx.setFillColor(CGColor(red: 0.9, green: 0.9, blue: 0.9, alpha: 1))
        ctx.fill(CGRect(x: 0, y: 0, width: width, height: height))
        return ctx.makeImage()
    }

    // MARK: - Files and logs

    func testTreeAPIParsing() {
        let json = """
        [{"type":"file","path":"README.md","size":10},
         {"type":"file","path":"Swooplet-Omni-2B.Q4_K_M.gguf","size":1099635040,"lfs":{"oid":"87e863020ea6678a1ad8ff6458591e38930f008ce353d1fdbed2e1b8b9c2e05b","size":1099635040}},
         {"type":"file","path":"bad","lfs":{"oid":"zz","size":1}}]
        """
        let map = LocalClickModelInfo.parseTreeAPI(Data(json.utf8))
        XCTAssertEqual(map.count, 1)
        XCTAssertEqual(map["Swooplet-Omni-2B.Q4_K_M.gguf"]?.sha256, LocalClickModelInfo.weights.sha256)
        XCTAssertEqual(map["Swooplet-Omni-2B.Q4_K_M.gguf"]?.size, LocalClickModelInfo.weights.size)
    }

    func testGitBlobHashMatchesGit() {
        // `printf 'hello\n' | git hash-object --stdin`
        XCTAssertEqual(LocalClickModelFiles.gitBlobSHA1(of: Data("hello\n".utf8)), "ce013625030ba8dba906f756967f9e9ca394464a")
    }

    func testModelFilesLiveInBensonApplicationSupport() {
        let dir = LocalClickModelFiles.directory().path
        XCTAssertTrue(dir.contains("Application Support/Benson/Models/Swooplet-Omni-2B/"))
        XCTAssertTrue(dir.hasSuffix(LocalClickModelInfo.revision))
    }

    func testClickPathLogLinesAndSummary() {
        let log = ClickPathLog()
        log.record(ClickPathRecord(op: "press", path: .localScreenshot, ms: 2100, localConfidence: 0.62, localNote: "centred on button", target: "Save"))
        log.record(ClickPathRecord(op: "press", path: .accessibility, ms: 40, target: "sk-ant-api03-ABCDEFGHIJKLMNOPQRSTUVWXYZ012345"))
        let recent = log.recent()
        XCTAssertEqual(recent.count, 2)
        XCTAssertEqual(ClickPathLog.line(recent[0]), "press local-screenshot 2.1 s, conf 0.62, centred on button \"Save\"")
        XCTAssertFalse(recent[1].target?.contains("ABCDEFGHIJ") ?? true, "secrets are redacted")
        XCTAssertEqual(ClickPathLog.summary(recent), [
            "accessibility: 1 click, median 40 ms",
            "local-screenshot: 1 click, median 2100 ms"
        ])
    }

    func testTiedCandidatesAreTheElementsSharingTheBestScore() {
        let elements = [
            node(1, "AXButton", "Save", x: 10, y: 10),
            node(2, "AXButton", "Save", x: 10, y: 300),
            node(3, "AXButton", "Save as", x: 10, y: 600)
        ]
        XCTAssertEqual(TargetResolver.tiedCandidateIDs(label: "Save", in: elements), [1, 2])
        XCTAssertEqual(TargetResolver.bestMatch(label: "Save", in: elements)?.ties, 1)
        XCTAssertEqual(TargetResolver.rankedMatches(label: "Save", in: elements).map { $0.node.id }, [1, 2, 3])
    }
}

/// Answers `/completion` requests from a queue of canned replies.
final class StubLlamaProtocol: URLProtocol, @unchecked Sendable {
    struct Reply: Sendable {
        let status: Int
        let body: Data
    }

    static let queue = StubReplyQueue()

    override class func canInit(with request: URLRequest) -> Bool { true }
    override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }

    override func startLoading() {
        let reply = Self.queue.withLock { q -> Reply in q.isEmpty ? Reply(status: 503, body: Data()) : q.removeFirst() }
        let resp = HTTPURLResponse(url: request.url!, statusCode: reply.status, httpVersion: "HTTP/1.1", headerFields: ["Content-Type": "application/json"])!
        client?.urlProtocol(self, didReceive: resp, cacheStoragePolicy: .notAllowed)
        client?.urlProtocol(self, didLoad: reply.body)
        client?.urlProtocolDidFinishLoading(self)
    }

    override func stopLoading() {}
}

/// A small lock around the stub's reply queue.
final class StubReplyQueue: @unchecked Sendable {
    private let lock = NSLock()
    private var replies: [StubLlamaProtocol.Reply] = []

    func withLock<T>(_ body: (inout [StubLlamaProtocol.Reply]) -> T) -> T {
        lock.lock()
        defer { lock.unlock() }
        return body(&replies)
    }
}
