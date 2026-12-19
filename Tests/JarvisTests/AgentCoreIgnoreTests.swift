import Foundation
import XCTest
@testable import JarvisCore

/// `ignore` erases the user's message, so it is honored only for an open-mic first turn that could be side talk.
final class AgentCoreIgnoreTests: XCTestCase {

    private func honored(
        planIgnore: Bool = true,
        fromOpenSession: Bool = true,
        turn: Int = 1,
        untrustedOrigin: Bool = false,
        command: String = "did the delivery guy come by already",
        engagedRecently: Bool = false
    ) -> Bool {
        IgnorePolicy.shouldHonorIgnore(
            planIgnore: planIgnore,
            fromOpenSession: fromOpenSession,
            turn: turn,
            untrustedOrigin: untrustedOrigin,
            command: command,
            wakeWord: "benson",
            engagedRecently: engagedRecently
        )
    }

    // MARK: - Condition 1: only an open-mic first turn from the user

    func testIgnoreIsHonoredForOpenMicFirstTurnSideTalk() {
        XCTAssertTrue(honored())
        XCTAssertFalse(honored(planIgnore: false))
    }

    func testIgnoreIsNeverHonoredAfterAWakeWordOrForTypedCommands() {
        // Wake-word and typed commands arrive with fromOpenSession == false.
        XCTAssertFalse(honored(fromOpenSession: false))
    }

    func testIgnoreIsNeverHonoredOnALaterTurn() {
        XCTAssertFalse(honored(turn: 2))
        XCTAssertFalse(honored(turn: 6))
    }

    func testIgnoreIsNeverHonoredForModelWrittenFollowUps() {
        XCTAssertFalse(honored(untrustedOrigin: true))
    }

    // MARK: - Condition 3: words that address Benson, or an exchange already under way

    func testIgnoreIsNotHonoredWhenTheWordsAddressBenson() {
        // The owner's log: these were erased.
        XCTAssertFalse(honored(command: "don't do anything yet, I'm going to explain what I need"))
        XCTAssertFalse(honored(command: "Why aren't you doing anything?"))
        XCTAssertFalse(honored(command: "That's everything"))
        XCTAssertFalse(honored(command: "I want you to draft a post"))
        XCTAssertFalse(honored(command: "Benson, draft a post about the launch"))
        XCTAssertFalse(honored(command: "hey benson what time is it"))
        XCTAssertFalse(honored(command: "open the settings for me Benson"))
        XCTAssertFalse(honored(command: "can you hear me"))
        XCTAssertFalse(honored(command: "wait"))
        XCTAssertFalse(honored(command: "hold on, not yet"))
    }

    func testHypotheticalTalkAboutBensonCanStillBeIgnored() {
        // The case `ignore` exists for: describing Benson to someone else.
        XCTAssertTrue(honored(command: "if I say stop it stops listening"))
        XCTAssertTrue(honored(command: "when you say the wake word it will stop"))
        XCTAssertFalse(IgnorePolicy.directlyAddressesBenson("if you say stop, it stops", wakeWord: "benson"))
        XCTAssertFalse(IgnorePolicy.isHoldInstruction("if I say wait it stops"))
    }

    func testIgnoreIsNotHonoredRightAfterBensonAskedOrWaited() {
        // "draft an X post about Benson" right after "don't do anything yet": part of the same exchange.
        XCTAssertFalse(honored(command: "draft an X post about Benson and the new release", engagedRecently: true))
        XCTAssertTrue(honored(command: "draft an X post about the weather and the new release", engagedRecently: false))
    }

    func testAssistantInvitedAReply() {
        XCTAssertTrue(IgnorePolicy.assistantInvitedAReply("Which account should I use?"))
        XCTAssertTrue(IgnorePolicy.assistantInvitedAReply("OK, waiting for the details."))
        XCTAssertTrue(IgnorePolicy.assistantInvitedAReply("Go ahead."))
        XCTAssertTrue(IgnorePolicy.assistantInvitedAReply("Yes, I understand. I'll wait until you finish."))
        XCTAssertTrue(IgnorePolicy.assistantInvitedAReply("I will wait."))
        XCTAssertFalse(IgnorePolicy.assistantInvitedAReply("Sent."))
        XCTAssertFalse(IgnorePolicy.assistantInvitedAReply(nil))
        XCTAssertFalse(IgnorePolicy.assistantInvitedAReply("   "))
    }

