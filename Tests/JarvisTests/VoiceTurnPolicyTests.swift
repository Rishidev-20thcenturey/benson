import AVFoundation
import Foundation
import XCTest
@testable import JarvisCore

/// Pure turn-taking decisions: dormant wake, endpointing, short answers, the local addressee
/// check, Voice ID gating, stage timings, spoken replies and error presentation.
final class VoiceTurnPolicyTests: XCTestCase {

    private let english = VoiceLexicon.Resolved(.builtIn, preferredLanguages: ["en-US"])

    // MARK: - Dormant wake requires direct address (voice Bug 2)

    func testDormantWakeIgnoresNounMentions() {
        let mentions = [
            "the Benson team",
            "the Benson",
            "I told Benson yesterday",
            "this is Benson",
            "a guy called Benson",
            "Detective Benson, open up",
            "Captain Benson said so",
            "we should ask Benson about that later",
            "my friend Benson"
        ]
        for text in mentions {
            XCTAssertEqual(
                WakeAndSTTManager.classifyDormantWake(in: text, wakeWord: "benson", lexicon: english),
                .none,
                "\"\(text)\" is a mention, not an address"
            )
        }
    }

    func testDormantWakeAcceptsDirectAddress() {
        let cases: [(String, String)] = [
            ("Benson", ""),
            ("Benson open YouTube", "open YouTube"),
            ("Benson, what time is it", "what time is it"),
            ("hey Benson, scroll down", "scroll down"),
            ("okay Benson open my mail", "open my mail"),
            ("um Benson", ""),
            ("Thanks. Benson, close the tab", "close the tab"),
            ("see you at five Benson open YouTube", "open YouTube"),
            ("alright so Benson could you pause that", "could you pause that")
        ]
        for (text, command) in cases {
            XCTAssertEqual(
                WakeAndSTTManager.classifyDormantWake(in: text, wakeWord: "benson", lexicon: english),
                .direct(command: command),
                "\"\(text)\""
            )
        }
    }

    func testAmbiguousBareWakeIsDeferredNotFired() {
        // "hey" misheard as "a": wake only if nothing follows.
        XCTAssertEqual(WakeAndSTTManager.classifyDormantWake(in: "a Benson", wakeWord: "benson", lexicon: english), .ambiguousBare)
        // Once more words arrive it resolves one way or the other.
        XCTAssertEqual(WakeAndSTTManager.classifyDormantWake(in: "a Benson burner", wakeWord: "benson", lexicon: english), .none)
        XCTAssertEqual(
            WakeAndSTTManager.classifyDormantWake(in: "a Benson open Safari", wakeWord: "benson", lexicon: english),
            .direct(command: "open Safari")
        )
        // One stray word before a bare wake is also deferred; a title never is.
        XCTAssertEqual(WakeAndSTTManager.classifyDormantWake(in: "it Benson", wakeWord: "benson", lexicon: english), .ambiguousBare)
        XCTAssertEqual(WakeAndSTTManager.classifyDormantWake(in: "Detective Benson", wakeWord: "benson", lexicon: english), .none)
    }

    func testHeyBensonWakePhrase() {
        XCTAssertEqual(
            WakeAndSTTManager.classifyDormantWake(in: "hey Benson open Notes", wakeWord: "hey benson", lexicon: english),
            .direct(command: "open Notes")
        )
        XCTAssertEqual(
            WakeAndSTTManager.classifyDormantWake(in: "Hay Bensen, open Notes", wakeWord: "hey benson", lexicon: english),
            .direct(command: "open Notes"),
            "Common spellings of both words still match"
        )
        // With the two-word phrase selected, the bare name no longer wakes.
        XCTAssertEqual(WakeAndSTTManager.classifyDormantWake(in: "Benson open Notes", wakeWord: "hey benson", lexicon: english), .none)
        XCTAssertEqual(WakeAndSTTManager.classifyDormantWake(in: "I said hey to Benson", wakeWord: "hey benson", lexicon: english), .none)

        // Leading wake phrase strips cleanly for stop and sleep parsing.
        XCTAssertEqual(WakeAndSTTManager.stripLeadingWakeWord(in: "hey benson stop", wakeWord: "hey benson"), "stop")
        XCTAssertTrue(WakeAndSTTManager.isExplicitStopIntent("hey benson stop", wakeWord: "hey benson"))
        XCTAssertTrue(WakeAndSTTManager.isDirectSleepCommand("hey benson go to sleep", wakeWord: "hey benson"))
        // The recognizer is biased toward the name only, not the greeting.
        XCTAssertEqual(WakeAndSTTManager.wakeBiasPhrase(for: "hey benson", lexicon: english), "benson")
        XCTAssertEqual(WakeAndSTTManager.wakeBiasPhrase(for: "Benson", lexicon: english), "Benson")
    }

