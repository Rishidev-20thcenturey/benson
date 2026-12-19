import Foundation

/// How many turns a task may take. Thirty used to be a hard stop. Now the budget grows while the model keeps
/// reporting new progress, and at the limit the user is asked whether to keep going.
public enum TurnBudgetPolicy {
    public static let baseTurns = 30
    public static let extensionTurns = 10
    public static let hardCapTurns = 60
    /// How many recent turns are examined for progress.
    public static let progressWindow = 6
    /// Distinct progress lines needed inside the window to earn more turns.
    public static let minDistinctProgress = 3

    /// What the Continue button and a spoken "continue" send after the limit.
    public static let continueCommand = "Continue the previous task from where it stopped."

    public static func cleanedProgress(_ raw: String?, maxLength: Int = 160) -> String {
        let flat = (raw ?? "")
            .split(whereSeparator: { $0.isNewline })
            .joined(separator: " ")
            .trimmingCharacters(in: .whitespacesAndNewlines)
        return flat.count > maxLength ? String(flat.prefix(maxLength)) : flat
    }

    /// Assistant memo for session memory. It always starts with `Ran:` when there is anything to keep, because
    /// compaction only carries forward lines it recognizes by their first word.
    public static func memo(actions: String, progress: String) -> String {
        if progress.isEmpty {
            return actions.isEmpty ? "Observed screen." : actions
        }
        let head = actions.isEmpty ? "Ran: nothing" : actions
        return "\(head) | Progress: \(progress)"
    }

    private static func normalized(_ note: String) -> String {
        note.lowercased().split(whereSeparator: { $0.isWhitespace }).joined(separator: " ")
    }

    /// True at the current limit when the task is visibly still moving: the model wrote at least three different
    /// progress lines in the last six turns and nothing looks stuck. A model that writes no progress line never
    /// earns an extension.
    public static func shouldExtend(
        turn: Int,
        limit: Int,
        progressNotes: [String],
        consecutiveFailedTurns: Int,
        unchangedStreak: Int
    ) -> Bool {
        guard turn >= limit, limit < hardCapTurns else { return false }
        guard consecutiveFailedTurns < 2, unchangedStreak < 2 else { return false }
        let recent = progressNotes.suffix(progressWindow).map(normalized).filter { !$0.isEmpty }
        return Set(recent).count >= minDistinctProgress
    }

    public static func limitReply(turns: Int, lastProgress: String?, pendingSay: String?) -> String {
        let progress = (lastProgress ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        let said = (pendingSay ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        var text = "I have taken \(turns) steps and this is not finished yet."
        if !progress.isEmpty {
            text += " So far: \(progress.prefix(140))"
            if !text.hasSuffix(".") { text += "." }
        } else if !said.isEmpty {
            text += " \(said.prefix(140))"
            if !text.hasSuffix(".") && !text.hasSuffix("?") { text += "." }
        }
        return text + " Want me to keep going?"
    }
}
