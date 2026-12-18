import Foundation

/// Pure rules for running one `execute_batch` in order (testable without UI):
/// - Every step result is prefixed `OK` or `ERR` so the model can tell outcomes apart at a glance.
/// - A batch stops at the first failed or skipped step. The steps after it are reported as not executed,
///   so a failed `ocr_click` can never be followed by typing and Return into whatever has focus.
/// - Keys are not sent after a click that changed nothing, unless a text input holds focus.
public enum BatchExecutionPolicy {
    /// Ops that send keystrokes to whatever currently has keyboard focus.
    public static let keyPressOps: Set<String> = ["key", "hotkey"]

    public static let notExecutedReason = "not executed: an earlier step in this batch failed"

    public static func resultLine(op: String, detail: String, failed: Bool) -> String {
        "\(failed ? "ERR" : "OK") \(op): \(detail)"
    }

    /// One line per step that was planned but never ran because the batch stopped early.
    public static func notExecutedLines(for actions: [ActionStep]) -> [String] {
        actions.map { "ERR \($0.op): \(notExecutedReason)" }
    }

    /// True when `nextOp` would press keys right after a click that left the pixels around it unchanged
    /// and no text input took focus. The click most likely missed, so the keys would land somewhere else.
    public static func shouldStopBeforeKeys(
        previousClickUnchanged: Bool,
        nextOp: String,
        focusIsTextInput: Bool
    ) -> Bool {
        previousClickUnchanged && keyPressOps.contains(nextOp) && !focusIsTextInput
    }

    public static let unchangedClickBeforeKeysNote =
        "ERR click: changed nothing on screen, so the following keys were not sent. If the target was already focused or selected, send the keys without clicking again; otherwise re-check the target."
}
