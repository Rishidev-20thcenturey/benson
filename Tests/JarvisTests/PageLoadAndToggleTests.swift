import CoreGraphics
import Foundation
import XCTest
@testable import JarvisCore

/// Waiting for pages after a navigation, going straight to search results, toggles that already show the
/// requested state, and the local click model's speed and experiment rules.
final class PageLoadAndToggleTests: XCTestCase {

    // MARK: - Page load

    func testLoadStateFromTheBrowser() {
        XCTAssertEqual(PageLoadPolicy.isLoaded(loaded: true, progress: nil), true)
        XCTAssertEqual(PageLoadPolicy.isLoaded(loaded: nil, progress: 1.0), true)
        XCTAssertEqual(PageLoadPolicy.isLoaded(loaded: false, progress: 0.4), false)
        XCTAssertEqual(PageLoadPolicy.isLoaded(loaded: nil, progress: 0.6), false)
        XCTAssertNil(PageLoadPolicy.isLoaded(loaded: nil, progress: nil))
    }

    func testBlankScreenshotsAreRecognised() {
        // The owner's blank YouTube page: 21 KB at 1024 x 665.
        XCTAssertTrue(PageLoadPolicy.looksBlank(jpegBytes: 21 * 1024, width: 1024, height: 665))
        // Real pages in the same log: 66 KB and more.
        XCTAssertFalse(PageLoadPolicy.looksBlank(jpegBytes: 66 * 1024, width: 1024, height: 665))
        XCTAssertFalse(PageLoadPolicy.looksBlank(jpegBytes: 154 * 1024, width: 1024, height: 665))
        XCTAssertFalse(PageLoadPolicy.looksBlank(jpegBytes: 0, width: 1024, height: 665))
    }

    // MARK: - Search results URL

    func testOpenSiteAndSearchGoesToTheResultsURL() throws {
        let s = try XCTUnwrap(PageLoadPolicy.siteSearch(in: "Open YouTube and search for the best lo-fi music and press play."))
        XCTAssertEqual(s.site, "YouTube")
        XCTAssertEqual(s.query, "best lo-fi music")
        XCTAssertEqual(s.url.absoluteString, "https://www.youtube.com/results?search_query=best%20lo-fi%20music")
    }

    func testOtherPhrasingsOfSiteSearch() throws {
        XCTAssertEqual(PageLoadPolicy.siteSearch(in: "search YouTube for cats and play the first one")?.query, "cats")
        XCTAssertEqual(PageLoadPolicy.siteSearch(in: "go to GitHub and look up llama.cpp")?.url.host, "github.com")
        XCTAssertEqual(PageLoadPolicy.siteSearch(in: "search for rain sounds on YouTube then play it")?.query, "rain sounds")
        XCTAssertEqual(PageLoadPolicy.siteSearch(in: "on Amazon search for usb c cable")?.site, "Amazon")
        // Queries with & or # are encoded, not split.
        let tricky = try XCTUnwrap(PageLoadPolicy.siteSearch(in: "open google and search for tom & jerry #1"))
        XCTAssertTrue(tricky.url.absoluteString.contains("tom%20%26%20jerry%20%231"))
    }

    func testNotASiteSearch() {
        XCTAssertNil(PageLoadPolicy.siteSearch(in: "open YouTube and play lo-fi music"))
        XCTAssertNil(PageLoadPolicy.siteSearch(in: "search my files for invoices"))
        XCTAssertNil(PageLoadPolicy.siteSearch(in: "open YouTube"))
        XCTAssertNil(PageLoadPolicy.siteSearch(in: "open Notes and search for milk"))
    }

    // MARK: - Toggles

    func testRequestsAreRead() {
        XCTAssertEqual(ToggleStatePolicy.intents(in: "and press play").first?.desired, .playing)
        XCTAssertEqual(ToggleStatePolicy.intents(in: "Switch Bluetooth on.").first?.desired, .on)
        XCTAssertEqual(ToggleStatePolicy.intents(in: "Switch Bluetooth on.").first?.subject, ["bluetooth"])
        XCTAssertEqual(ToggleStatePolicy.intents(in: "turn off wi-fi").first?.desired, .off)
        XCTAssertEqual(ToggleStatePolicy.intents(in: "unmute the video").first?.desired, .unmuted)
        XCTAssertTrue(ToggleStatePolicy.intents(in: "open my playlist on the display").isEmpty)
    }

    func testLatestRequestWinsAndVagueOnesKeepTheSubject() {
        let conversation = "Switch Bluetooth on.\nSwitch it off."
        let intent = ToggleStatePolicy.currentIntent(from: conversation)
        XCTAssertEqual(intent?.desired, .off)
        XCTAssertEqual(intent?.subject, ["bluetooth"])
        XCTAssertNil(ToggleStatePolicy.currentIntent(from: "pause it, then play the next one"))
        XCTAssertNil(ToggleStatePolicy.currentIntent(from: "open the downloads folder"))
    }

    func testPlayWhenTheButtonSaysPauseIsAlreadyDone() {
        let intent = ToggleStatePolicy.currentIntent(from: "Open YouTube and search for the best lo-fi music and press play.")
        XCTAssertNotNil(ToggleStatePolicy.alreadyDone(intent: intent, title: "Pause (k)", value: nil, role: "AXButton"))
        XCTAssertNil(ToggleStatePolicy.alreadyDone(intent: intent, title: "Play (k)", value: nil, role: "AXButton"))
        XCTAssertNil(ToggleStatePolicy.alreadyDone(intent: intent, title: "Next (SHIFT+n)", value: nil, role: "AXButton"))
        let pause = ToggleStatePolicy.currentIntent(from: "pause the music")
        XCTAssertNotNil(ToggleStatePolicy.alreadyDone(intent: pause, title: "Play", value: nil, role: "AXButton"))
        XCTAssertNil(ToggleStatePolicy.alreadyDone(intent: pause, title: "Pause", value: nil, role: "AXButton"))
    }