    func testExistingWakeExtractionStillWorks() {
        // The non-dormant extraction keeps its behavior, including the legacy fallback.
        XCTAssertEqual(WakeAndSTTManager.extractAfterWakeWord(in: "Benson, open X", wakeWord: "benson"), "open X")
        XCTAssertNil(WakeAndSTTManager.extractAfterWakeWord(in: "the Benson team", wakeWord: "benson", requireDirectAddress: true))
        XCTAssertNotNil(WakeAndSTTManager.extractAfterWakeWord(in: "the Benson team", wakeWord: "benson"))
    }

    // MARK: - Endpointing (voice Bugs 4 and 10)

    func testDeicticCommandsNoLongerWaitTwoSeconds() {
        let earlybird = VoiceEndpointPolicy.Context(usingEarlybird: true)
        XCTAssertEqual(VoiceEndpointPolicy.targetSilenceMs(for: "what is this", context: earlybird, lexicon: english), 540)
        XCTAssertEqual(VoiceEndpointPolicy.targetSilenceMs(for: "can you explain that", context: earlybird, lexicon: english), 460)
        XCTAssertLessThan(VoiceEndpointPolicy.targetSilenceMs(for: "summarize this", context: earlybird, lexicon: english), 1000)
        // Real mid-thought endings still get the long wait.
        XCTAssertEqual(VoiceEndpointPolicy.targetSilenceMs(for: "send a message to", context: earlybird, lexicon: english), 2200)
        // Fallback timers follow the same list.
        XCTAssertEqual(WakeAndSTTManager.recommendedSilenceMs(for: "what is this"), 1100)
        XCTAssertEqual(WakeAndSTTManager.recommendedSilenceMs(for: "open youtube and"), 2500)
        XCTAssertEqual(WakeAndSTTManager.recommendedSilenceMs(for: "open the quarterly report now"), 850)
    }

    func testCompleteInstantCommandsCommitFast() {
        let instant = ["open YouTube", "Open Slack.", "new tab", "next tab", "go to GitHub", "switch to Safari", "please open youtube", "volume up", "pause video"]
        for text in instant {
            XCTAssertTrue(VoiceEndpointPolicy.isCompleteInstantCommand(text, lexicon: english), text)
        }
        // Destructive, unknown or unfinished commands never take the fast path.
        let notInstant = ["close Slack", "quit Safari", "delete that", "open", "open the", "open reports", "undo", "go back", "copy", "if I say open youtube"]
        for text in notInstant {
            XCTAssertFalse(VoiceEndpointPolicy.isCompleteInstantCommand(text, lexicon: english), text)
        }
        let earlybird = VoiceEndpointPolicy.Context(usingEarlybird: true)
        XCTAssertEqual(VoiceEndpointPolicy.targetSilenceMs(for: "open YouTube", context: earlybird, lexicon: english), 300)
        XCTAssertEqual(VoiceEndpointPolicy.targetSilenceMs(for: "close Slack", context: earlybird, lexicon: english), 700)
        // Steering, dictation and live scroll keep their own timings.
        XCTAssertEqual(
            VoiceEndpointPolicy.targetSilenceMs(for: "open YouTube", context: .init(usingEarlybird: true, isSteering: true), lexicon: english),
            620
        )
        XCTAssertEqual(
            VoiceEndpointPolicy.targetSilenceMs(for: "scroll down", context: .init(usingEarlybird: true, isPureLiveScroll: true), lexicon: english),
            240
        )
        XCTAssertEqual(
            VoiceEndpointPolicy.targetSilenceMs(for: "type hello there", context: .init(usingEarlybird: false, isLiveDictating: true), lexicon: english),
            720
        )
    }

    // MARK: - Short answers (voice Bug 3)

    func testShortAnswersPassOnlyWhileAQuestionIsShowing() {
        for answer in ["yes", "no", "okay", "ok", "yeah", "nope", "sure", "the second one", "yes please"] {
            XCTAssertTrue(ShortAnswerWindow.isShortAnswer(answer, lexicon: english), answer)
            XCTAssertFalse(
                WakeAndSTTManager.isTrivialOpenSessionNoise(answer, wakeWord: "benson", allowShortAnswers: true),
                "\(answer) answers a question"
            )
        }
        for noise in ["yes", "no", "okay", "um", "uh"] {
            XCTAssertTrue(WakeAndSTTManager.isTrivialOpenSessionNoise(noise, wakeWord: "benson", allowShortAnswers: false), noise)
        }
        // Fillers stay noise even while a question is showing.
        XCTAssertTrue(WakeAndSTTManager.isTrivialOpenSessionNoise("um", wakeWord: "benson", allowShortAnswers: true))
        XCTAssertFalse(ShortAnswerWindow.isShortAnswer("um", lexicon: english))
        XCTAssertFalse(ShortAnswerWindow.isShortAnswer("yes I think we should leave now", lexicon: english))
    }

