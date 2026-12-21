import CoreGraphics
import Foundation

/// When a turn gets a screenshot, how large it is, and what it costs (pure, testable).
public enum ScreenshotPolicy {
    /// Long-edge and visual-token limits of Anthropic's high-resolution image tier.
    public static let highResMaxLongEdge = 2576
    public static let highResMaxImageTokens = 4784
    /// JPEG quality for the standard size and for the high-resolution tier.
    public static let standardJPEGQuality: CGFloat = 0.65
    public static let highResJPEGQuality: CGFloat = 0.8

    /// Models on the high-resolution tier (Claude Opus 4.7 and every later model, per Anthropic's image limits).
    public static func supportsHighResTier(modelID: String) -> Bool {
        let m = modelID.lowercased()
        let families = [
            "haiku-5", "sonnet-5", "opus-5", "fable-5", "mythos-5", "opus-4-7", "opus-4.7", "opus-4-8", "opus-4.8"
        ]
        return families.contains { m.contains($0) }
    }

    /// Anthropic's visual-token count for an image: one token per 28 x 28 pixel patch, rounded up per side.
    public static func estimatedImageTokens(width: Int, height: Int) -> Int {
        guard width > 0, height > 0 else { return 0 }
        return Int((Double(width) / 28.0).rounded(.up)) * Int((Double(height) / 28.0).rounded(.up))
    }

    /// Widest screenshot the high-resolution tier takes for this display: one image pixel per screen point,
    /// reduced only as far as the long-edge and token limits require.
    public static func highResMaxWidth(displayLogicalSize: CGSize) -> Int {
        let w = max(1.0, Double(displayLogicalSize.width))
        let h = max(1.0, Double(displayLogicalSize.height))
        var scale = min(1.0, Double(highResMaxLongEdge) / max(w, h))
        var width = Int((w * scale).rounded(.down))
        var height = Int((h * scale).rounded(.down))
        // Shrink in small steps until the patch count fits (only 4:3-like displays need this).
        while estimatedImageTokens(width: width, height: height) > highResMaxImageTokens && scale > 0.2 {
            scale -= 0.01
            width = Int((w * scale).rounded(.down))
            height = Int((h * scale).rounded(.down))
        }
        return max(320, width)
    }

    /// A screenshot goes with every interactive turn (the default), or only where it used to: visual-first apps
    /// and turns that asked for one. A pure factual first-turn command never needs one.
    public static func turnWantsScreenshot(
        pureNonVisual: Bool,
        everyTurn: Bool,
        appIsVisual: Bool,
        forced: Bool
    ) -> Bool {
        guard !pureNonVisual else { return false }
        return everyTurn || appIsVisual || forced
    }

    private static let visualCommandCues: [String] = [
        "what's on", "what is on", "what's going on", "whats going on", "look at", "see on",
        "screen", "circle", "highlight", "point to", "arrow", "draw", "annotate", "describe",
        "explain this", "this page", "this screen", "this window", "this tab",
        "this image", "this graph", "this chart", "figma", "photoshop", "whatsapp", "twitter", " on x"
    ]

    /// Reading questions about what is in front of the user. They used to cost an extra round trip through
    /// `need_screenshot` in apps outside the visual-first list (Mail, Notes, Finder, Calendar, office apps).
    private static let readingCommandCues: [String] = [
        "what does", "what do ", "what did", "what's this say", "whats this say", "what is this say",
        "read this", "read the", "read me", "read out", "read it",
        "summarize", "summarise", "summary of", "tl;dr", "tldr",
        "what's in", "what is in", "whats in", "what's written", "what is written",
        "tell me what", "tell me about this", "what am i looking at",
        "translate", "proofread", "review this", "check this", "check my",
        "this email", "this message", "this mail", "this document", "this doc", "this article",
        "this pdf", "this note", "this file", "this error", "this code", "this text", "this paragraph",
        "this sentence", "this reply", "this thread", "this invoice", "this form", "this list", "this table",
        "who sent", "who wrote", "when is this", "how much is this", "is this correct", "what's wrong with this",
        "whats wrong with this", "what is wrong with this"
    ]

