import CoreGraphics
import Foundation
import XCTest
@testable import JarvisCore

/// Keyboard and typing commands in the local fast path, the readiness signal, and the pixel-click check log.
final class LocalFastCommandTests: XCTestCase {

    // MARK: - Keyboard commands

    func testSimpleKeyboardCommandsQualify() {
        for ok in ["save the file", "undo that last change", "redo", "copy this", "paste it", "select all",
                   "open a new tab", "close this tab", "go back a page", "go forward", "refresh the page",
                   "zoom in", "cut the selection", "show the find bar"] {
            XCTAssertTrue(LocalFastCommands.mightBeKeyboardCommand(ok), ok)
        }
    }

    func testDestructiveOrUnclearCommandsAreExcluded() {
        for no in ["quit Safari", "delete the file", "close the window", "close window", "send it", "submit the form",
                   "empty the trash", "log out", "sign out", "shut down", "forward this email", "copy the link",
                   "save it as PDF", "save and close", "undo, then save", "can you save?", "erase everything",
                   "move to trash", "clear the history", "print the page"] {
            XCTAssertFalse(LocalFastCommands.mightBeKeyboardCommand(no), no)
        }
        XCTAssertTrue(LocalFastCommands.isExcluded("quit the app"))
        XCTAssertTrue(LocalFastCommands.isExcluded("close the window"))
        XCTAssertFalse(LocalFastCommands.isExcluded("go forward a page"))
    }

    func testShortcutsForTheFrontmostApp() {
        XCTAssertEqual(LocalFastCommands.shortcut(forKeyAnswer: "key save", frontmostApp: "TextEdit"), ["cmd", "s"])
        XCTAssertEqual(LocalFastCommands.shortcut(forKeyAnswer: "key undo", frontmostApp: "Notes"), ["cmd", "z"])
        XCTAssertEqual(LocalFastCommands.shortcut(forKeyAnswer: "key redo", frontmostApp: "Notes"), ["cmd", "shift", "z"])
        XCTAssertEqual(LocalFastCommands.shortcut(forKeyAnswer: "key select all", frontmostApp: "Mail"), ["cmd", "a"])
        XCTAssertEqual(LocalFastCommands.shortcut(forKeyAnswer: "key back", frontmostApp: "Safari"), ["cmd", "["])
        XCTAssertEqual(LocalFastCommands.shortcut(forKeyAnswer: "key new tab", frontmostApp: "Brave Browser"), ["cmd", "t"])
        XCTAssertEqual(LocalFastCommands.shortcut(forKeyAnswer: "key close_tab", frontmostApp: "Google Chrome"), ["cmd", "w"])
        // Cmd+W closes the whole window outside a browser: not offered.
        XCTAssertNil(LocalFastCommands.shortcut(forKeyAnswer: "key close tab", frontmostApp: "TextEdit"))
        XCTAssertNil(LocalFastCommands.shortcut(forKeyAnswer: "key new tab", frontmostApp: "TextEdit"))
        XCTAssertNil(LocalFastCommands.shortcut(forKeyAnswer: "key back", frontmostApp: "Notes"))
        // Raw keys, combinations and repeats go to the planner.
        XCTAssertNil(LocalFastCommands.shortcut(forKeyAnswer: "key enter", frontmostApp: "Safari"))
        XCTAssertNil(LocalFastCommands.shortcut(forKeyAnswer: "key ctrl+w", frontmostApp: "Safari"))
        XCTAssertNil(LocalFastCommands.shortcut(forKeyAnswer: "key down 5", frontmostApp: "Safari"))
        XCTAssertNil(LocalFastCommands.shortcut(forKeyAnswer: "key quit", frontmostApp: "Safari"))
        XCTAssertNil(LocalFastCommands.shortcut(forKeyAnswer: "type hello", frontmostApp: "Safari"))
    }

    // MARK: - Typing into a named field

    func testTypeIntoANamedField() {
        XCTAssertEqual(LocalFastCommands.typeIntoField("type lo-fi beats in the search field"),
                       .init(text: "lo-fi beats", field: "search"))
        XCTAssertEqual(LocalFastCommands.typeIntoField("Type Meeting moved to Friday into the subject box"),
                       .init(text: "Meeting moved to Friday", field: "subject"))
        // The last " in " splits, so words of the text may contain "in".
        XCTAssertEqual(LocalFastCommands.typeIntoField("type meet me in the lobby in the message field"),
                       .init(text: "meet me in the lobby", field: "message"))
        XCTAssertEqual(LocalFastCommands.typeIntoField("type \"Hello World\" in the title field"),
                       .init(text: "Hello World", field: "title"))
    }