    func testBluetoothSwitchThatIsAlreadyOn() {
        let on = ToggleStatePolicy.currentIntent(from: "Switch Bluetooth on.")
        XCTAssertNotNil(ToggleStatePolicy.alreadyDone(intent: on, title: "Bluetooth", value: "on", role: "AXCheckBox"))
        XCTAssertNil(ToggleStatePolicy.alreadyDone(intent: on, title: "Bluetooth", value: "off", role: "AXCheckBox"))
        // A switch for something else is pressed as normal.
        XCTAssertNil(ToggleStatePolicy.alreadyDone(intent: on, title: "AirDrop", value: "on", role: "AXCheckBox"))
        // "Switch it off" after "switch Bluetooth on": the Bluetooth switch that is already off.
        let off = ToggleStatePolicy.currentIntent(from: "Switch Bluetooth on.\nSwitch it off.")
        XCTAssertNotNil(ToggleStatePolicy.alreadyDone(intent: off, title: "Bluetooth", value: "off", role: "AXSwitch"))
        XCTAssertNil(ToggleStatePolicy.alreadyDone(intent: off, title: "Bluetooth", value: "on", role: "AXSwitch"))
        // No value to read, or not a switch: press as normal.
        XCTAssertNil(ToggleStatePolicy.alreadyDone(intent: on, title: "Bluetooth", value: nil, role: "AXCheckBox"))
        XCTAssertNil(ToggleStatePolicy.alreadyDone(intent: on, title: "Bluetooth", value: "on", role: "AXRow"))
    }

    func testMuteButtons() {
        let unmute = ToggleStatePolicy.currentIntent(from: "unmute it")
        XCTAssertNotNil(ToggleStatePolicy.alreadyDone(intent: unmute, title: "Mute (m)", value: nil, role: "AXButton"))
        let mute = ToggleStatePolicy.currentIntent(from: "mute the video")
        XCTAssertNotNil(ToggleStatePolicy.alreadyDone(intent: mute, title: "Unmute (m)", value: nil, role: "AXButton"))
        XCTAssertNil(ToggleStatePolicy.alreadyDone(intent: mute, title: "Mute (m)", value: nil, role: "AXButton"))
    }

    func testSystemPromptMentionsToggleStateAndStaysShort() {
        XCTAssertTrue(JarvisPrompts.systemPrompt.contains("check its current state"))
        XCTAssertLessThan(JarvisPrompts.systemPrompt.count, 2500)
    }

    // MARK: - Local click model speed and experiment

    func testListIsSkippedWhenNothingRelates() {
        let youtube = ["Search", "Home", "Shorts", "Subscriptions", "You", "Sign in", "Settings"]
        XCTAssertFalse(LocalClickPolicy.listMightContain(target: "Pause (k)", labels: youtube))
        XCTAssertTrue(LocalClickPolicy.listMightContain(target: "Pause (k)", labels: youtube + ["Play (k)"]))
        XCTAssertTrue(LocalClickPolicy.listMightContain(target: "the gear icon", labels: ["Settings"]))
        XCTAssertTrue(LocalClickPolicy.listMightContain(target: "Subscription", labels: youtube))
        XCTAssertTrue(LocalClickPolicy.listMightContain(target: "the button", labels: youtube))
    }

    func testExperimentAgreement() {
        let save = CGRect(x: 500, y: 300, width: 100, height: 30)
        XCTAssertEqual(LocalClickPolicy.agree(normalID: 4, normalPoint: save.center, localID: 4, localPoint: CGPoint(x: 0, y: 0)), true)
        XCTAssertEqual(LocalClickPolicy.agree(normalRect: save, normalPoint: save.center, localPoint: CGPoint(x: 510, y: 310)), true)
        XCTAssertEqual(LocalClickPolicy.agree(normalPoint: CGPoint(x: 100, y: 100), localPoint: CGPoint(x: 105, y: 104)), true)
        XCTAssertEqual(LocalClickPolicy.agree(normalRect: save, normalPoint: save.center, localPoint: CGPoint(x: 300, y: 310)), false)
        XCTAssertNil(LocalClickPolicy.agree(normalPoint: nil, localPoint: CGPoint(x: 1, y: 1)))
    }

    func testExperimentLogLine() {
        var r = ClickPathRecord(op: "press", path: .localList, ms: 420, localConfidence: 0.97, target: "Save")
        r.experiment = true
        r.normalPath = .accessibility
        r.normalMs = 1
        r.localPath = .localList
        r.localMs = 410
        r.agree = true
        r.phases = "list 400 ms"
        XCTAssertEqual(
            ClickPathLog.line(r),
            "press local-list 420 ms, conf 0.97, list 400 ms, normal accessibility 1 ms vs local local-list 410 ms, agree \"Save\""
        )
        let data = try? JSONEncoder().encode(r)
        let back = data.flatMap { try? JSONDecoder().decode(ClickPathRecord.self, from: $0) }
        XCTAssertEqual(back, r)
    }

    func testImageSizesAndListCap() {
        XCTAssertEqual(LocalClickPolicy.firstLookMaxPixels, 600_000)
        XCTAssertEqual(LocalClickPolicy.closeUpMaxPixels, 200_000)
        XCTAssertEqual(LocalClickList.maxItems, 60)
    }
}

private extension CGRect {
    var center: CGPoint { CGPoint(x: midX, y: midY) }
}