    func testHoldInstructions() {
        XCTAssertTrue(IgnorePolicy.isHoldInstruction("don't do anything yet"))
        XCTAssertTrue(IgnorePolicy.isHoldInstruction("Wait, let me explain first"))
        XCTAssertTrue(IgnorePolicy.isHoldInstruction("hold on"))
        XCTAssertFalse(IgnorePolicy.isHoldInstruction("open the waiting list"))
        XCTAssertFalse(IgnorePolicy.isHoldInstruction("play some music"))
    }

    func testHoldOnlyAppliesWhereIgnoreCouldBeHonored() {
        // No hold is needed (actions may stream at once) whenever `ignore` could not be honored anyway.
        XCTAssertFalse(IgnorePolicy.ignoreCouldBeHonored(
            fromOpenSession: false, turn: 1, untrustedOrigin: false, command: "open notes", wakeWord: "benson", engagedRecently: false
        ))
        XCTAssertFalse(IgnorePolicy.ignoreCouldBeHonored(
            fromOpenSession: true, turn: 2, untrustedOrigin: false, command: "open notes", wakeWord: "benson", engagedRecently: false
        ))
        XCTAssertFalse(IgnorePolicy.ignoreCouldBeHonored(
            fromOpenSession: true, turn: 1, untrustedOrigin: false, command: "can you open notes", wakeWord: "benson", engagedRecently: false
        ))
        XCTAssertTrue(IgnorePolicy.ignoreCouldBeHonored(
            fromOpenSession: true, turn: 1, untrustedOrigin: false, command: "open notes", wakeWord: "benson", engagedRecently: false
        ))
    }

    // MARK: - Idle turns are finished, not stuck

    func testAPlanWithNothingToRunIsIdle() {
        XCTAssertTrue(IdleTurnPolicy.isIdlePlan(ModelPlanResponse(actions: [], done: false)))
        XCTAssertTrue(IdleTurnPolicy.isIdlePlan(ModelPlanResponse(say: "Waiting.", actions: [], done: false)))
        XCTAssertFalse(IdleTurnPolicy.isIdlePlan(ModelPlanResponse(actions: [], done: true)))
        XCTAssertFalse(IdleTurnPolicy.isIdlePlan(ModelPlanResponse(actions: [], done: false, need_screenshot: true)))
        XCTAssertFalse(IdleTurnPolicy.isIdlePlan(ModelPlanResponse(actions: [], done: false, escalate_deep: true)))
        XCTAssertFalse(IdleTurnPolicy.isIdlePlan(ModelPlanResponse(actions: [ActionStep(op: "key", key: "return")], done: false)))
        // A kept "ignore" plan with no actions ends at once, even if it also asked for a look or an escalation.
        XCTAssertTrue(IdleTurnPolicy.isIdlePlan(ModelPlanResponse(actions: [], done: false, need_screenshot: true, ignore: true)))
        XCTAssertTrue(IdleTurnPolicy.isIdlePlan(ModelPlanResponse(actions: [], done: false, escalate_deep: true, ignore: true)))
        XCTAssertFalse(IdleTurnPolicy.isIdlePlan(ModelPlanResponse(actions: [ActionStep(op: "key", key: "return")], done: false, ignore: true)))
    }

    func testAnIdlePlanEndsTheTaskOnlyWhenNothingIsInFlight() {
        let silent = ModelPlanResponse(actions: [], done: false)
        // "Don't do anything yet": nothing has run and the model proposes nothing. Done.
        XCTAssertTrue(IdleTurnPolicy.idlePlanEndsTaskNow(silent, taskHasActed: false))
        // After the task acted, an empty silent plan usually means the page is still loading: look again
        // (the re-look limit ends it if it keeps happening).
        XCTAssertFalse(IdleTurnPolicy.idlePlanEndsTaskNow(silent, taskHasActed: true))
        // The model is talking to the user: show it and stop.
        XCTAssertTrue(IdleTurnPolicy.idlePlanEndsTaskNow(ModelPlanResponse(say: "Which file do you mean?", actions: [], done: false), taskHasActed: true))
        // A kept "ignore" always ends at once.
        XCTAssertTrue(IdleTurnPolicy.idlePlanEndsTaskNow(ModelPlanResponse(actions: [], done: false, need_screenshot: true, ignore: true), taskHasActed: true))
        // Plans that act, finish, or ask for a look are not idle.
        XCTAssertFalse(IdleTurnPolicy.idlePlanEndsTaskNow(ModelPlanResponse(actions: [], done: true), taskHasActed: false))
        XCTAssertFalse(IdleTurnPolicy.idlePlanEndsTaskNow(ModelPlanResponse(actions: [], done: false, need_screenshot: true), taskHasActed: false))
        XCTAssertFalse(IdleTurnPolicy.idlePlanEndsTaskNow(ModelPlanResponse(actions: [ActionStep(op: "key", key: "return")], done: false), taskHasActed: false))
    }