    func testShortAnswerWindowOpensAndExpires() {
        ShortAnswerWindow.close()
        XCTAssertFalse(ShortAnswerWindow.isOpen(now: 100))
        XCTAssertTrue(ShortAnswerWindow.replyInvitesAnswer("Which one, the first or the second?"))
        XCTAssertFalse(ShortAnswerWindow.replyInvitesAnswer("Opened YouTube."))

        ShortAnswerWindow.open(forSeconds: 20, now: 100)
        XCTAssertTrue(ShortAnswerWindow.isOpen(now: 110))
        XCTAssertFalse(ShortAnswerWindow.isOpen(now: 121))
        ShortAnswerWindow.open(forSeconds: 20, now: 100)
        ShortAnswerWindow.close()
        XCTAssertFalse(ShortAnswerWindow.isOpen(now: 101))
    }

    // MARK: - Local addressee check (F2)

    func testAddresseeCheckIsConservative() {
        let addressed = [
            "open my calendar", "scroll down", "can you summarize this page", "please close that tab",
            "what is this", "okay so open mail", "yeah so can you open that", "new tab", "what time is it"
        ]
        for text in addressed {
            XCTAssertEqual(OpenMicAddressee.assess(text, lexicon: english), .addressed, text)
        }
        let chatter = [
            "I think we should leave around six", "did you see the game last night", "she said it moved to Friday",
            "we're going to be late again", "you know what I mean", "he was really annoyed about it",
            "thanks", "how are you doing today", "good morning"
        ]
        for text in chatter {
            XCTAssertEqual(OpenMicAddressee.assess(text, lexicon: english), .sideChatter, text)
        }
        // Anything in between stays unclear and is still handed to the agent when idle.
        let unclear = ["the blue one", "no the other one", "how do I export this as a PDF", "weather tomorrow", "I want to open the report"]
        for text in unclear {
            XCTAssertNotEqual(OpenMicAddressee.assess(text, lexicon: english), .sideChatter, text)
        }
    }

    func testOpenMicCommandFilterAndSteeringGate() {
        XCTAssertTrue(WakeAndSTTManager.shouldDropOpenMicCommand("I think we should leave", filterEnabled: true, answerWindowOpen: false))
        XCTAssertFalse(WakeAndSTTManager.shouldDropOpenMicCommand("I think we should leave", filterEnabled: false, answerWindowOpen: false))
        XCTAssertFalse(WakeAndSTTManager.shouldDropOpenMicCommand("open mail", filterEnabled: true, answerWindowOpen: false))
        // A short answer is never filtered while a question is showing.
        XCTAssertFalse(WakeAndSTTManager.shouldDropOpenMicCommand("yes", filterEnabled: true, answerWindowOpen: true))
        XCTAssertFalse(WakeAndSTTManager.shouldDropOpenMicCommand("no thanks", filterEnabled: true, answerWindowOpen: true))

        // Steering halts a running job, so it needs a command or a clear correction.
        XCTAssertTrue(OpenMicAddressee.allowsSteering("use Safari instead", lexicon: english))
        XCTAssertTrue(OpenMicAddressee.allowsSteering("no the other one", lexicon: english))
        XCTAssertTrue(OpenMicAddressee.allowsSteering("wait", lexicon: english))
        XCTAssertTrue(OpenMicAddressee.allowsSteering("actually no, click on that video in the top left", lexicon: english))
        XCTAssertTrue(OpenMicAddressee.allowsSteering("About actually click on that okay, no more thinking tonight video.", lexicon: english))
        XCTAssertEqual(OpenMicAddressee.assess("No, I meant X quick.", lexicon: english), .addressed)
        XCTAssertFalse(OpenMicAddressee.allowsSteering("I think the pizza is here", lexicon: english))
        XCTAssertFalse(OpenMicAddressee.allowsSteering("the weather looks nice today outside", lexicon: english))
        XCTAssertFalse(OpenMicAddressee.allowsSteering("did you feed the dog", lexicon: english))

        // Open-mic visual Listening orb promotes immediately for clear commands, never for side talk.
        XCTAssertTrue(OpenMicAddressee.shouldShowListeningOrb("Click play", shortAnswerWindowOpen: false, lexicon: english))
        XCTAssertTrue(OpenMicAddressee.shouldShowListeningOrb("Great. Can you take me to X?", shortAnswerWindowOpen: false, lexicon: english))
        XCTAssertTrue(OpenMicAddressee.shouldShowListeningOrb("Close that other tab", shortAnswerWindowOpen: false, lexicon: english))
        XCTAssertTrue(OpenMicAddressee.shouldShowListeningOrb("Right click that", shortAnswerWindowOpen: false, lexicon: english))
        XCTAssertTrue(OpenMicAddressee.shouldShowListeningOrb("yes", shortAnswerWindowOpen: true, lexicon: english))
        XCTAssertFalse(OpenMicAddressee.shouldShowListeningOrb("Click", shortAnswerWindowOpen: false, lexicon: english))
        XCTAssertFalse(OpenMicAddressee.shouldShowListeningOrb("Right, so today we are", shortAnswerWindowOpen: false, lexicon: english))
        XCTAssertFalse(OpenMicAddressee.shouldShowListeningOrb("I think we should leave", shortAnswerWindowOpen: false, lexicon: english))
        XCTAssertFalse(OpenMicAddressee.shouldShowListeningOrb("yes", shortAnswerWindowOpen: false, lexicon: english))
    }

