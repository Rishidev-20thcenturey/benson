import Foundation
import XCTest
@testable import JarvisCore

/// Offline voice regression gate.
///
/// The transcript layer is deterministic and runs everywhere: it replays the shared corpus word
/// by word through the wake, endpoint and addressee code and fails when a number gets worse.
/// The audio layer (system voice through the bundled recognizer) is too slow in a debug build,
/// so it runs from the optimized binary: `Jarvis --voice-regression --audio`.
final class VoiceRegressionTests: XCTestCase {

    private let english = VoiceLexicon.Resolved(.builtIn, preferredLanguages: ["en-US"])

    private var corpusURL: URL {
        VoiceLexicon.repoSharedDirectory.appendingPathComponent(VoiceRegressionHarness.corpusFileName)
    }

    private func loadCorpus() throws -> VoiceRegressionHarness.Corpus {
        try VoiceRegressionHarness.decodeCorpus(Data(contentsOf: corpusURL))
    }

    // MARK: - The gate

    func testVoiceLoopHoldsItsNumbers() throws {
        let corpus = try loadCorpus()
        let report = VoiceRegressionHarness.run(corpus)
        print("VOICE REGRESSION (transcript layer)\n\(report.summary)")

        XCTAssertEqual(
            VoiceRegressionHarness.violations(of: report),
            [],
            "A voice number got worse. If the change is intended, update VoiceRegressionHarness.Limits and say why."
        )
        // The headline numbers, spelled out.
        XCTAssertEqual(report.wakeRecall, 1.0, "missed: \(report.missedWakeIDs)")
        XCTAssertEqual(report.falseWakeIDs, [], "A mention of the name must never wake Benson")
        XCTAssertEqual(report.wrongCommandIDs, [])
        XCTAssertEqual(report.sideConversationDropped, corpus.sideConversation.count)
        XCTAssertEqual(report.commandsWronglyDropped, [])
        XCTAssertEqual(report.lostRemainderIDs, [], "Words after an early cut must still reach Benson")
        XCTAssertEqual(report.endpointByKind["instant"]?.delayP50Ms, 300)
        XCTAssertEqual(report.endpointByKind["complete"]?.delayP50Ms, 460)
        XCTAssertEqual(report.endpointByKind["thinkingPause"]?.earlyCuts, 0)
    }

    func testCorpusIsWellFormed() throws {
        let corpus = try loadCorpus()
        XCTAssertEqual(corpus.schemaVersion, 1)
        XCTAssertGreaterThanOrEqual(corpus.wakePositives.count, 20)
        XCTAssertGreaterThanOrEqual(corpus.wakeNegatives.count, 20)
        XCTAssertGreaterThanOrEqual(corpus.utterances.count, 40)
        XCTAssertGreaterThanOrEqual(corpus.sideConversation.count, 10)
        XCTAssertGreaterThanOrEqual(corpus.openMicCommands.count, 10)

        let ids = corpus.wakePositives.map(\.id) + corpus.wakeNegatives.map(\.id) + corpus.utterances.map(\.id)
        XCTAssertEqual(Set(ids).count, ids.count, "Corpus ids must be unique")
        let knownKinds: Set<String> = ["complete", "deictic", "instant", "midPause", "thinkingPause", "contentPause"]
        for utterance in corpus.utterances {
            XCTAssertTrue(knownKinds.contains(utterance.kind), "\(utterance.id): unknown kind \(utterance.kind)")
            let words = utterance.text.split(separator: " ").count
            XCTAssertEqual(utterance.gapsMs.count, words - 1, "\(utterance.id): one gap per word boundary")
        }
        // Every mention really contains the wake word, or it would prove nothing.
        for item in corpus.wakeNegatives where item.id != "n14" {
            XCTAssertTrue(item.text.lowercased().contains(corpus.wakeWord), item.id)
        }
    }

