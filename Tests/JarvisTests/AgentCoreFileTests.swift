import Foundation
import XCTest
@testable import JarvisCore

/// Read-only file tools: find through Spotlight, read text, never touch credentials.
final class AgentCoreFileTests: XCTestCase {

    private var tempDir: URL!

    override func setUpWithError() throws {
        tempDir = FileManager.default.temporaryDirectory.appendingPathComponent("benson-files-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: tempDir, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws {
        try? FileManager.default.removeItem(at: tempDir)
    }

    private func write(_ name: String, _ contents: String) throws -> String {
        let url = tempDir.appendingPathComponent(name)
        try contents.write(to: url, atomically: true, encoding: .utf8)
        return url.path
    }

    // MARK: - Reading

    func testReadsPlainTextWithAHeaderAndACap() throws {
        let path = try write("notes.md", "# Trip plan\nFly on the 14th.\n")
        let outcome = FileTools.readFile(atPath: path)
        XCTAssertTrue(outcome.ok)
        XCTAssertTrue(outcome.text.hasPrefix("FILE "))
        XCTAssertTrue(outcome.text.contains("(text)"))
        XCTAssertTrue(outcome.text.contains("Fly on the 14th."))

        let big = try write("big.txt", String(repeating: "abcdefghij", count: 2000))
        let capped = FileTools.readFile(atPath: big, maxChars: 500)
        XCTAssertTrue(capped.ok)
        XCTAssertTrue(capped.text.contains("cut off at 500 characters"))
        XCTAssertLessThan(capped.text.count, 700)
    }

    func testReadsRichTextAndListsFolders() throws {
        let rtf = "{\\rtf1\\ansi{\\fonttbl\\f0 Helvetica;}\\f0 Quarterly report draft}"
        let path = try write("report.rtf", rtf)
        let outcome = FileTools.readFile(atPath: path)
        XCTAssertTrue(outcome.ok, outcome.text)
        XCTAssertTrue(outcome.text.contains("Quarterly report draft"))
        XCTAssertFalse(outcome.text.contains("fonttbl"), "the markup is not returned, only the text")

        _ = try write("a.txt", "x")
        _ = try write(".hidden", "x")
        let folder = FileTools.readFile(atPath: tempDir.path)
        XCTAssertTrue(folder.ok)
        XCTAssertTrue(folder.text.hasPrefix("FOLDER "))
        XCTAssertTrue(folder.text.contains("a.txt"))
        XCTAssertFalse(folder.text.contains(".hidden"))
    }

    func testMissingRelativeEmptyAndBinaryFilesAreRefusedClearly() throws {
        XCTAssertFalse(FileTools.readFile(atPath: tempDir.appendingPathComponent("nope.txt").path).ok)
        XCTAssertFalse(FileTools.readFile(atPath: "relative/path.txt").ok)
        XCTAssertFalse(FileTools.readFile(atPath: "").ok)
        let empty = try write("empty.txt", "   \n")
        XCTAssertFalse(FileTools.readFile(atPath: empty).ok)
        let binaryURL = tempDir.appendingPathComponent("blob.bin")
        try Data([0x00, 0xFF, 0x10, 0x00, 0x7F, 0x00]).write(to: binaryURL)
        let binary = FileTools.readFile(atPath: binaryURL.path)
        XCTAssertFalse(binary.ok)
        XCTAssertTrue(binary.text.contains("not text"))
    }

    // MARK: - Credentials and settings are never readable

    func testCredentialStoresAreBlockedEvenThroughASymlink() throws {
        let home = NSHomeDirectory()
        for path in [
            "\(home)/.ssh/id_ed25519",
            "\(home)/.aws/credentials",
            "\(home)/Library/Keychains/login.keychain-db",
            "\(home)/project/.env",
            "\(home)/project/.env.production",
            "\(home)/Library/Application Support/Benson/settings.json",
            "\(home)/Library/Application Support/Google/Chrome/Default/Login Data",
            "\(home)/Downloads/server.pem",
            "\(home)/vault.kdbx"
        ] {
            XCTAssertNotNil(FileTools.readBlockReason(forResolvedPath: path), path)
            XCTAssertEqual(SafetyGate.evaluateRisk(for: ActionStep(op: "read_file", path: path))?.hardBlocked, true, path)
        }
        XCTAssertNil(FileTools.readBlockReason(forResolvedPath: "\(home)/Documents/resume.pdf"))
        XCTAssertNil(FileTools.readBlockReason(forResolvedPath: "\(home)/Desktop/environment notes.txt"))

        // A harmless-looking link that points into a key folder is judged by where it leads.
        let secretDir = tempDir.appendingPathComponent(".ssh")
        try FileManager.default.createDirectory(at: secretDir, withIntermediateDirectories: true)
        try "PRIVATE".write(to: secretDir.appendingPathComponent("id_rsa"), atomically: true, encoding: .utf8)
        let link = tempDir.appendingPathComponent("innocent.txt")
        try FileManager.default.createSymbolicLink(at: link, withDestinationURL: secretDir.appendingPathComponent("id_rsa"))
        let outcome = FileTools.readFile(atPath: link.path)
        XCTAssertFalse(outcome.ok)
        XCTAssertFalse(outcome.text.contains("PRIVATE"))
    }

    func testReadFileSafetyRules() throws {
        let path = try write("plan.txt", "hello")
        // A plain read in an untainted session needs no confirmation.
        XCTAssertNil(SafetyGate.evaluateRisk(for: ActionStep(op: "read_file", path: path), webTainted: false))
        // After web or message content was on screen it asks, even with confirmations switched off.
        let tainted = try XCTUnwrap(SafetyGate.evaluateRisk(for: ActionStep(op: "read_file", path: path), webTainted: true))
        XCTAssertFalse(tainted.hardBlocked)
        XCTAssertTrue(tainted.ignoresGlobalToggle)
        XCTAssertTrue(SafetyGate.shouldAsk(for: tainted, confirmationsEnabled: false))
        // No usable path is refused outright.
        XCTAssertEqual(SafetyGate.evaluateRisk(for: ActionStep(op: "read_file", path: "notes.txt"))?.hardBlocked, true)
        XCTAssertEqual(SafetyGate.evaluateRisk(for: ActionStep(op: "read_file"))?.hardBlocked, true)
        // Searching for files is free; a secret in the query is not sent anywhere.
        XCTAssertNil(SafetyGate.evaluateRisk(for: ActionStep(op: "find_files", query: "resume"), webTainted: true))
    }

    // MARK: - Finding

    func testSpotlightPredicateBindsTheQueryAndKind() throws {
        let plain = try XCTUnwrap(FileTools.spotlightPredicate(query: "tax return"))
        XCTAssertTrue(plain.predicateFormat.contains("kMDItemFSName LIKE[cd] \"*tax return*\""))
        XCTAssertTrue(plain.predicateFormat.contains("kMDItemTextContent CONTAINS[cd] \"tax return\""))

        let pdf = try XCTUnwrap(FileTools.spotlightPredicate(query: "invoice", kind: "PDF"))
        XCTAssertTrue(pdf.predicateFormat.contains("kMDItemContentTypeTree == \"com.adobe.pdf\""))

        let byExtension = try XCTUnwrap(FileTools.spotlightPredicate(query: "", kind: ".key note"))
        XCTAssertTrue(byExtension.predicateFormat.contains("\"*.keynote\""))

        // Quotes in the query stay inside the bound value: they cannot change the predicate's shape.
        let hostile = try XCTUnwrap(FileTools.spotlightPredicate(query: "x\" OR kMDItemFSName LIKE \"*"))
        XCTAssertFalse(hostile.predicateFormat.contains("OR kMDItemFSName LIKE \"*\""))

        XCTAssertNil(FileTools.spotlightPredicate(query: "  "))
        XCTAssertNil(FileTools.spotlightPredicate(query: "", kind: "..."))
    }

    func testListingHidesHiddenLibraryAndSensitiveFiles() {
        let home = "/Users/sam"
        XCTAssertTrue(FileTools.isListable(path: "/Users/sam/Documents/resume.pdf", homeDirectory: home))
        XCTAssertFalse(FileTools.isListable(path: "/Users/sam/Library/Caches/x.txt", homeDirectory: home))
        XCTAssertFalse(FileTools.isListable(path: "/Users/sam/.config/tool/notes.txt", homeDirectory: home))
        XCTAssertFalse(FileTools.isListable(path: "/Users/sam/Documents/server.pem", homeDirectory: home))
    }

    func testResultsAreFormattedWithHomeShortenedAndSizes() {
        let home = "/Users/sam"
        let date = Date(timeIntervalSince1970: 1_797_000_000)
        let text = FileTools.formatResults(
            [
                FileTools.FoundFile(path: "/Users/sam/Documents/resume.pdf", name: "resume.pdf", modified: date, sizeBytes: 2_621_440),
                FileTools.FoundFile(path: "/Volumes/Work/notes.txt", name: "notes.txt", modified: nil, sizeBytes: 900)
            ],
            query: "resume",
            homeDirectory: home
        )
        let lines = text.split(separator: "\n").map(String.init)
        XCTAssertTrue(lines[0].hasPrefix("FILES matching \"resume\""))
        XCTAssertTrue(lines[1].hasPrefix("~/Documents/resume.pdf (modified "))
        XCTAssertTrue(lines[1].hasSuffix(", 2.5 MB)"))
        XCTAssertEqual(lines[2], "/Volumes/Work/notes.txt (1 KB)")
        XCTAssertEqual(FileTools.formatResults([], query: "zzz"), "No files found for \"zzz\".")
    }

    func testFileActionsAreInTheSchemaAndObservedBeforeDone() throws {
        XCTAssertTrue(JarvisOrchestrator.observeRequiredOps.contains("find_files"))
        XCTAssertTrue(JarvisOrchestrator.observeRequiredOps.contains("read_file"))
        XCTAssertEqual(JarvisOrchestrator.narratingStatusLabel(for: ActionStep(op: "find_files", query: "x")), "Searching")
        XCTAssertEqual(JarvisOrchestrator.narratingStatusLabel(for: ActionStep(op: "read_file", path: "/x")), "Reading")
        let step = try JSONDecoder().decode(ActionStep.self, from: Data(#"{"op":"read_file","path":"~/Documents/a.txt"}"#.utf8))
        XCTAssertEqual(step.path, "~/Documents/a.txt")
        let props = try XCTUnwrap(JarvisPrompts.executeBatchJSONSchema["properties"] as? [String: Any])
        let items = try XCTUnwrap((props["actions"] as? [String: Any])?["items"] as? [String: Any])
        let itemProps = try XCTUnwrap(items["properties"] as? [String: Any])
        let ops = try XCTUnwrap((itemProps["op"] as? [String: Any])?["enum"] as? [String])
        XCTAssertTrue(ops.contains("find_files"))
        XCTAssertTrue(ops.contains("read_file"))
        XCTAssertNotNil(itemProps["path"])
    }
}