    // MARK: - Voice ID gating (F2)

    func testVoiceIDCoversShortUtterancesOnceEnrolled() {
        // Short open-mic commands are verified (the old policy skipped everything under 1.2 s).
        XCTAssertTrue(SpeakerVerifierController.shouldEnforceOpenMic(clipSeconds: 0.6, isPTT: false, isManual: false, isStop: false))
        XCTAssertTrue(SpeakerVerifierController.shouldEnforceOpenMic(clipSeconds: 3.0, isPTT: false, isManual: false, isStop: false))
        // Too short to embed at all.
        XCTAssertFalse(SpeakerVerifierController.shouldEnforceOpenMic(clipSeconds: 0.3, isPTT: false, isManual: false, isStop: false))
        // Physical triggers and "stop" are exempt.
        XCTAssertFalse(SpeakerVerifierController.shouldEnforceOpenMic(clipSeconds: 2.0, isPTT: true, isManual: false, isStop: false))
        XCTAssertFalse(SpeakerVerifierController.shouldEnforceOpenMic(clipSeconds: 2.0, isPTT: false, isManual: true, isStop: false))
        XCTAssertFalse(SpeakerVerifierController.shouldEnforceOpenMic(clipSeconds: 2.0, isPTT: false, isManual: false, isStop: true))
        XCTAssertFalse(SpeakerVerifierController.shouldEnforceOpenMic(clipSeconds: .nan, isPTT: false, isManual: false, isStop: false))

        // Short clips get a slightly lower bar; long clips keep the configured threshold.
        let base = SpeakerVerifierController.defaultSimilarityThreshold
        XCTAssertEqual(SpeakerVerifierController.acceptanceThreshold(base: base, clipSeconds: 2.0), base)
        XCTAssertEqual(
            SpeakerVerifierController.acceptanceThreshold(base: base, clipSeconds: 0.7),
            base - SpeakerVerifierController.shortClipThresholdRelief,
            accuracy: 0.0001
        )
        XCTAssertGreaterThanOrEqual(SpeakerVerifierController.acceptanceThreshold(base: 0.2, clipSeconds: 0.7), 0.30)
    }

    // MARK: - Stage timings (F5, voice Bug 9)

