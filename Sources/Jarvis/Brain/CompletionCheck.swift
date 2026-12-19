import Foundation

/// Checking a finished task after the fact. "Done" is shown immediately, then one settled look at the screen
/// decides whether to say anything more: a local text match when the model named what should be visible,
/// or (behind a setting) one small model call with a fresh screenshot and the goal.
public enum CompletionCheck {
    public enum Mode: Equatable, Sendable {
        case none
        /// Look for this text on screen locally (no model call).
        case local(String)
        /// Ask the model once with a fresh screenshot.
        case model
    }

    /// What Retry sends. It is a normal command, so the session history tells the model what was attempted.
    public static let retryCommand = "Check whether the last task actually finished, and finish it if it did not."

    public static let localTimeoutMs = 2500

    /// Only tasks that changed something are checked. A local match is preferred because it is free; the model
    /// check runs only when it is enabled and the model gave nothing to look for.
    public static func mode(
        planDone: Bool,
        expect: String?,
        taskChangedSomething: Bool,
        localEnabled: Bool,
        modelEnabled: Bool
    ) -> Mode {
        guard planDone, taskChangedSomething else { return .none }
        let expected = (expect ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        if localEnabled, !expected.isEmpty { return .local(expected) }
        if modelEnabled { return .model }
        return .none
    }

    /// Text to look for, most specific first. On-screen text is matched within one line, so a long expectation
    /// is also tried by its opening words.
    public static func searchTerms(for expected: String) -> [String] {
        let flat = expected
            .split(whereSeparator: { $0.isWhitespace })
            .map(String.init)
        guard !flat.isEmpty else { return [] }
        var terms: [String] = []
        let full = flat.joined(separator: " ")
        if full.count <= 60 { terms.append(full) }
        if flat.count > 4 {
            terms.append(flat.prefix(4).joined(separator: " "))
        }
        if terms.isEmpty { terms.append(String(full.prefix(60))) }
        return terms
    }

    public static func unconfirmedReply(expected: String) -> String {
        let shown = expected.trimmingCharacters(in: .whitespacesAndNewlines).prefix(60)
        return "I could not confirm that worked: I do not see \"\(shown)\" on screen. Check it, or have me retry."
    }

    /// One-off user message for the model check. It is never added to the session history.
    public static func modelCheckPrompt(goal: String) -> String {
        let flatGoal = goal
            .split(whereSeparator: { $0.isNewline })
            .joined(separator: " ; ")
            .trimmingCharacters(in: .whitespacesAndNewlines)
        return """
        COMPLETION CHECK (do not act, send no actions).
        USER GOAL: \(flatGoal.prefix(480))
        Benson just reported this goal as done. Look at the attached screenshot.
        If the goal is visibly met, reply with done:true and an empty `say`.
        If it is not, reply with done:true and one short sentence in `say` that names what is missing.
        """
    }

    /// Reads the model's answer to `modelCheckPrompt`: an empty `say` means the goal looks met.
    public static func modelVerdict(_ plan: ModelPlanResponse) -> (confirmed: Bool, missing: String) {
        let said = (plan.say ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        return (said.isEmpty, said)
    }

    public static func modelUnconfirmedReply(missing: String) -> String {
        let trimmed = missing.trimmingCharacters(in: .whitespacesAndNewlines).prefix(160)
        return "That may not have finished: \(trimmed)"
    }
}