    /// The gate has to be able to fail. Each of these deliberately worse configurations must trip it.
    func testGateCatchesRegressions() throws {
        let corpus = try loadCorpus()

        // 1. An over-eager endpoint: shorter waits cut natural mid-sentence pauses.
        var eager = VoiceLexicon.builtIn
        eager.endpoint.earlybird.fourPlusWordsMs = 300
        eager.endpoint.earlybird.threeWordsMs = 300
        eager.endpoint.earlybird.shortMs = 300
        let eagerReport = VoiceRegressionHarness.run(corpus, lexicon: VoiceLexicon.Resolved(eager, preferredLanguages: ["en-US"]))
        XCTAssertGreaterThan(eagerReport.endpointByKind["midPause"]?.earlyCuts ?? 0, 1)
        XCTAssertFalse(VoiceRegressionHarness.violations(of: eagerReport).isEmpty)

        // 2. A sluggish endpoint: longer waits show up as delay.
        var slow = VoiceLexicon.builtIn
        slow.endpoint.earlybird.fourPlusWordsMs = 900
        let slowReport = VoiceRegressionHarness.run(corpus, lexicon: VoiceLexicon.Resolved(slow, preferredLanguages: ["en-US"]))
        XCTAssertEqual(slowReport.endpointByKind["complete"]?.delayP50Ms, 900)
        XCTAssertTrue(VoiceRegressionHarness.violations(of: slowReport).contains { $0.contains("endpoint delay") })

        // 3. Forgetting that titles and determiners mark a mention: false wakes come back.
        var naive = VoiceLexicon.builtIn
        naive.wake.titleWords = []
        naive.wake.nonAddressPrecedingWords = []
        let naiveReport = VoiceRegressionHarness.run(corpus, lexicon: VoiceLexicon.Resolved(naive, preferredLanguages: ["en-US"]))
        XCTAssertFalse(naiveReport.falseWakeIDs.isEmpty)
        XCTAssertTrue(VoiceRegressionHarness.violations(of: naiveReport).contains { $0.contains("false wakes") })

        // 4. Dropping the function words that mark an unfinished sentence: thinking pauses get cut.
        var deaf = VoiceLexicon.builtIn
        deaf.endpoint.trailingContinuationMs = 400
        let deafReport = VoiceRegressionHarness.run(corpus, lexicon: VoiceLexicon.Resolved(deaf, preferredLanguages: ["en-US"]))
        XCTAssertGreaterThan(deafReport.endpointByKind["thinkingPause"]?.earlyCuts ?? 0, 0)
        XCTAssertFalse(VoiceRegressionHarness.violations(of: deafReport).isEmpty)
    }

    // MARK: - Pieces

    func testEndpointReplayTellsInstantSplitsFromEarlyCuts() {
        func utterance(_ text: String, gaps: [Int: Int]) -> VoiceRegressionHarness.Corpus.Utterance {
            let words = text.split(separator: " ").count
            var all = [Int](repeating: 120, count: max(0, words - 1))
            for (idx, gap) in gaps { all[idx] = gap }
            let json = """
            {"id":"t","kind":"midPause","text":"\(text)","gapsMs":\(all)}
            """
            return try! JSONDecoder().decode(VoiceRegressionHarness.Corpus.Utterance.self, from: Data(json.utf8))
        }

        // "open youtube" is a complete instant command: a 420 ms pause after it commits it, and
        // the rest of the sentence arrives as a follow-up.
        let split = VoiceRegressionHarness.replayEndpoint(
            utterance("open youtube and search for lofi beats", gaps: [1: 420]),
            usingEarlybird: true,
            lexicon: english
        )
        XCTAssertEqual(split.cutAfterWord, 1)
        XCTAssertTrue(split.cutPrefixWasInstant)
        XCTAssertEqual(split.remainderKept, true)

        // The same pause inside an ordinary sentence does not end it.
        let held = VoiceRegressionHarness.replayEndpoint(
            utterance("scroll down slowly until the end", gaps: [2: 430]),
            usingEarlybird: true,
            lexicon: english
        )
        XCTAssertNil(held.cutAfterWord)
        XCTAssertNil(held.remainderKept)
        XCTAssertEqual(held.finalDelayMs, 460)

        // A long pause after a content word does end it, and the rest is still delivered.
        let cut = VoiceRegressionHarness.replayEndpoint(
            utterance("send a message to sarah saying I am late", gaps: [4: 1000]),
            usingEarlybird: true,
            lexicon: english
        )
        XCTAssertEqual(cut.cutAfterWord, 4)
        XCTAssertFalse(cut.cutPrefixWasInstant)
        XCTAssertEqual(cut.remainderKept, true)

        // A long pause after "to" is a thinking pause and is waited out.
        let thinking = VoiceRegressionHarness.replayEndpoint(
            utterance("send a message to sarah saying I am late", gaps: [3: 1100]),
            usingEarlybird: true,
            lexicon: english
        )
        XCTAssertNil(thinking.cutAfterWord)
    }