    func testObserveOnlyTurnsGetOneHintThenEnd() {
        // Re-looks with no actions: allowed, hinted, ended.
        XCTAssertEqual(IdleTurnPolicy.observeOnlyVerdict(streak: 1, planHasNoActions: true), .proceed)
        XCTAssertEqual(IdleTurnPolicy.observeOnlyVerdict(streak: 2, planHasNoActions: true), .hint)
        XCTAssertEqual(IdleTurnPolicy.observeOnlyVerdict(streak: 3, planHasNoActions: true), .finish)
        // Waiting (wait_ms only) gets more room before the task is ended.
        XCTAssertEqual(IdleTurnPolicy.observeOnlyVerdict(streak: 2, planHasNoActions: false), .hint)
        XCTAssertEqual(IdleTurnPolicy.observeOnlyVerdict(streak: 5, planHasNoActions: false), .proceed)
        XCTAssertEqual(IdleTurnPolicy.observeOnlyVerdict(streak: 6, planHasNoActions: false), .finish)
    }

    func testStallingWithoutActingNeverCountsAsStuck() {
        // Re-checking twice triggers a hint (repetitionRecovery + observeStall) but must not raise effort.
        XCTAssertFalse(IdleTurnPolicy.countsAsStuck(repetitionRecovery: true, observeStall: true, unchangedStreak: 0, consecutiveFailedTurns: 0))
        // Real stuck signals still do.
        XCTAssertTrue(IdleTurnPolicy.countsAsStuck(repetitionRecovery: true, observeStall: false, unchangedStreak: 0, consecutiveFailedTurns: 0))
        XCTAssertTrue(IdleTurnPolicy.countsAsStuck(repetitionRecovery: false, observeStall: false, unchangedStreak: 2, consecutiveFailedTurns: 0))
        XCTAssertTrue(IdleTurnPolicy.countsAsStuck(repetitionRecovery: false, observeStall: false, unchangedStreak: 0, consecutiveFailedTurns: 2))
        XCTAssertFalse(IdleTurnPolicy.countsAsStuck(repetitionRecovery: false, observeStall: false, unchangedStreak: 1, consecutiveFailedTurns: 1))
    }

    // MARK: - Early `ignore` and the open-mic hold (finding 12)

    func testIgnoreFlagScannerReportsAsSoonAsTheFlagStreams() {
        var scanner = StreamingIgnoreFlagScanner()
        XCTAssertNil(scanner.feed("{\"igno"))
        XCTAssertNil(scanner.feed("re\": fa"))
        XCTAssertEqual(scanner.feed("lse, \"actions\": [{\"op\":\"key\""), false)
        XCTAssertEqual(scanner.value, false)
        XCTAssertNil(scanner.feed(",\"key\":\"return\"}]}"), "reported once only")

        var truthy = StreamingIgnoreFlagScanner()
        XCTAssertEqual(truthy.feed("{\"ignore\":true,\"actions\":[]}"), true)

        // A nested or quoted "ignore" is not the plan's flag.
        var nested = StreamingIgnoreFlagScanner()
        XCTAssertNil(nested.feed("{\"actions\":[{\"op\":\"type_text\",\"text\":\"\\\"ignore\\\": true\",\"ignore\":true}],\"say\":\"ignore\","))
        XCTAssertEqual(nested.feed("\"ignore\":false}"), false)

        // Absent or null: never reported, so the caller keeps holding until the response ends.
        var absent = StreamingIgnoreFlagScanner()
        XCTAssertNil(absent.feed("{\"actions\":[],\"done\":true}"))
        XCTAssertNil(absent.value)
        var nullish = StreamingIgnoreFlagScanner()
        XCTAssertNil(nullish.feed("{\"ignore\":null,\"done\":true}"))
    }