    func testStageTimingRecorderMeasuresFromEndOfSpeech() {
        final class Clock: @unchecked Sendable {
            var t: Double = 1_000
        }
        let clock = Clock()
        let recorder = StageTimingRecorder(persistURL: nil, now: { clock.t })

        // Speech ended 460 ms before commit: the endpoint wait is part of the measurement.
        recorder.beginTurn(source: "wake", wordCount: 5, silenceMsAlreadyElapsed: 460)
        recorder.mark(.commit)
        XCTAssertFalse(recorder.hasDispatchedTurn)
        // Model output before dispatch belongs to an earlier task and is ignored.
        recorder.mark(.firstToken)

        clock.t += 0.095
        recorder.mark(.sttDone, backend: "Parakeet", wordCount: 6)
        recorder.mark(.dispatch)
        XCTAssertTrue(recorder.hasDispatchedTurn)
        clock.t += 0.400
        recorder.mark(.firstToken)
        clock.t += 0.050
        recorder.mark(.firstToken) // Only the first occurrence counts.
        clock.t += 0.150
        recorder.mark(.firstAction)
        clock.t += 1.0
        let finished = recorder.finishTurn()

        XCTAssertEqual(finished?.commitMs, 460)
        XCTAssertEqual(finished?.sttDoneMs, 555)
        XCTAssertEqual(finished?.dispatchMs, 555)
        XCTAssertEqual(finished?.firstTokenMs, 955)
        XCTAssertEqual(finished?.firstActionMs, 1155)
        XCTAssertEqual(finished?.doneMs, 2155)
        XCTAssertEqual(finished?.sttBackend, "Parakeet")
        XCTAssertEqual(finished?.wordCount, 6)
        XCTAssertEqual(recorder.latest, finished)
        XCTAssertFalse(recorder.hasDispatchedTurn)

        let line = StageTimingRecorder.summaryLine(try! XCTUnwrap(finished))
        XCTAssertEqual(line, "wake 6w: commit 460 ms, STT 555 ms (Parakeet), first token 955 ms, first action 1.2 s, done 2.2 s")

        // A turn that never reached the agent is not recorded.
        recorder.beginTurn(source: "open", wordCount: 1)
        recorder.mark(.commit)
        XCTAssertNil(recorder.finishTurn())
        recorder.discardActiveTurn()
        XCTAssertEqual(recorder.recent().count, 1)

        // History is bounded.
        for _ in 0..<(StageTimingRecorder.maxHistory + 10) {
            recorder.beginTurn(source: "typed", wordCount: 2)
            recorder.mark(.dispatch)
            clock.t += 0.2
            recorder.finishTurn()
        }
        XCTAssertEqual(recorder.recent().count, StageTimingRecorder.maxHistory)
        let stats = StageTimingRecorder.percentiles(recorder.recent(), stage: .done)
        XCTAssertEqual(stats?.p50, 200)
        XCTAssertEqual(StageTimingRecorder.summaryLine(recorder.recent()[0]), "typed 2w: done 200 ms")
    }

    func testStageTimingsPersistAsOwnerOnlyJSONLines() throws {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("benson-timings-\(UUID().uuidString)")
        let url = dir.appendingPathComponent("stage-timings.jsonl")
        defer { try? FileManager.default.removeItem(at: dir) }
        let recorder = StageTimingRecorder(persistURL: url)
        recorder.beginTurn(source: "wake", wordCount: 3)
        recorder.mark(.commit)
        recorder.mark(.dispatch)
        XCTAssertNotNil(recorder.finishTurn())

        // The write is asynchronous on a utility queue.
        let deadline = Date().addingTimeInterval(3)
        while !FileManager.default.fileExists(atPath: url.path), Date() < deadline {
            Thread.sleep(forTimeInterval: 0.02)
        }
        let text = try String(contentsOf: url, encoding: .utf8)
        let lines = text.split(whereSeparator: \.isNewline)
        XCTAssertEqual(lines.count, 1)
        XCTAssertTrue(text.contains("\"source\":\"wake\""))
        XCTAssertFalse(text.contains("command"), "Only counts and timings are stored, never the command text")
        let perms = try FileManager.default.attributesOfItem(atPath: url.path)[.posixPermissions] as? NSNumber
        XCTAssertEqual(perms?.intValue, 0o600)
    }

    // MARK: - Spoken replies (F6)

    func testSentenceChunkerStreamsCompleteSentencesOnly() {
        var chunker = StreamingSentenceChunker()
        XCTAssertEqual(chunker.feed("The total is 3."), [], "A terminator at the very end may still continue (3.5)")
        XCTAssertEqual(chunker.feed("The total is 3.5 dollars. It"), ["The total is 3.5 dollars."])
        XCTAssertEqual(chunker.feed("The total is 3.5 dollars. It was charged on Friday! Anything"), ["It was charged on Friday!"])
        XCTAssertEqual(chunker.finish("The total is 3.5 dollars. It was charged on Friday! Anything else?"), ["Anything else?"])

        // Very short sentences are merged into the next one rather than spoken alone.
        var short = StreamingSentenceChunker()
        XCTAssertEqual(short.feed("OK. "), [])
        XCTAssertEqual(short.feed("OK. Opening the report now. "), ["OK. Opening the report now."])

        // A reply that never streamed is spoken whole.
        var whole = StreamingSentenceChunker()
        XCTAssertEqual(whole.finish("Done."), ["Done."])

        // If the final text no longer starts with what was spoken, nothing is repeated.
        var rewritten = StreamingSentenceChunker()
        XCTAssertEqual(rewritten.feed("First sentence here. Second"), ["First sentence here."])
        XCTAssertEqual(rewritten.finish("Completely different final text."), [])

        XCTAssertEqual(
            StreamingSentenceChunker.splitSentences("One is here. Two is here.\nThree is here"),
            ["One is here.", "Two is here.", "Three is here"]
        )
    }

