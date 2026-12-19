import Foundation
import XCTest
@testable import JarvisCore

/// Taking the mouse pauses the task instead of killing it.
final class AgentCorePauseTests: XCTestCase {

    func testContinueStyleCommandsResume() {
        for phrase in ["continue", "Continue.", "resume", "keep going", "go ahead", "carry on", "proceed",
                       "ok continue", "okay, keep going please", "Benson, continue", "yes go on",
                       "continue where you left off", "you can continue now"] {
            XCTAssertTrue(PausePolicy.isResumeCommand(phrase, wakeWord: "benson"), phrase)
        }
        // A custom wake word is stripped the same way.
        XCTAssertTrue(PausePolicy.isResumeCommand("Friday, resume", wakeWord: "Friday"))
    }

    func testMultiWordCustomWakeWordsAreStrippedInResumeCommand() {
        XCTAssertTrue(PausePolicy.isResumeCommand("Hey Friday, continue", wakeWord: "hey friday"))
        XCTAssertTrue(PausePolicy.isResumeCommand("hey friday keep going please", wakeWord: "Hey Friday"))
        XCTAssertTrue(PausePolicy.isResumeCommand("Friday, resume", wakeWord: "hey friday"))
        XCTAssertTrue(PausePolicy.isResumeCommand("My computer, carry on", wakeWord: "my computer"))
        XCTAssertTrue(PausePolicy.isResumeCommand("ok, hey friday, proceed", wakeWord: "hey friday"))
        XCTAssertFalse(PausePolicy.isResumeCommand("hey friday", wakeWord: "hey friday"))
        XCTAssertFalse(PausePolicy.isResumeCommand("hey friday, go ahead and delete it", wakeWord: "hey friday"))
    }

    func testRealInstructionsAreNotMistakenForResume() {
        for phrase in ["continue to the next page and export it", "open Spotify", "stop", "wait",
                       "resume the download in Safari and then quit", "what are you doing", "",
                       "continue reading the second article", "go ahead and delete it"] {
            XCTAssertFalse(PausePolicy.isResumeCommand(phrase, wakeWord: "benson"), phrase)
        }
    }

    func testStepsSkippedByAPauseAreReportedAsNotExecuted() {
        let lines = PausePolicy.notExecutedLines(for: [
            ActionStep(op: "type_text", text: "hello"),
            ActionStep(op: "key", key: "return")
        ])
        XCTAssertEqual(lines, [
            "ERR type_text: not executed: paused because the user took the mouse",
            "ERR key: not executed: paused because the user took the mouse"
        ])
    }

    func testPausedLabelIsInThePillVocabularyAndHasNoEmDash() {
        XCTAssertEqual(PausePolicy.pausedStatusLabel, "Paused, you moved the mouse")
        XCTAssertTrue(StatusPillController.allowedActingLabels.contains(PausePolicy.pausedStatusLabel))
        XCTAssertEqual(
            StatusPillController.resolvedStatusTitle(
                phase: .acting,
                liveStatusText: PausePolicy.pausedStatusLabel,
                isScreenRecording: false,
                recordingCountdown: nil,
                isGuideActive: false,
                guideProgressLabel: ""
            ),
            "Paused, you moved the mouse"
        )
        XCTAssertFalse(PausePolicy.pausedStatusLabel.contains("\u{2014}"))
        XCTAssertFalse(PausePolicy.resumeNote.contains("\u{2014}"))
        XCTAssertGreaterThanOrEqual(PausePolicy.expirySeconds, 60)
    }

    @MainActor
    func testPauseWithNoRunningTaskDoesNothingAndResumeIsSafe() {
        // No task is running in tests: taking the mouse must not leave a paused state behind.
        let orchestrator = JarvisOrchestrator.shared
        XCTAssertFalse(orchestrator.hasRunningTask)
        orchestrator.pauseForUserTakeover()
        XCTAssertFalse(orchestrator.isPausedByUser)
        XCTAssertFalse(AppState.shared.pausedByUserTakeover)
        orchestrator.resumeFromUserPause()
        XCTAssertFalse(orchestrator.isPausedByUser)
    }

    func testPromptAsksForProofAfterAChange() {
        XCTAssertTrue(JarvisPrompts.systemPrompt.contains("set `expect` to visible text that proves it worked"))
        XCTAssertLessThan(JarvisPrompts.systemPrompt.count, 2500)
    }
}