    func testTypeCommandsThatAreNotForAField() {
        XCTAssertNil(LocalFastCommands.typeIntoField("type hello world"))
        XCTAssertNil(LocalFastCommands.typeIntoField("type hi in the chat and send it"))
        XCTAssertNil(LocalFastCommands.typeIntoField("type hello in the box then press enter"))
        XCTAssertNil(LocalFastCommands.typeIntoField("open the downloads folder"))
    }

    // MARK: - Readiness

    func testReadinessNeedsSwitchServerAndRecentSuccess() {
        let few: [LocalGroundingReadiness.Outcome] = [.usable, .notUsable]
        XCTAssertTrue(LocalGroundingReadiness.evaluate(switchedOn: true, serverLoaded: true, outcomes: few).isReady)
        XCTAssertFalse(LocalGroundingReadiness.evaluate(switchedOn: false, serverLoaded: true, outcomes: few).isReady)
        XCTAssertFalse(LocalGroundingReadiness.evaluate(switchedOn: true, serverLoaded: false, outcomes: few).isReady)
        let mostlyMisses: [LocalGroundingReadiness.Outcome] = Array(repeating: .notUsable, count: 8) + [.usable, .usable]
        XCTAssertFalse(LocalGroundingReadiness.evaluate(switchedOn: true, serverLoaded: true, outcomes: mostlyMisses).isReady)
        let good: [LocalGroundingReadiness.Outcome] = [.usable, .usable, .notUsable, .usable, .usable, .usable]
        let snap = LocalGroundingReadiness.evaluate(switchedOn: true, serverLoaded: true, outcomes: good)
        XCTAssertTrue(snap.isReady)
        XCTAssertEqual(snap.recentSuccessRate ?? 0, 5.0 / 6.0, accuracy: 1e-9)
        // A recent hard failure (timeout, server error) turns it off until lookups work again.
        XCTAssertFalse(LocalGroundingReadiness.evaluate(switchedOn: true, serverLoaded: true, outcomes: good + [.failed]).isReady)
        XCTAssertTrue(LocalGroundingReadiness.evaluate(switchedOn: true, serverLoaded: true, outcomes: good + [.failed, .usable, .usable, .usable]).isReady)
    }

    func testReadinessSignalIsThreadSafe() {
        LocalGroundingReadiness.reset()
        DispatchQueue.concurrentPerform(iterations: 200) { i in
            LocalGroundingReadiness.record(i % 3 == 0 ? .notUsable : .usable)
            _ = LocalGroundingReadiness.snapshot()
        }
        XCTAssertEqual(LocalGroundingReadiness.snapshot().recentLookups, LocalGroundingReadiness.window)
        LocalGroundingReadiness.reset()
    }

    // MARK: - Pixel click check

    func testHyphenatedWordsMatchTheirJoinedForm() {
        XCTAssertEqual(LocalClickPolicy.labelAgreement(target: "lo-fi video", hitTitle: "Lofi Girl radio", hitRole: "AXLink"), .agrees)
        XCTAssertEqual(LocalClickPolicy.labelAgreement(target: "Wi-Fi", hitTitle: "WiFi", hitRole: "AXRow"), .agrees)
        XCTAssertEqual(LocalClickPolicy.labelAgreement(target: "lo-fi music", hitTitle: "I Had 24 Hours to Vibe Code a Zelda-Style Game", hitRole: "AXLink"), .contradicts)
    }

    func testCheckLogLine() {
        var r = ClickPathRecord(op: "click", path: .localScreenshot, ms: 2300, localConfidence: 0.71, target: "Search")
        r.originalPoint = "(512,300)"
        r.verdict = "mismatch, corrected"
        r.correctedPoint = "(640,88)"
        r.checkMs = 12
        XCTAssertEqual(ClickPathLog.line(r), "click local-screenshot 2.3 s, conf 0.71, check: mismatch, corrected at (512,300) -> (640,88) (12 ms) \"Search\"")
    }
}