    func testSelectedVoiceAlwaysResolvesToAnEngine() {
        let none: (DarianVoiceChoice) -> Bool = { _ in false }
        let onlyNano: (DarianVoiceChoice) -> Bool = { $0 == .nano }

        XCTAssertEqual(DarianTTSPlayer.resolvedEngine(for: .off, isDarianInstalled: none), .silent)
        XCTAssertEqual(DarianTTSPlayer.resolvedEngine(for: .system, isDarianInstalled: none), .systemVoice)
        // Release builds ship no Darian binaries: every Darian choice falls back to the system voice.
        for choice in [DarianVoiceChoice.pico, .nano, .clear] {
            XCTAssertEqual(DarianTTSPlayer.resolvedEngine(for: choice, isDarianInstalled: none), .systemVoice)
        }
        XCTAssertEqual(DarianTTSPlayer.resolvedEngine(for: .nano, isDarianInstalled: onlyNano), .darian(.nano))
        XCTAssertEqual(DarianTTSPlayer.resolvedEngine(for: .clear, isDarianInstalled: onlyNano), .systemVoice)

        // "voice on" picks something that can actually speak.
        XCTAssertEqual(DarianTTSPlayer.bestAvailableVoice(isDarianInstalled: none), .system)
        XCTAssertEqual(DarianTTSPlayer.bestAvailableVoice(isDarianInstalled: onlyNano), .nano)
        XCTAssertTrue(DarianTTSPlayer.isInstalled(.system))
        XCTAssertTrue(DarianTTSPlayer.isInstalled(.off))
    }

    func testSpeakableSentencesAreCleanedAndBounded() {
        let sentences = DarianTTSPlayer.speakableSentences("**Done.** I opened the report at https://example.com/x for you. Anything else?")
        XCTAssertEqual(sentences.count, 2)
        XCTAssertFalse(sentences.joined().contains("http"))
        XCTAssertFalse(sentences.joined().contains("*"))

        let long = Array(repeating: "This sentence is exactly forty characters.", count: 40).joined(separator: " ")
        let bounded = DarianTTSPlayer.speakableSentences(long)
        let total = bounded.reduce(0) { $0 + $1.count }
        XCTAssertGreaterThan(total, 360, "The streaming queue speaks more than the old single-utterance cap")
        XCTAssertLessThan(total, DarianTTSPlayer.maxSpokenCharsPerReply + 60)
        XCTAssertTrue(bounded.allSatisfy { $0.hasSuffix(".") }, "The budget stops at a sentence boundary")
        XCTAssertEqual(DarianTTSPlayer.speakableSentences("  "), [])
    }

    func testSystemVoicePickerPrefersBetterVoicesForTheUsersLanguage() {
        typealias Candidate = SystemVoiceSpeaker.VoiceCandidate
        let voices = [
            Candidate(identifier: "com.apple.speech.synthesis.voice.BadNews", language: "en-US", quality: 1),
            Candidate(identifier: "com.apple.voice.compact.en-US.Samantha", language: "en-US", quality: 1),
            Candidate(identifier: "com.apple.voice.enhanced.en-GB.Daniel", language: "en-GB", quality: 2),
            Candidate(identifier: "com.apple.voice.premium.en-US.Zoe", language: "en-US", quality: 3),
            Candidate(identifier: "com.apple.voice.compact.fr-FR.Thomas", language: "fr-FR", quality: 1)
        ]
        XCTAssertEqual(SystemVoiceSpeaker.pickVoiceIdentifier(from: voices, preferredLanguage: "en-US"), "com.apple.voice.premium.en-US.Zoe")
        // Exact region beats a higher-quality voice from another region.
        XCTAssertEqual(SystemVoiceSpeaker.pickVoiceIdentifier(from: voices, preferredLanguage: "en-GB"), "com.apple.voice.enhanced.en-GB.Daniel")
        XCTAssertEqual(SystemVoiceSpeaker.pickVoiceIdentifier(from: voices, preferredLanguage: "fr_CA"), "com.apple.voice.compact.fr-FR.Thomas")
        XCTAssertNil(SystemVoiceSpeaker.pickVoiceIdentifier(from: voices, preferredLanguage: "ja-JP"))
        // Novelty voices are never chosen, even when nothing else matches the language.
        let noveltyOnly = [Candidate(identifier: "com.apple.speech.synthesis.voice.Bells", language: "en-US", quality: 1)]
        XCTAssertNil(SystemVoiceSpeaker.pickVoiceIdentifier(from: noveltyOnly, preferredLanguage: "en-US"))
    }

    // MARK: - Echo-cancellation reconfiguration race (voice Bug 1)

