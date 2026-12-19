import Foundation
import XCTest
@testable import JarvisCore

final class ReplyTextRenderCacheTests: XCTestCase {

    private let samples: [String] = [
        "",
        "You're welcome.",
        "Opened **Notes** and made a `todo` list with _three_ items.",
        "Visit [the docs](https://example.com) for ~~old~~ new steps.",
        "Summary\nTwo short lines fit comfortably without scrolling.",
        String(repeating: "This reply is long enough that the card must scroll to show all of it. ", count: 20)
    ]

    @MainActor
    func testCachedValuesMatchAFreshComputation() {
        let cache = ReplyTextRenderCache()
        for text in samples {
            XCTAssertEqual(cache.markdown(text), HUDOverlayController.safeMarkdownAttributedString(from: text))
            XCTAssertEqual(cache.plainText(text), HUDOverlayController.plainTextForMeasurement(text))
            XCTAssertEqual(
                cache.needsScroll(text, maxCardWidth: 350, maxBodyHeight: 280),
                HUDOverlayController.shouldScrollReplyBody(text: text, maxCardWidth: 350, maxBodyHeight: 280),
                "Scroll decision for \(text.prefix(30))"
            )
            // Asking again (the next typewriter tick) returns the same answers.
            XCTAssertEqual(cache.markdown(text), HUDOverlayController.safeMarkdownAttributedString(from: text))
            XCTAssertEqual(
                cache.needsScroll(text, maxCardWidth: 350, maxBodyHeight: 280),
                HUDOverlayController.shouldScrollReplyBody(text: text, maxCardWidth: 350, maxBodyHeight: 280)
            )
        }
    }

    @MainActor
    func testTypewriterTicksOnOneTextParseOnce() {
        let cache = ReplyTextRenderCache()
        let reply = "Opened **Notes** and made a `todo` list."
        // One second of the 10 ms typewriter: 100 renders of the same text.
        for _ in 0..<100 {
            _ = cache.markdown(reply)
            _ = cache.plainText(reply)
            _ = cache.needsScroll(reply, maxCardWidth: 350, maxBodyHeight: 280)
        }
        XCTAssertEqual(cache.markdownParses, 1)
        XCTAssertEqual(cache.plainTextReductions, 1)
        XCTAssertEqual(cache.scrollMeasurements, 1)

        // A streamed delta is new text, so it is computed afresh.
        let longer = reply + " Anything else?"
        _ = cache.markdown(longer)
        _ = cache.needsScroll(longer, maxCardWidth: 350, maxBodyHeight: 280)
        XCTAssertEqual(cache.markdownParses, 2)
        XCTAssertEqual(cache.scrollMeasurements, 2)

        // A different card width is a different question.
        _ = cache.needsScroll(longer, maxCardWidth: 200, maxBodyHeight: 280)
        XCTAssertEqual(cache.scrollMeasurements, 3)
    }

    @MainActor
    func testLinksStayStrippedThroughTheCache() {
        let cache = ReplyTextRenderCache()
        let attr = cache.markdown("Tap [here](https://evil.example) now")
        XCTAssertFalse(attr.runs.contains { $0.link != nil })
        XCTAssertEqual(String(attr.characters), "Tap here now")
    }
}
