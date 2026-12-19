import Foundation

/// When the model's `ignore: true` may be honored.
///
/// Honoring it erases the user's message from session memory and ends the turn, so it is limited to the one
/// case it exists for: an open-mic first turn that might be background talk. It is never honored after a wake
/// word, for typed commands, on a later turn of a task, when the words plainly address Benson, or while a
/// conversation with Benson is in progress. An `ignore` that is not honored is treated as `ignore: false`:
/// the message stays in memory, any `say` is shown, and a plan with no actions simply ends the turn.
public enum IgnorePolicy {
    /// How long after Benson asked something or was told to wait a follow-up counts as part of that exchange.
    public static let engagementWindowSeconds: TimeInterval = 120

    private static let directAddressPhrases: [String] = [
        "i want you to", "i need you to", "i'd like you to", "i would like you to", "i'm asking you",
        "can you", "could you", "would you", "will you", "won't you",
        "why aren't you", "why arent you", "why are you not", "why didn't you", "why didnt you",
        "why did you", "why won't you", "why wont you", "why can't you", "why cant you",
        "what are you doing", "what did you do", "are you there", "are you listening", "are you still",
        "did you hear", "do you understand", "you there",
        "that's everything", "thats everything", "that is everything", "that's all", "thats all",
        "go ahead", "you can start", "start now", "do it now", "keep going", "carry on"
    ]

    private static let holdPhrases: [String] = [
        "don't do anything", "dont do anything", "do not do anything", "don't act", "dont act", "do not act",
        "do nothing yet", "nothing yet", "not yet", "hold on", "hang on", "wait for me", "wait until i",
        "wait till i", "wait a second", "wait a sec", "wait a minute", "just wait", "just listen",
        "i'm going to explain", "im going to explain", "i am going to explain", "let me explain",
        "i'll explain", "ill explain", "before you start", "before you do anything", "listen first"
    ]

    private static func normalized(_ text: String) -> String {
        text.replacingOccurrences(of: "\u{2019}", with: "'")
            .lowercased()
            .trimmingCharacters(in: .whitespacesAndNewlines)
    }

    private static func words(_ low: String) -> [String] {
        low.split { !$0.isLetter && !$0.isNumber && $0 != "'" }.map(String.init)
    }

    /// The user told Benson to wait or not act yet. This is an instruction to keep, never side talk.
    public static func isHoldInstruction(_ command: String) -> Bool {
        let low = normalized(command)
        guard !low.isEmpty, !WakeAndSTTManager.looksLikeThirdPersonOrHypothetical(low) else { return false }
        if holdPhrases.contains(where: { low.contains($0) }) { return true }
        let tokens = words(low)
        return tokens.first == "wait" || tokens == ["hold", "up"]
    }

    /// The words are plainly said to Benson: the wake word used as a name, a second-person request or question,
    /// or an instruction to wait. Hypothetical talk about Benson ("if I say stop, it stops") does not count.
    public static func directlyAddressesBenson(_ command: String, wakeWord: String) -> Bool {
        let low = normalized(command)
        guard !low.isEmpty, !WakeAndSTTManager.looksLikeThirdPersonOrHypothetical(low) else { return false }
        if isHoldInstruction(low) { return true }
        if directAddressPhrases.contains(where: { low.contains($0) }) { return true }

        let tokens = words(low)
        guard !tokens.isEmpty else { return false }
        // Wake word as a form of address: first or last word, optionally after "hey" / "ok" / "okay".
        var names: Set<String> = ["benson", "jarvis"]
        let wake = normalized(wakeWord)
        if !wake.isEmpty { names.insert(wake) }
        let greetings: Set<String> = ["hey", "ok", "okay", "yo", "hi", "hello", "so", "and", "please"]
        var lead = tokens[...]
        while let first = lead.first, greetings.contains(first), lead.count > 1 { lead = lead.dropFirst() }
        if let first = lead.first, names.contains(first) { return true }
        if let last = tokens.last, names.contains(last), tokens.count > 1 { return true }
        // Second person aimed at the assistant.
        let secondPerson: Set<String> = ["you", "your", "you're", "youre", "you've", "youve", "yourself"]
        return tokens.contains(where: { secondPerson.contains($0) })
    }

    /// Benson's last reply asked something or said it was waiting, so the next thing the user says is an answer.
    public static func assistantInvitedAReply(_ assistantText: String?) -> Bool {
        guard let text = assistantText?.trimmingCharacters(in: .whitespacesAndNewlines), !text.isEmpty else {
            return false
        }
        if text.contains("?") { return true }
        let low = text.lowercased()
        let cues = [
            "waiting", "i'll wait", "i will wait", "let me know", "tell me", "go ahead", "ready when you are",
            "i'm listening", "im listening", "standing by", "whenever you're ready", "which one",
            "what would you like"
        ]
        return cues.contains { low.contains($0) }
    }