    func testOpenMicGateHoldsReleasesAndSeals() {
        let a = ActionStep(op: "open_app", target: "Notes")
        let b = ActionStep(op: "type_text", text: "hi")

        let held = OpenMicActionGate(open: false)
        XCTAssertTrue(held.offer(a).isEmpty)
        XCTAssertEqual(held.release().map(\.op), ["open_app"], "ignore:false releases what was held, in order")
        XCTAssertEqual(held.offer(b).map(\.op), ["type_text"], "and later actions pass straight through")
        XCTAssertTrue(held.release().isEmpty)

        let sealed = OpenMicActionGate(open: false)
        XCTAssertTrue(sealed.offer(a).isEmpty)
        sealed.seal()
        XCTAssertTrue(sealed.release().isEmpty, "ignore:true drops everything held")
        XCTAssertTrue(sealed.offer(b).isEmpty)

        let open = OpenMicActionGate(open: true)
        XCTAssertEqual(open.offer(a).map(\.op), ["open_app"])
    }

    func testSchemaStreamsIgnoreFirstAndIsByteStable() throws {
        let json = JarvisPrompts.executeBatchSchemaOrderedJSON
        let ignoreAt = try XCTUnwrap(json.range(of: "\"ignore\":{"))
        let sleepAt = try XCTUnwrap(json.range(of: "\"sleep_listening\":{"))
        let actionsAt = try XCTUnwrap(json.range(of: "\"actions\":{"))
        let sayAt = try XCTUnwrap(json.range(of: "\"say\":{"))
        XCTAssertLessThan(ignoreAt.lowerBound, sleepAt.lowerBound)
        XCTAssertLessThan(sleepAt.lowerBound, actionsAt.lowerBound)
        XCTAssertLessThan(actionsAt.lowerBound, sayAt.lowerBound)
        // Still valid JSON with every property intact.
        let parsed = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(json.utf8)) as? [String: Any])
        let props = try XCTUnwrap(parsed["properties"] as? [String: Any])
        let expected = try XCTUnwrap(JarvisPrompts.executeBatchJSONSchema["properties"] as? [String: Any])
        XCTAssertEqual(Set(props.keys), Set(expected.keys))
        XCTAssertEqual((parsed["required"] as? [String])?.first, "ignore", "the flag must always be present so the hold can end early")

        // The request body carries the ordered schema and is identical on every build (cache stays warm).
        let payload = LLMRequestPayload(
            systemPrompt: JarvisPrompts.systemPrompt,
            messages: [ConversationMessage(role: .user, text: "USER COMMAND: open notes")],
            tier: .fast,
            modelID: "claude-haiku-5-5",
            apiKey: "k"
        )
        let first = try LLMNetworking.serializeRequestBody(AnthropicClient.shared.buildRequestBody(payload))
        let second = try LLMNetworking.serializeRequestBody(AnthropicClient.shared.buildRequestBody(payload))
        XCTAssertEqual(first, second)
        let text = try XCTUnwrap(String(data: first, encoding: .utf8))
        XCTAssertTrue(text.contains(json))
        XCTAssertFalse(text.contains("@@BENSON"))
        XCTAssertNotNil(try JSONSerialization.jsonObject(with: first) as? [String: Any])
    }

    func testIgnoreGuidanceIsInSchemaAndPrompt() throws {
        let props = try XCTUnwrap(JarvisPrompts.executeBatchJSONSchema["properties"] as? [String: Any])
        let ignore = try XCTUnwrap(props["ignore"] as? [String: Any])
        let description = try XCTUnwrap(ignore["description"] as? String)
        XCTAssertTrue(description.contains("erases the message"))
        XCTAssertTrue(description.contains("wait or not act yet"))
        XCTAssertTrue(description.contains("ignore:false"))
        XCTAssertTrue(JarvisPrompts.systemPrompt.contains("it erases the message"))
        XCTAssertLessThan(JarvisPrompts.systemPrompt.count, 2500)
    }

    func testSendButtonCandidateDetectsWholeWordSendOnly() {
        XCTAssertTrue(JarvisOrchestrator.isSendButtonCandidate("Send"))
        XCTAssertTrue(JarvisOrchestrator.isSendButtonCandidate("Button \"Send\""))
        XCTAssertTrue(JarvisOrchestrator.isSendButtonCandidate("Send Message"))
        XCTAssertFalse(JarvisOrchestrator.isSendButtonCandidate("Resend"))
        XCTAssertFalse(JarvisOrchestrator.isSendButtonCandidate("Sender"))
        XCTAssertFalse(JarvisOrchestrator.isSendButtonCandidate(nil))
        XCTAssertFalse(JarvisOrchestrator.isSendButtonCandidate(""))
        XCTAssertFalse(JarvisOrchestrator.isSendButtonCandidate("Please click send on this very long paragraph description exceeding forty-eight characters"))
    }
}
