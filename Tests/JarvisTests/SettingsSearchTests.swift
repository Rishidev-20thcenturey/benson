import Foundation
import XCTest
@testable import JarvisCore

final class SettingsSearchTests: XCTestCase {

    // MARK: - Index

    func testEveryEntryHasAUniqueID() {
        let ids = SettingsIndex.all.map(\.id)
        XCTAssertEqual(ids.count, Set(ids).count, "duplicate settings search ids")
    }

    func testEveryPageHasSearchableSettings() {
        let pages = Set(SettingsIndex.all.map(\.page))
        for page in SettingsPage.allCases {
            XCTAssertTrue(pages.contains(page), "\(page) has no searchable settings")
        }
    }

    func testEntryLookupByID() {
        XCTAssertEqual(SettingsIndex.entry(withID: SettingsIndex.launchAtLogin.id), SettingsIndex.launchAtLogin)
        XCTAssertNil(SettingsIndex.entry(withID: "no.such.setting"))
    }

    func testTitlesAvoidEmDashes() {
        for entry in SettingsIndex.all {
            XCTAssertFalse(entry.title.contains("\u{2014}"), entry.title)
        }
        for page in SettingsPage.allCases {
            XCTAssertFalse(page.summary.contains("\u{2014}"), page.title)
        }
    }

    // MARK: - Matching

    func testBlankQueryMatchesNothingAndListsEveryPage() {
        XCTAssertTrue(SettingsSearch.results(for: "").isEmpty)
        XCTAssertTrue(SettingsSearch.results(for: "   ").isEmpty)
        XCTAssertEqual(SettingsSearch.pages(matching: " "), SettingsPage.allCases)
    }

    func testFindsSettingByName() {
        let results = SettingsSearch.results(for: "launch")
        XCTAssertEqual(results.first, SettingsIndex.launchAtLogin)
    }

    func testMatchingIgnoresCaseAccentsAndExtraSpaces() {
        XCTAssertEqual(SettingsSearch.results(for: "  LAUNCH   at  ").first, SettingsIndex.launchAtLogin)
        XCTAssertTrue(SettingsSearch.results(for: "mícrophone").contains(SettingsIndex.microphone))
    }

    func testEveryWordMustMatch() {
        let results = SettingsSearch.results(for: "wake media")
        XCTAssertEqual(results, [SettingsIndex.wakeWordDuringMedia])
        XCTAssertTrue(SettingsSearch.results(for: "wake zebra").isEmpty)
    }

    func testFindsSettingByOtherWords() {
        XCTAssertTrue(SettingsSearch.results(for: "ollama").contains(SettingsIndex.customEndpoint))
        XCTAssertTrue(SettingsSearch.results(for: "barge").contains(SettingsIndex.interruptWhileSpeaking))
        XCTAssertTrue(SettingsSearch.results(for: "1password").contains(SettingsIndex.hiddenApps))
    }

    func testTitleMatchesRankAboveKeywordMatches() {
        // "Microphone" (title) should come before "Microphone access" only by order, and both
        // before settings that merely list "mic" among their other words.
        let results = SettingsSearch.results(for: "microphone")
        XCTAssertEqual(Array(results.prefix(2)), [SettingsIndex.microphone, SettingsIndex.micPermission])
        let keyword = SettingsSearch.results(for: "silero")
        XCTAssertEqual(keyword.first, SettingsIndex.smartSpeechDetection)
    }

    func testResultsKeepPageOrderForTies() {
        let results = SettingsSearch.results(for: "delete")
        let order = results.map { SettingsIndex.all.firstIndex(of: $0)! }
        XCTAssertEqual(order, order.sorted())
        XCTAssertFalse(results.isEmpty)
    }

    func testPagesMatchByNameOrByASetting() {
        XCTAssertEqual(SettingsSearch.pages(matching: "privacy").first, .privacy)
        XCTAssertTrue(SettingsSearch.pages(matching: "ollama").contains(.modelAndKeys))
        XCTAssertEqual(SettingsSearch.pages(matching: "ollama"), [.modelAndKeys])
        XCTAssertTrue(SettingsSearch.pages(matching: "qwxz").isEmpty)
    }

    func testAdvancedSettingsAreMarked() {
        XCTAssertTrue(SettingsIndex.customEndpoint.isAdvanced)
        XCTAssertTrue(SettingsIndex.speechEngine.isAdvanced)
        XCTAssertFalse(SettingsIndex.wakePhrase.isAdvanced)
        XCTAssertFalse(SettingsIndex.apiKey.isAdvanced)
    }