    /// The rest of a sentence that was cut at a pause is the same person still talking.
    func testSteeringAcceptsTheRestOfACutSentence() {
        let rest = "saying I am late"
        XCTAssertFalse(OpenMicAddressee.allowsSteering(rest), "On its own this does not read as a command")
        XCTAssertTrue(OpenMicAddressee.allowsSteering(rest, secondsSinceOwnCommand: 2.5, lexicon: english))
        XCTAssertTrue(OpenMicAddressee.allowsSteering(rest, secondsSinceOwnCommand: 5.9, lexicon: english))
        XCTAssertFalse(OpenMicAddressee.allowsSteering(rest, secondsSinceOwnCommand: 6.5, lexicon: english), "Too late to be the same sentence")
        XCTAssertFalse(OpenMicAddressee.allowsSteering(rest, secondsSinceOwnCommand: nil, lexicon: english))
        XCTAssertFalse(OpenMicAddressee.allowsSteering(rest, secondsSinceOwnCommand: -1, lexicon: english))
        // Plain side conversation never steers, however soon it comes.
        XCTAssertFalse(OpenMicAddressee.allowsSteering("I think we should leave around six", secondsSinceOwnCommand: 1, lexicon: english))
        XCTAssertFalse(OpenMicAddressee.allowsSteering("did you see the game last night", secondsSinceOwnCommand: 1, lexicon: english))
        // A real command steers at any time.
        XCTAssertTrue(OpenMicAddressee.allowsSteering("use Safari instead", secondsSinceOwnCommand: 60, lexicon: english))
        XCTAssertEqual(VoiceLexicon.builtIn.endpoint.steeringContinuationGraceMs, 6000)
    }

    func testWakeTimingFromRecognizerPartials() {
        typealias Partial = VoiceRegressionHarness.TimedPartial
        func wake(_ partials: [Partial]) -> Double? {
            VoiceRegressionHarness.wakeTime(partials: partials, wakeWord: "benson", lexicon: english)
        }

        // Direct address wakes on the first partial that shows it.
        XCTAssertEqual(wake([Partial(time: 0.24, text: "Ben"), Partial(time: 0.40, text: "Benson"), Partial(time: 0.9, text: "Benson open")]), 0.40)

        // A recognizer spelling of a title is still a title: this exact sequence used to wake.
        XCTAssertNil(wake([
            Partial(time: 0.3, text: "Sargent"),
            Partial(time: 0.6, text: "Sargent Benson"),
            Partial(time: 0.9, text: "Sargent Benson, stop"),
            Partial(time: 1.4, text: "Sergeant Benson, stop right there.")
        ]))

        // "a benson" alone wakes only after it has stayed unchanged for the bare-wake delay.
        XCTAssertNil(wake([Partial(time: 0.5, text: "a benson"), Partial(time: 0.7, text: "a benson")]))
        XCTAssertEqual(wake([Partial(time: 0.5, text: "a benson"), Partial(time: 0.7, text: "a benson"), Partial(time: 0.96, text: "a benson")]), 0.96)
        // More words cancel it.
        XCTAssertNil(wake([Partial(time: 0.5, text: "a benson"), Partial(time: 0.8, text: "a benson burner"), Partial(time: 1.6, text: "a benson burner")]))

        // Hypotheticals never wake.
        XCTAssertNil(wake([Partial(time: 0.5, text: "if I say"), Partial(time: 1.0, text: "if I say Benson open YouTube")]))
        XCTAssertNil(wake([]))
    }