    func testConfigurationChangeEchoFromOwnToggleIsIgnored() {
        let debounce = WakeAndSTTManager.selfReconfigureDebounceSeconds
        // The notification lands after the toggle finished: the old boolean is already false.
        XCTAssertTrue(WakeAndSTTManager.shouldIgnoreConfigurationChange(
            now: 100.25, lastSelfReconfigureAt: 100.0, engineRunning: true, isReconfiguring: false
        ))
        XCTAssertTrue(WakeAndSTTManager.shouldIgnoreConfigurationChange(
            now: 50, lastSelfReconfigureAt: 0, engineRunning: false, isReconfiguring: true
        ))
        // A real route change later on is handled.
        XCTAssertFalse(WakeAndSTTManager.shouldIgnoreConfigurationChange(
            now: 100.0 + debounce + 0.1, lastSelfReconfigureAt: 100.0, engineRunning: true, isReconfiguring: false
        ))
        // If our own toggle left the engine stopped, the rebuild must still run.
        XCTAssertFalse(WakeAndSTTManager.shouldIgnoreConfigurationChange(
            now: 100.25, lastSelfReconfigureAt: 100.0, engineRunning: false, isReconfiguring: false
        ))
        XCTAssertFalse(WakeAndSTTManager.shouldIgnoreConfigurationChange(
            now: 100.25, lastSelfReconfigureAt: 0, engineRunning: true, isReconfiguring: false
        ))
    }

    // MARK: - Always-on hygiene (F8)

    func testInputDeviceResolution() {
        let builtIn = AudioInputDeviceInfo(deviceID: 10, uid: "BuiltInMic", name: "MacBook Pro Microphone", isBuiltIn: true, isBluetooth: false)
        let airpods = AudioInputDeviceInfo(deviceID: 11, uid: "AirPods-In", name: "AirPods Pro", isBuiltIn: false, isBluetooth: true)
        let usb = AudioInputDeviceInfo(deviceID: 12, uid: "USB-Mic", name: "Studio Mic", isBuiltIn: false, isBluetooth: false)
        let all = [builtIn, airpods, usb]

        // Nothing configured: follow macOS, exactly as before.
        XCTAssertEqual(
            AudioInputDevices.resolve(devices: all, preferredUID: "", preferBuiltInWithBluetooth: false, outputIsBluetooth: true, defaultInputUID: "AirPods-In"),
            .followSystemDefault
        )
        // A picked device wins.
        XCTAssertEqual(
            AudioInputDevices.resolve(devices: all, preferredUID: "USB-Mic", preferBuiltInWithBluetooth: true, outputIsBluetooth: true, defaultInputUID: "AirPods-In"),
            .use(usb)
        )
        // Bluetooth output (or input) with the preference on: built-in mic.
        XCTAssertEqual(
            AudioInputDevices.resolve(devices: all, preferredUID: "", preferBuiltInWithBluetooth: true, outputIsBluetooth: true, defaultInputUID: "BuiltInMic"),
            .use(builtIn)
        )
        XCTAssertEqual(
            AudioInputDevices.resolve(devices: all, preferredUID: "", preferBuiltInWithBluetooth: true, outputIsBluetooth: false, defaultInputUID: "AirPods-In"),
            .use(builtIn)
        )
        // No Bluetooth involved: leave it alone.
        XCTAssertEqual(
            AudioInputDevices.resolve(devices: all, preferredUID: "", preferBuiltInWithBluetooth: true, outputIsBluetooth: false, defaultInputUID: "USB-Mic"),
            .followSystemDefault
        )
        // A picked device that is unplugged falls back instead of failing; so does a missing built-in mic (lid closed).
        XCTAssertEqual(
            AudioInputDevices.resolve(devices: [builtIn], preferredUID: "USB-Mic", preferBuiltInWithBluetooth: false, outputIsBluetooth: false, defaultInputUID: "BuiltInMic"),
            .followSystemDefault
        )
        XCTAssertEqual(
            AudioInputDevices.resolve(devices: [airpods], preferredUID: "", preferBuiltInWithBluetooth: true, outputIsBluetooth: true, defaultInputUID: "AirPods-In"),
            .followSystemDefault
        )
    }

    func testMediaThroughSpeakersDecision() {
        XCTAssertTrue(SystemMediaActivity.isAudibleThroughSpeakers(outputRunning: true, outputIsHeadphones: false, outputVolume: 0.5, outputMuted: false))
        XCTAssertTrue(SystemMediaActivity.isAudibleThroughSpeakers(outputRunning: true, outputIsHeadphones: false, outputVolume: nil, outputMuted: false))
        XCTAssertFalse(SystemMediaActivity.isAudibleThroughSpeakers(outputRunning: false, outputIsHeadphones: false, outputVolume: 0.5, outputMuted: false))
        XCTAssertFalse(SystemMediaActivity.isAudibleThroughSpeakers(outputRunning: true, outputIsHeadphones: true, outputVolume: 0.9, outputMuted: false))
        XCTAssertFalse(SystemMediaActivity.isAudibleThroughSpeakers(outputRunning: true, outputIsHeadphones: false, outputVolume: 0.9, outputMuted: true))
        XCTAssertFalse(SystemMediaActivity.isAudibleThroughSpeakers(outputRunning: true, outputIsHeadphones: false, outputVolume: 0.02, outputMuted: false))
    }

