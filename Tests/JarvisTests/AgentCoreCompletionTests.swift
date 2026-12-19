import Foundation
import XCTest
@testable import JarvisCore

/// Done is shown first; a finished task is then checked once and Benson only speaks up if it did not work.
final class AgentCoreCompletionTests: XCTestCase {

    func testOnlyTasksThatChangedSomethingAreChecked() {
        // Answering a question or reading the screen changes nothing: no check.
        XCTAssertEqual(
            CompletionCheck.mode(planDone: true, expect: "Sent", taskChangedSomething: false, localEnabled: true, modelEnabled: true),
            .none
        )
        // A task that ended without `done` (stalled, step limit) is not "finished".
        XCTAssertEqual(
            CompletionCheck.mode(planDone: false, expect: "Sent", taskChangedSomething: true, localEnabled: true, modelEnabled: true),
            .none
        )
    }

    func testLocalMatchIsPreferredAndTheModelCheckIsOptIn() {
        XCTAssertEqual(
            CompletionCheck.mode(planDone: true, expect: " Running late ", taskChangedSomething: true, localEnabled: true, modelEnabled: true),
            .local("Running late")
        )
        // Nothing to look for and the model check off (the default): no check, no extra cost.
        XCTAssertEqual(
            CompletionCheck.mode(planDone: true, expect: nil, taskChangedSomething: true, localEnabled: true, modelEnabled: false),
            .none
        )
        XCTAssertEqual(
            CompletionCheck.mode(planDone: true, expect: "  ", taskChangedSomething: true, localEnabled: true, modelEnabled: false),
            .none
        )
        // Model check enabled: used only when there is nothing to match locally.
        XCTAssertEqual(
            CompletionCheck.mode(planDone: true, expect: nil, taskChangedSomething: true, localEnabled: true, modelEnabled: true),
            .model
        )
        // Local check switched off but the model check on.
        XCTAssertEqual(
            CompletionCheck.mode(planDone: true, expect: "Sent", taskChangedSomething: true, localEnabled: false, modelEnabled: true),
            .model
        )
        XCTAssertEqual(
            CompletionCheck.mode(planDone: true, expect: "Sent", taskChangedSomething: true, localEnabled: false, modelEnabled: false),
            .none
        )
    }

    func testLongExpectationsAreAlsoTriedByTheirOpeningWords() {
        XCTAssertEqual(CompletionCheck.searchTerms(for: "Sent"), ["Sent"])
        XCTAssertEqual(
            CompletionCheck.searchTerms(for: "Running 10 minutes late, start without me"),
            ["Running 10 minutes late, start without me", "Running 10 minutes late,"]
        )
        let long = String(repeating: "word ", count: 30)
        XCTAssertEqual(CompletionCheck.searchTerms(for: long), ["word word word word"])
        XCTAssertTrue(CompletionCheck.searchTerms(for: "   ").isEmpty)
    }

    func testUnconfirmedReplyIsSoftAndOffersARetry() {
        let reply = CompletionCheck.unconfirmedReply(expected: "Running 10 minutes late")
        XCTAssertEqual(reply, "I could not confirm that worked: I do not see \"Running 10 minutes late\" on screen. Check it, or have me retry.")
        XCTAssertFalse(reply.contains("\u{2014}"))
        XCTAssertFalse(CompletionCheck.retryCommand.isEmpty)
    }

    func testModelCheckPromptAndVerdict() {
        let prompt = CompletionCheck.modelCheckPrompt(goal: "message Sarah that I'm late\nmake it friendly")
        XCTAssertTrue(prompt.hasPrefix("COMPLETION CHECK"))
        XCTAssertTrue(prompt.contains("USER GOAL: message Sarah that I'm late ; make it friendly"))
        XCTAssertTrue(prompt.contains("send no actions"))
        XCTAssertFalse(prompt.contains("USER COMMAND:"), "the check is not a new command")

        XCTAssertTrue(CompletionCheck.modelVerdict(ModelPlanResponse(say: "", actions: [], done: true)).confirmed)
        XCTAssertTrue(CompletionCheck.modelVerdict(ModelPlanResponse(say: nil, actions: [], done: true)).confirmed)
        let doubt = CompletionCheck.modelVerdict(ModelPlanResponse(say: "The message is still in the draft box.", actions: [], done: true))
        XCTAssertFalse(doubt.confirmed)
        XCTAssertEqual(CompletionCheck.modelUnconfirmedReply(missing: doubt.missing), "That may not have finished: The message is still in the draft box.")
    }
}