    /// Whether an `ignore: true` for this turn could be honored at all. When it could not, an open-mic first
    /// turn has no reason to hold its actions back.
    public static func ignoreCouldBeHonored(
        fromOpenSession: Bool,
        turn: Int,
        untrustedOrigin: Bool,
        command: String,
        wakeWord: String,
        engagedRecently: Bool
    ) -> Bool {
        guard fromOpenSession, turn == 1, !untrustedOrigin else { return false }
        if engagedRecently { return false }
        return !directlyAddressesBenson(command, wakeWord: wakeWord)
    }

    public static func shouldHonorIgnore(
        planIgnore: Bool,
        fromOpenSession: Bool,
        turn: Int,
        untrustedOrigin: Bool,
        command: String,
        wakeWord: String,
        engagedRecently: Bool
    ) -> Bool {
        planIgnore && ignoreCouldBeHonored(
            fromOpenSession: fromOpenSession,
            turn: turn,
            untrustedOrigin: untrustedOrigin,
            command: command,
            wakeWord: wakeWord,
            engagedRecently: engagedRecently
        )
    }
}

/// Turns that neither act nor finish. They used to count as "stuck", which re-ran them at higher effort for
/// several turns before giving up. A plan with nothing to do is done; waiting is allowed for a while and is
/// never a reason to raise effort.
public enum IdleTurnPolicy {
    public enum Verdict: Equatable, Sendable {
        /// Keep going (a first re-look or a short wait).
        case proceed
        /// Keep going, with a nudge to act or finish.
        case hint
        /// End the task: it is not making progress and nothing is pending.
        case finish
    }

    /// Consecutive turns that only asked for a fresh look before the task is ended.
    public static let maxLookOnlyTurns = 3
    /// Consecutive turns that only waited before the task is ended (each wait is at most 4 s).
    public static let maxWaitOnlyTurns = 6

    /// No actions, not done, and no request for a fresh look or deeper reasoning: there is nothing left to run.
    /// A plan the model wanted ignored (and that was kept instead) is idle whenever it has no actions: the
    /// model meant to do nothing, so there is nothing to wait for.
    public static func isIdlePlan(_ plan: ModelPlanResponse) -> Bool {
        guard plan.actions.isEmpty, !plan.done else { return false }
        if plan.ignore { return true }
        return !plan.need_screenshot && !plan.escalate_deep
    }

    /// Whether an idle plan ends the task right away. It does when the model wanted the words ignored, when it
    /// has something to tell the user (a question, "I'll wait"), or when the task has not acted yet, so there
    /// is nothing in flight to wait for. After the task has acted, an empty plan with nothing to say usually
    /// means "still loading, look again", and it goes through the re-look limit instead.
    public static func idlePlanEndsTaskNow(_ plan: ModelPlanResponse, taskHasActed: Bool) -> Bool {
        guard isIdlePlan(plan) else { return false }
        if plan.ignore { return true }
        let hasSay = !(plan.say ?? "").trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
        return hasSay || !taskHasActed
    }

    /// A turn that only observed: no actions, or nothing but `wait_ms`.
    public static func isObserveOnly(_ plan: ModelPlanResponse) -> Bool {
        !plan.done && (plan.actions.isEmpty || plan.actions.allSatisfy { $0.op == "wait_ms" })
    }

    /// `streak` counts consecutive observe-only turns including this one.
    public static func observeOnlyVerdict(streak: Int, planHasNoActions: Bool) -> Verdict {
        let limit = planHasNoActions ? maxLookOnlyTurns : maxWaitOnlyTurns
        if streak >= limit { return .finish }
        if streak == 2 { return .hint }
        return .proceed
    }

    /// Stuck means Benson acted and it did not work: the same action repeated, the screen did not change after
    /// acting, or actions kept failing. Re-checking or waiting without acting is a stall, which gets a hint but
    /// no extra effort.
    public static func countsAsStuck(
        repetitionRecovery: Bool,
        observeStall: Bool,
        unchangedStreak: Int,
        consecutiveFailedTurns: Int
    ) -> Bool {
        (repetitionRecovery && !observeStall) || unchangedStreak >= 2 || consecutiveFailedTurns >= 2
    }

    public static let stalledFallbackReply = "I'm not making progress here. Tell me what to try next."
}