    func testPowerPolicyEasesOffUnderConstraint() {
        let normal = VoicePowerPolicy(lowPowerMode: false, thermalPressure: false)
        XCTAssertFalse(normal.isConstrained)
        XCTAssertEqual(normal.parakeetLingerSeconds, VoicePowerPolicy.defaultParakeetLingerSeconds)
        XCTAssertEqual(normal.openSessionIdleSeconds(base: 60), 60)
        XCTAssertEqual(normal.summary, "normal")

        let lowPower = VoicePowerPolicy(lowPowerMode: true, thermalPressure: false)
        XCTAssertTrue(lowPower.isConstrained)
        XCTAssertEqual(lowPower.parakeetLingerSeconds, 0)
        XCTAssertEqual(lowPower.openSessionIdleSeconds(base: 60), 30)
        XCTAssertEqual(lowPower.openSessionIdleSeconds(base: 30), 20)

        let hot = VoicePowerPolicy(lowPowerMode: false, thermalPressure: true)
        XCTAssertTrue(hot.isConstrained)
        XCTAssertTrue(hot.summary.contains("thermal"))
    }

    // MARK: - Shortcuts (voice Bug 7)

    func testShortcutFuzzyMatchingIsConservative() throws {
        let tempURL = FileManager.default.temporaryDirectory.appendingPathComponent("benson-shortcuts-\(UUID().uuidString).md")
        defer { try? FileManager.default.removeItem(at: tempURL) }
        let store = JarvisShortcutStore(fileURL: tempURL)
        XCTAssertNotNil(store.save(trigger: "morning setup", action: "open Slack; open Calendar", wakeWord: "benson"))
        XCTAssertNotNil(store.save(trigger: "focus mode", action: "close Slack", wakeWord: "benson"))

        // Exact still wins.
        XCTAssertEqual(store.lookup(command: "morning setup")?.action, "open Slack; open Calendar")
        // The recognizer splits or joins words, and adds punctuation.
        XCTAssertEqual(store.lookup(command: "morning set up")?.trigger, "morning setup")
        XCTAssertEqual(store.lookup(command: "Morning set-up.")?.trigger, "morning setup")
        XCTAssertEqual(store.lookup(command: "focusmode")?.trigger, "focus mode")
        // Same-sounding spelling of one word.
        XCTAssertEqual(store.lookup(command: "focus mood")?.trigger, "focus mode")

        // Ordinary commands and near-but-different phrases never run a shortcut.
        XCTAssertNil(store.lookup(command: "open Slack"))
        XCTAssertNil(store.lookup(command: "morning"))
        XCTAssertNil(store.lookup(command: "evening setup"))
        XCTAssertNil(store.lookup(command: "focus"))
        XCTAssertNil(store.lookup(command: "morning setup please open mail"))

        // Two shortcuts that both fit: no guess.
        XCTAssertNotNil(store.save(trigger: "morning set up", action: "open Music", wakeWord: "benson"))
        XCTAssertNil(store.lookup(command: "morning set-up"))
        XCTAssertEqual(store.lookup(command: "morning setup")?.action, "open Slack; open Calendar", "Exact matches are unaffected")
        XCTAssertEqual(store.lookup(command: "morning set up")?.action, "open Music")
    }

    func testShortcutSaveParsingHandlesSpokenForms() {
        XCTAssertEqual(
            JarvisShortcutStore.parseVoiceCommand("When I say, good morning, open Mail"),
            .save(trigger: "good morning", action: "open Mail")
        )
        // The earliest separator wins, so a later "then" stays inside the action as a step break.
        XCTAssertEqual(
            JarvisShortcutStore.parseVoiceCommand("when I say wrap up, close Slack then quit Mail and then lock the screen"),
            .save(trigger: "wrap up", action: "close Slack; quit Mail; lock the screen")
        )
        // No punctuation at all: the action starts at the first action verb.
        XCTAssertEqual(
            JarvisShortcutStore.parseVoiceCommand("when i say play time open spotify"),
            .save(trigger: "play time", action: "open spotify")
        )
        // "when I say" must be a whole lead, not a prefix of another word.
        XCTAssertNil(JarvisShortcutStore.parseVoiceCommand("when I sayonara open mail"))
        XCTAssertNil(JarvisShortcutStore.parseVoiceCommand("when I say"))
        XCTAssertNil(JarvisShortcutStore.parseVoiceCommand("when I say hello"))
    }
}
