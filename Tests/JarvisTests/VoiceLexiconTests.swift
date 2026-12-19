import Foundation
import XCTest
@testable import JarvisCore

/// Shared voice data: the JSON file both platforms load, and the golden transcript-to-intent
/// vectors that pin the behavior of the control-word and wake logic.
final class VoiceLexiconTests: XCTestCase {

    private func repoSharedFile(_ name: String) -> URL {
        VoiceLexicon.repoSharedDirectory.appendingPathComponent(name)
    }

    /// Regenerates `Resources/Shared/voice-lexicon.json` from the built-in data when
    /// `BENSON_REGENERATE_SHARED_DATA=1`, so the file is only ever written deliberately.
    func testRegenerateSharedLexiconWhenRequested() throws {
        guard ProcessInfo.processInfo.environment["BENSON_REGENERATE_SHARED_DATA"] == "1" else {
            throw XCTSkip("Set BENSON_REGENERATE_SHARED_DATA=1 to rewrite Resources/Shared/voice-lexicon.json")
        }
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]
        let data = try encoder.encode(VoiceLexicon.builtIn)
        try FileManager.default.createDirectory(at: VoiceLexicon.repoSharedDirectory, withIntermediateDirectories: true)
        var text = try XCTUnwrap(String(data: data, encoding: .utf8))
        text.append("\n")
        try text.write(to: repoSharedFile(VoiceLexicon.fileName), atomically: true, encoding: .utf8)
    }

    // MARK: - Data file

    func testSharedLexiconFileMatchesBuiltInData() throws {
        let data = try Data(contentsOf: repoSharedFile(VoiceLexicon.fileName))
        let decoded = try XCTUnwrap(VoiceLexicon.decode(data), "voice-lexicon.json must decode with every field present")
        XCTAssertEqual(
            decoded,
            VoiceLexicon.builtIn,
            "Resources/Shared/voice-lexicon.json and VoiceLexicon.builtIn drifted. Change both, or run the regenerate test."
        )
        XCTAssertEqual(VoiceLexicon.loadFromDisk(), VoiceLexicon.builtIn, "The runtime loader must find the repo data file in debug builds")
    }

    func testMalformedOrUnsafeLexiconFallsBackToBuiltIn() throws {
        XCTAssertNil(VoiceLexicon.decode(Data("not json".utf8)))
        XCTAssertNil(VoiceLexicon.decode(Data("{}".utf8)), "Missing fields must be rejected, not defaulted")

        // A file with no stop words would silently disable the voice kill switch.
        var noStop = VoiceLexicon.builtIn
        noStop.english.stop = []
        XCTAssertFalse(noStop.isUsable)
        XCTAssertNil(VoiceLexicon.decode(try JSONEncoder().encode(noStop)))

        var futureSchema = VoiceLexicon.builtIn
        futureSchema.schemaVersion = 99
        XCTAssertNil(VoiceLexicon.decode(try JSONEncoder().encode(futureSchema)))
    }

    func testSentenceFinalContinuationListDropsPronounsAndVerbs() {
        let words = VoiceLexicon.active.continuationWords
        for kept in ["and", "or", "to", "of", "the", "my", "best", "um", "uh"] {
            XCTAssertTrue(words.contains(kept), "\(kept) still means the speaker is mid-thought")
        }
        for removed in ["this", "that", "these", "those", "open", "play", "check", "show", "tell", "go", "find", "click", "type", "send", "search"] {
            XCTAssertFalse(words.contains(removed), "\(removed) can end a complete command")
        }
        XCTAssertFalse(WakeAndSTTManager.hasTrailingContinuationWord("what is this"))
        XCTAssertFalse(WakeAndSTTManager.hasTrailingContinuationWord("explain that"))
        XCTAssertFalse(WakeAndSTTManager.hasTrailingContinuationWord("press play"))
        XCTAssertTrue(WakeAndSTTManager.hasTrailingContinuationWord("open youtube and"))
        XCTAssertTrue(WakeAndSTTManager.hasTrailingContinuationWord("find the best"))
    }

    func testLocalePacksActivateForPreferredLanguagesOnly() {
        let english = VoiceLexicon.Resolved(.builtIn, preferredLanguages: ["en-US"])
        XCTAssertTrue(english.activeLanguages.isEmpty)
        XCTAssertTrue(english.stopWords.contains("stop"))
        XCTAssertFalse(english.stopWords.contains("detente"))

        let spanish = VoiceLexicon.Resolved(.builtIn, preferredLanguages: ["es-MX", "en-US"])
        XCTAssertEqual(spanish.activeLanguages, ["es"])
        XCTAssertTrue(spanish.stopWords.contains("stop"), "English stays active alongside the locale pack")
        XCTAssertTrue(spanish.stopWords.contains("detente"))
        XCTAssertTrue(spanish.confirmWords.contains("confirmar"))
        XCTAssertTrue(spanish.denyWords.contains("cancelar"))

        let multi = VoiceLexicon.Resolved(.builtIn, preferredLanguages: ["de-DE", "fr-FR", "xx-ZZ"])
        XCTAssertEqual(multi.activeLanguages, ["de", "fr"])
        XCTAssertTrue(multi.stopWords.contains("stopp"))
        XCTAssertTrue(multi.stopWords.contains("arrête"))

        for (code, pack) in VoiceLexicon.builtIn.locales {
            XCTAssertFalse(pack.stop.isEmpty, "\(code) needs stop words")
            XCTAssertFalse(pack.confirm.isEmpty, "\(code) needs confirm words")
            XCTAssertFalse(pack.deny.isEmpty, "\(code) needs deny words")
            XCTAssertTrue(pack.stop.allSatisfy { !$0.contains(" ") }, "\(code) stop words must be single words (final-word match)")
        }
    }

    func testLocalizedControlWordsDriveStopAndConfirm() {
        let previous = VoiceLexicon.active
        defer { VoiceLexicon.overrideActiveForTesting(previous) }
        VoiceLexicon.overrideActiveForTesting(VoiceLexicon.Resolved(.builtIn, preferredLanguages: ["fr-FR"]))

        XCTAssertTrue(WakeAndSTTManager.isExplicitStopIntent("arrête", wakeWord: "benson"))
        XCTAssertTrue(WakeAndSTTManager.isExplicitStopIntent("stop", wakeWord: "benson"))
        XCTAssertEqual(VoiceIntentClassifier.classify("vas-y", context: .confirming, wakeWord: "benson").intent, .confirm)
        XCTAssertEqual(VoiceIntentClassifier.classify("annule", context: .confirming, wakeWord: "benson").intent, .deny)

        VoiceLexicon.overrideActiveForTesting(VoiceLexicon.Resolved(.builtIn, preferredLanguages: ["en-US"]))
        XCTAssertFalse(WakeAndSTTManager.isExplicitStopIntent("arrête", wakeWord: "benson"), "Inactive packs must not match")
    }

    func testWakeConstantsMatchTheEngine() {
        XCTAssertEqual(Float(VoiceLexicon.builtIn.wake.dormantLogitBias), EarlybirdStream.dormantWakeLogitBias, accuracy: 0.0001)
        XCTAssertEqual(VoiceLexicon.builtIn.wake.defaultWakeWord, "benson")
        XCTAssertTrue(VoiceLexicon.builtIn.wake.selectablePhrases.contains("hey benson"))
    }

    // MARK: - Golden vectors

    private struct GoldenFile: Decodable {
        struct IntentVector: Decodable {
            let id: String
            let context: VoiceIntentClassifier.Context
            let transcript: String
            let intent: VoiceIntentClassifier.Intent
            let command: String?
        }
        struct EndpointVector: Decodable {
            let id: String
            let partial: String
            let engine: String
            let silenceMs: Int
        }
        struct ShortcutVector: Decodable {
            let id: String
            let utterance: String
            let kind: String
            let trigger: String?
            let action: String?
        }
        let schemaVersion: Int
        let wakeWord: String
        let intents: [IntentVector]
        let endpoint: [EndpointVector]
        let shortcuts: [ShortcutVector]
    }

    private func loadGolden() throws -> GoldenFile {
        let data = try Data(contentsOf: repoSharedFile("voice-golden-vectors.json"))
        return try JSONDecoder().decode(GoldenFile.self, from: data)
    }

    func testGoldenIntentVectors() throws {
        let golden = try loadGolden()
        XCTAssertEqual(golden.schemaVersion, 1)
        XCTAssertGreaterThanOrEqual(golden.intents.count, 50)
        let english = VoiceLexicon.Resolved(.builtIn, preferredLanguages: ["en-US"])
        for vector in golden.intents {
            let result = VoiceIntentClassifier.classify(
                vector.transcript,
                context: vector.context,
                wakeWord: golden.wakeWord,
                lexicon: english
            )
            XCTAssertEqual(result.intent, vector.intent, "[\(vector.id)] \"\(vector.transcript)\" in \(vector.context.rawValue)")
            if let expected = vector.command {
                XCTAssertEqual(result.command, expected, "[\(vector.id)] command text")
            }
        }
    }

    func testGoldenEndpointVectors() throws {
        let golden = try loadGolden()
        let english = VoiceLexicon.Resolved(.builtIn, preferredLanguages: ["en-US"])
        for vector in golden.endpoint {
            let ms = VoiceEndpointPolicy.targetSilenceMs(
                for: vector.partial,
                context: VoiceEndpointPolicy.Context(usingEarlybird: vector.engine == "earlybird"),
                lexicon: english
            )
            XCTAssertEqual(ms, vector.silenceMs, "[\(vector.id)] \"\(vector.partial)\" on \(vector.engine)")
        }
    }

    func testGoldenShortcutVectors() throws {
        let golden = try loadGolden()
        for vector in golden.shortcuts {
            let parsed = JarvisShortcutStore.parseVoiceCommand(vector.utterance)
            switch vector.kind {
            case "save":
                XCTAssertEqual(
                    parsed,
                    .save(trigger: vector.trigger ?? "", action: vector.action ?? ""),
                    "[\(vector.id)] \(vector.utterance)"
                )
            case "delete":
                XCTAssertEqual(parsed, .delete(trigger: vector.trigger ?? ""), "[\(vector.id)] \(vector.utterance)")
            default:
                XCTAssertNil(parsed, "[\(vector.id)] \(vector.utterance)")
            }
        }
    }
}