    /// True when the first turn should carry a screenshot because the command is about what is on screen.
    public static func commandWantsVision(_ command: String) -> Bool {
        let low = command.replacingOccurrences(of: "\u{2019}", with: "'").lowercased()
        return visualCommandCues.contains { low.contains($0) } || readingCommandCues.contains { low.contains($0) }
    }

    // MARK: - First turn that only navigates

    /// Words that point at what is on screen now ("search for this song", "paste it"): the current screen matters.
    private static let deicticWords: Set<String> = [
        "this", "that", "these", "those", "here", "it", "them", "screen", "selected", "selection", "highlighted",
        "clipboard", "copied", "paste", "current", "cursor", "above", "below"
    ]

    /// Lead verbs that leave the current screen. "switch to" is left out: switching keeps an app's state, so the
    /// screen it lands on is the one being worked in.
    private static let navigationLeads: [String] = [
        "open up ", "open ", "go to ", "go onto ", "head to ", "navigate to ", "take me to ", "pull up ",
        "bring up ", "launch ", "visit "
    ]

    /// The site or app a first-turn command opens before doing anything else ("go to youtube and play lofi",
    /// "open github.com then check my notifications"), or nil. The first step then does not depend on the screen
    /// being left, and the next turn gets a screenshot of the opened page. Conservative: the target must be a
    /// known site, a public domain or a known app, and the command must not point at anything on screen now.
    public static func navigationTarget(forFirstTurnCommand command: String) -> SpeculativeTarget? {
        let low = command.replacingOccurrences(of: "\u{2019}", with: "'").lowercased()
            .trimmingCharacters(in: .whitespacesAndNewlines)
        guard !low.isEmpty, low.count <= 200 else { return nil }
        let polite = ["please ", "can you ", "could you ", "would you ", "i want you to ", "hey ", "okay ", "ok "]
        var work = low
        var changed = true
        while changed {
            changed = false
            for lead in polite where work.hasPrefix(lead) {
                work = String(work.dropFirst(lead.count))
                changed = true
            }
        }
        guard navigationLeads.contains(where: { work.hasPrefix($0) }) else { return nil }
        let tokens = Set(work.split { !$0.isLetter && !$0.isNumber && $0 != "'" }.map(String.init))
        guard tokens.isDisjoint(with: deicticWords) else { return nil }
        if commandWantsVision(work) { return nil }
        // A bare "open youtube" is handled locally; the model sees only commands with more to do.
        guard let target = WakeAndSTTManager.extractSpeculativeTarget(from: work) else { return nil }
        return target
    }

    /// True when the target of a navigation command is already what the user is looking at, so the screenshot
    /// is what the next step acts on and must be kept.
    public static func navigationTargetAlreadyOnScreen(
        _ target: SpeculativeTarget,
        frontAppName: String,
        windowTitle: String
    ) -> Bool {
        let app = frontAppName.lowercased()
        let title = windowTitle.lowercased()
        switch target {
        case .app(let name):
            return app == name.lowercased()
        case .url(let url, let label):
            let host = (URL(string: url)?.host?.lowercased() ?? "")
                .replacingOccurrences(of: "www.", with: "")
            let lbl = label.lowercased()
            if !host.isEmpty && title.contains(host) { return true }
            if lbl.count >= 3 && title.contains(lbl) { return true }
            // Short brand names ("X") only count as the page's own title suffix ("Home / X").
            return title.hasSuffix("/ \(lbl)") || title.hasPrefix("\(lbl) /") || title == lbl
        }
    }

    /// Reason logged when a navigation turn goes without a screenshot.
    public static let navigationSkipReason = "opens another site or app first"

    /// One log line per attached screenshot, so sizes and timings can be compared between settings.
    public static func metricsLine(
        width: Int,
        height: Int,
        bytes: Int,
        captureMs: Int,
        encodeMs: Double?,
        highRes: Bool,
        reused: Bool
    ) -> String {
        let tokens = estimatedImageTokens(width: width, height: height)
        let kb = String(format: "%.0f", Double(bytes) / 1024.0)
        let encode = encodeMs.map { String(format: "encode %.0f ms", $0) } ?? "encode cached"
        let source = reused ? "reused" : "capture \(captureMs) ms"
        return "Screenshot \(width)x\(height) px, \(source), \(encode), \(kb) KB, about \(tokens) image tokens\(highRes ? ", high-res" : "")"
    }
}