    func testLatencySettingsAreSearchableNextToScreenshotOnEveryTurn() {
        let latency = [
            SettingsIndex.skipNavigationScreenshot,
            SettingsIndex.dropEarlierCommandScreenshots,
            SettingsIndex.trimAccessibilityList,
        ]
        for entry in latency {
            XCTAssertEqual(entry.page, SettingsIndex.screenshotEveryTurn.page, entry.title)
            XCTAssertTrue(entry.isAdvanced, entry.title)
            XCTAssertTrue(SettingsIndex.all.contains(entry), entry.title)
        }
        XCTAssertEqual(SettingsSearch.results(for: "skip the screenshot").first, SettingsIndex.skipNavigationScreenshot)
        XCTAssertTrue(SettingsSearch.results(for: "earlier screenshots").contains(SettingsIndex.dropEarlierCommandScreenshots))
        XCTAssertTrue(SettingsSearch.results(for: "accessibility").contains(SettingsIndex.trimAccessibilityList))
    }

    // MARK: - Navigator

    @MainActor
    func testRevealOpensPageAdvancedAndScrollTarget() {
        let navigator = SettingsNavigator()
        navigator.reveal(SettingsIndex.speechEngine)
        XCTAssertEqual(navigator.page, .voice)
        XCTAssertTrue(navigator.isAdvancedExpanded(.voice))
        XCTAssertEqual(navigator.scrollTarget, SettingsIndex.speechEngine.id)
        XCTAssertEqual(navigator.highlightedID, SettingsIndex.speechEngine.id)
        XCTAssertEqual(navigator.sidebarSelection, .result(SettingsIndex.speechEngine.id))

        navigator.reveal(SettingsIndex.wakePhrase)
        XCTAssertEqual(navigator.page, .voice)
        XCTAssertTrue(navigator.isAdvancedExpanded(.voice), "revealing a common setting leaves advanced as it was")

        navigator.select(.page(.about))
        XCTAssertEqual(navigator.page, .about)
        XCTAssertEqual(navigator.sidebarSelection, .page(.about))
    }

    @MainActor
    func testClearingSearchSelectsTheCurrentPage() {
        let navigator = SettingsNavigator()
        navigator.searchText = "ollama"
        navigator.select(.result(SettingsIndex.customEndpoint.id))
        XCTAssertEqual(navigator.page, .modelAndKeys)
        navigator.searchText = ""
        navigator.searchChanged()
        XCTAssertEqual(navigator.sidebarSelection, .page(.modelAndKeys))
    }

    // MARK: - Local model sizes

    func testSizeOnDiskAddsUpFilesInAFolder() throws {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("benson-size-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: dir.appendingPathComponent("weights"), withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        try Data(count: 10_000).write(to: dir.appendingPathComponent("a.bin"))
        try Data(count: 50_000).write(to: dir.appendingPathComponent("weights/b.bin"))

        let size = LocalModelDisk.sizeOnDisk(at: dir)
        XCTAssertGreaterThanOrEqual(size, 60_000)
        XCTAssertLessThan(size, 200_000)
        XCTAssertGreaterThanOrEqual(LocalModelDisk.sizeOnDisk(at: dir.appendingPathComponent("a.bin")), 10_000)
        XCTAssertEqual(LocalModelDisk.sizeOnDisk(at: dir.appendingPathComponent("missing")), 0)
        XCTAssertEqual(LocalModelDisk.sizeOnDisk(at: nil), 0)
    }

    func testLocalModelsPointAtDistinctLocations() {
        let urls = LocalModelKind.allCases.compactMap(\.location).map(\.standardizedFileURL.path)
        XCTAssertEqual(urls.count, LocalModelKind.allCases.count)
        XCTAssertEqual(urls.count, Set(urls).count, "two models would share one delete target")
    }

    func testClickModelSlotIsFilledIn() {
        XCTAssertTrue(LocalClickModelSlot.isAvailable)
        XCTAssertEqual(LocalClickModelSlot.searchEntries.map(\.page), [.localModels, .localModels])
        XCTAssertEqual(LocalClickModelSlot.creditLine, LocalClickModelInfo.credit)
        XCTAssertTrue(SettingsSearch.results(for: "swooplet").contains(LocalClickModelSlot.model))
        XCTAssertTrue(SettingsSearch.results(for: "all clicks").contains(LocalClickModelSlot.allClicks))
    }
}