    func testSpeechEndDetection() {
        var samples = [Float](repeating: 0, count: 4_800)                       // 0.3 s silence
        samples += (0..<8_000).map { 0.3 * sinf(Float($0) * 0.2) }              // 0.5 s tone
        samples += [Float](repeating: 0, count: 16_000)                         // 1 s silence
        XCTAssertEqual(VoiceRegressionHarness.speechEndSeconds(in: samples), 0.8, accuracy: 0.03)
        XCTAssertEqual(VoiceRegressionHarness.speechEndSeconds(in: [Float](repeating: 0, count: 16_000)), 0)
        XCTAssertEqual(VoiceRegressionHarness.speechEndSeconds(in: []), 0)
    }

    func testWAVParsing() {
        func wav(samples: [Int16], declaredDataSize: UInt32? = nil, extraChunk: Bool = false) -> Data {
            var data = Data("RIFF".utf8)
            func append32(_ value: UInt32) { withUnsafeBytes(of: value.littleEndian) { data.append(contentsOf: $0) } }
            func append16(_ value: UInt16) { withUnsafeBytes(of: value.littleEndian) { data.append(contentsOf: $0) } }
            append32(0)
            data.append(Data("WAVE".utf8))
            data.append(Data("fmt ".utf8))
            append32(16); append16(1); append16(1); append32(16_000); append32(32_000); append16(2); append16(16)
            if extraChunk {
                data.append(Data("LIST".utf8))
                append32(3)
                data.append(contentsOf: [1, 2, 3, 0]) // odd-sized chunk plus its pad byte
            }
            data.append(Data("data".utf8))
            append32(declaredDataSize ?? UInt32(samples.count * 2))
            for sample in samples { withUnsafeBytes(of: sample.littleEndian) { data.append(contentsOf: $0) } }
            return data
        }
        let samples: [Int16] = (0..<40).map { Int16($0 * 100 - 2_000) }
        XCTAssertEqual(VoiceRegressionHarness.pcm16Samples(fromWAV: wav(samples: samples)), samples)
        XCTAssertEqual(VoiceRegressionHarness.pcm16Samples(fromWAV: wav(samples: samples, extraChunk: true)), samples)
        // Streamed output declares a placeholder size: read to the end of the file instead.
        XCTAssertEqual(VoiceRegressionHarness.pcm16Samples(fromWAV: wav(samples: samples, declaredDataSize: 0)), samples)
        XCTAssertEqual(VoiceRegressionHarness.pcm16Samples(fromWAV: wav(samples: samples, declaredDataSize: 0xFFFF_FFFF)), samples)
        XCTAssertNil(VoiceRegressionHarness.pcm16Samples(fromWAV: Data("not a wav file at all, just some text to fill it".utf8)))
        XCTAssertNil(VoiceRegressionHarness.pcm16Samples(fromWAV: Data()))
        XCTAssertNil(VoiceRegressionHarness.pcm16Samples(fromWAV: wav(samples: [])))
    }

    func testCommandLineGateExitsCleanOnTheShippedCorpus() {
        XCTAssertEqual(
            VoiceRegressionHarness.runCommandLine(arguments: ["Benson", "--voice-regression", "--corpus", corpusURL.path]),
            0
        )
    }

    /// The audio layer needs the system speech tool. Where it is available, check that it
    /// produces usable audio; the recognizer pass itself runs from the optimized binary.
    func testSystemVoiceProducesSpeechForTheAudioLayer() throws {
        let directory = FileManager.default.temporaryDirectory
            .appendingPathComponent("benson-voice-test-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        guard let samples = VoiceRegressionHarness.synthesize("Benson, open YouTube", voice: "Samantha", directory: directory) else {
            throw XCTSkip("Speech synthesis is not available here (sandbox, no speech service, or the voice is missing)")
        }
        XCTAssertGreaterThan(samples.count, 8_000, "At least half a second of audio")
        let speechEnd = VoiceRegressionHarness.speechEndSeconds(in: samples)
        XCTAssertGreaterThan(speechEnd, 0.4)
        XCTAssertLessThanOrEqual(speechEnd, Double(samples.count) / 16_000.0 + 0.001)
        XCTAssertGreaterThan(samples.map { abs($0) }.max() ?? 0, 0.05)
    }
}
