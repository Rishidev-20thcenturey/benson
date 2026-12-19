import Foundation

/// What Background Mode can and cannot do without the front window, so the user is told the truth about it.
///
/// A single click on a button or link can be delivered through accessibility with no cursor movement and no
/// focus change. Typing, key presses, drags, double and right clicks always go to the app in front, and a click
/// that accessibility could not deliver falls back to a real click that activates the target window (the
/// cursor is put back afterwards).
public enum BackgroundModePolicy {
    public static let foregroundOnlyOps: Set<String> = [
        "type_text", "replace_selection", "key", "hotkey", "drag", "double_click", "right_click", "hover"
    ]

    /// Result text that marks a click delivered with real input instead of a silent accessibility press.
    private static let realClickMarkers: [String] = [
        "background click", "Background click-and-restore", "Clicked center of AX", "OCR clicked", "Focused & typed"
    ]

    public static func needsForeground(op: String, detail: String) -> Bool {
        if foregroundOnlyOps.contains(op) { return true }
        return realClickMarkers.contains { detail.contains($0) }
    }

    /// Counts the successful steps in a turn's result lines (`OK <op>: detail`) that needed the front window.
    public static func foregroundSteps(inResultLines lines: [String]) -> Int {
        var count = 0
        for line in lines {
            guard line.hasPrefix("OK ") else { continue }
            let rest = line.dropFirst(3)
            guard let colon = rest.firstIndex(of: ":") else { continue }
            let op = String(rest[..<colon])
            let detail = String(rest[rest.index(after: colon)...])
            if needsForeground(op: op, detail: detail) { count += 1 }
        }
        return count
    }

    public static func logLine(steps: Int) -> String {
        "Background Mode: \(steps) step\(steps == 1 ? "" : "s") needed the front window"
    }

    /// Shown once per session, the first time a task in Background Mode had to use the front window.
    public static func explanation(steps: Int) -> String {
        "Background Mode kept your cursor in place, but \(steps) step\(steps == 1 ? "" : "s") needed the front window. Typing and key presses always go to the app in front."
    }
}
