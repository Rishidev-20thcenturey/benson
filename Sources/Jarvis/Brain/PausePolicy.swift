import Foundation
import SwiftUI

/// Pausing instead of stopping when the user takes the mouse mid-task.
///
/// The task, its steering queue and the session history are kept. Benson stops acting at once, shows
/// "Paused, you moved the mouse" with a Resume button, and carries on from a fresh look at the screen when the
/// user clicks Resume, says or types "continue", or gives a new instruction. Esc twice and the abort hotkey
/// remain hard stops.
public enum PausePolicy {
    /// Shown in the status pill while paused (it is in the pill's fixed vocabulary).
    public static let pausedStatusLabel = "Paused, you moved the mouse"

    /// A paused task that nobody resumes is ended quietly after this long.
    public static let expirySeconds: TimeInterval = 300

    public static let notExecutedReason = "not executed: paused because the user took the mouse"

    /// Trusted note for the first turn after resuming.
    public static let resumeNote =
        "NOTE: The user took over the mouse, then asked you to continue. The screen may have changed and some planned steps did not run: re-check before acting."

    private static let resumePhrases: Set<String> = [
        "continue", "resume", "proceed", "keep going", "go on", "go ahead", "carry on",
        "continue on", "you can continue", "you may continue", "continue the task", "resume the task",
        "continue what you were doing", "keep going with that", "pick up where you left off",
        "continue where you left off"
    ]

    private static func tokenize(_ raw: String) -> [String] {
        raw
            .replacingOccurrences(of: "\u{2019}", with: "'")
            .lowercased()
            .split { !$0.isLetter && !$0.isNumber && $0 != "'" }
            .map(String.init)
    }

    private static func removingSubsequence(_ sub: [String], from tokens: [String]) -> [String] {
        guard !sub.isEmpty, tokens.count >= sub.count else { return tokens }
        var out: [String] = []
        out.reserveCapacity(tokens.count)
        var i = 0
        while i < tokens.count {
            if i + sub.count <= tokens.count, Array(tokens[i..<(i + sub.count)]) == sub {
                i += sub.count
            } else {
                out.append(tokens[i])
                i += 1
            }
        }
        return out
    }

    /// True for a bare "continue" style command (optionally with the wake word or a polite filler).
    public static func isResumeCommand(_ raw: String, wakeWord: String = "") -> Bool {
        let fillers: Set<String> = ["ok", "okay", "please", "now", "yes", "yeah", "alright", "hey", "so", "and", "then", "benson", "jarvis"]
        let wakeTokens = tokenize(wakeWord)
        var tokens = removingSubsequence(wakeTokens, from: tokenize(raw))
            .filter { !fillers.contains($0) }
        if !tokens.isEmpty, tokens.count <= 7, resumePhrases.contains(tokens.joined(separator: " ")) {
            return true
        }
        let nonFillerWakeTokens = wakeTokens.filter { !fillers.contains($0) }
        if !nonFillerWakeTokens.isEmpty && nonFillerWakeTokens != wakeTokens {
            tokens = removingSubsequence(nonFillerWakeTokens, from: tokens)
            if !tokens.isEmpty, tokens.count <= 7, resumePhrases.contains(tokens.joined(separator: " ")) {
                return true
            }
        }
        return false
    }

    public static func notExecutedLines(for actions: [ActionStep]) -> [String] {
        actions.map { "ERR \($0.op): \(notExecutedReason)" }
    }
}

/// The Resume button inside the status pill. It draws nothing unless a task is paused.
public struct PauseResumeButton: View {
    @ObservedObject private var appState: AppState

    public init(appState: AppState) {
        self.appState = appState
    }

    public var body: some View {
        if appState.pausedByUserTakeover {
            Button {
                JarvisOrchestrator.shared.resumeFromUserPause()
            } label: {
                Text("Resume")
                    .font(.system(size: 11.5, weight: .semibold))
                    .foregroundStyle(Color(red: 0.06, green: 0.07, blue: 0.09))
                    .padding(.horizontal, 10)
                    .padding(.vertical, 4)
                    .background(Color.white.opacity(0.94), in: Capsule())
                    .frame(minHeight: 28)
                    .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .accessibilityLabel("Resume the paused task")
            .help("Resume where Benson left off (or say \"continue\")")
        }
    }
}
