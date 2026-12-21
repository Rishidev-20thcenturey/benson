import Foundation
import SwiftUI

/// Agent-core settings. They live on `AppState` like every other setting, but are declared here as
/// UserDefaults-backed computed properties so adding one never touches `AppState`'s initializer.
/// Each setter publishes a change, so `$appState.someSetting` bindings work in SwiftUI as usual.
public extension AppState {
    private func agentCoreBool(_ key: String, default fallback: Bool) -> Bool {
        (UserDefaults.standard.object(forKey: key) as? Bool) ?? fallback
    }

    private func setAgentCoreBool(_ value: Bool, key: String) {
        objectWillChange.send()
        UserDefaults.standard.set(value, forKey: key)
    }

    /// Whether the model may run `shell` and `applescript` actions at all (each still asks first unless it is a
    /// read-only command in an untainted session). Separate from "Instant App & Tab Shortcuts", which only
    /// controls Benson's own tab-reuse scripts. Until it is set, it follows that older toggle.
    var allowShellCommands: Bool {
        get { agentCoreBool("jarvis.allowShellCommands", default: enableShellAndAppleScript) }
        set { setAgentCoreBool(newValue, key: "jarvis.allowShellCommands") }
    }

    /// Show a 3-second countdown (with the text and where it is going) before Return, Cmd+Return or a Send
    /// button delivers a message Benson typed in a chat or mail app. Default ON.
    var confirmSends: Bool {
        get { agentCoreBool("jarvis.confirmSends", default: true) }
        set { setAgentCoreBool(newValue, key: "jarvis.confirmSends") }
    }

    /// Offer Anthropic's server-side web search tool on the Anthropic route: results arrive inside the same
    /// response instead of costing a second turn. It costs 10 USD per 1,000 searches on top of tokens, sends
    /// every turn with `tool_choice: auto`, and treats the session as web-tainted. Default OFF.
    var anthropicServerWebSearch: Bool {
        get { agentCoreBool("jarvis.anthropicServerWebSearch", default: false) }
        set { setAgentCoreBool(newValue, key: "jarvis.anthropicServerWebSearch") }
    }

    /// Use GPT-6.1 Terra instead of GPT-6 Luna for screenshot turns on the OpenAI route. Terra is the stronger
    /// vision model and costs about ten times more per token. Default OFF.
    var openAIUseTerraForVision: Bool {
        get { agentCoreBool("jarvis.openAIUseTerraForVision", default: false) }
        set { setAgentCoreBool(newValue, key: "jarvis.openAIUseTerraForVision") }
    }

    /// Attach a screenshot on every interactive turn (except pure factual first-turn commands), not only in the
    /// visual-first apps. Native apps such as TextEdit, Notes, Mail and Finder failed without one. Default ON.
    var screenshotEveryTurn: Bool {
        get { agentCoreBool("jarvis.screenshotEveryTurn", default: true) }
        set { setAgentCoreBool(newValue, key: "jarvis.screenshotEveryTurn") }
    }

    /// Send screenshots at native resolution (one image pixel per screen point, up to 2,576 px and 4,784
    /// visual tokens) to models on the high-resolution tier. Larger uploads can make each turn slower, so
    /// compare the per-turn "Screenshot ..." log lines before leaving it on. Default OFF.
    var highResScreenshots: Bool {
        get { agentCoreBool("jarvis.highResScreenshots", default: false) }
        set { setAgentCoreBool(newValue, key: "jarvis.highResScreenshots") }
    }

    /// After a task that changed something reports done, look for the text the model said should be visible
    /// and speak up only if it is missing. Local, no model call. Default ON.
    var verifyCompletionLocally: Bool {
        get { agentCoreBool("jarvis.verifyCompletionLocally", default: true) }
        set { setAgentCoreBool(newValue, key: "jarvis.verifyCompletionLocally") }
    }

    /// When the model gave nothing to look for, ask it once with a fresh screenshot whether the goal is met
    /// (one extra small model call per task that changed something). Default OFF.
    var modelCompletionCheck: Bool {
        get { agentCoreBool("jarvis.modelCompletionCheck", default: false) }
        set { setAgentCoreBool(newValue, key: "jarvis.modelCompletionCheck") }
    }

    /// Move a click that lands within 10 points of a button, link or field onto that control (checked against
    /// the live element first). Default ON.
    var snapNearMissClicks: Bool {
        get { agentCoreBool("jarvis.snapNearMissClicks", default: true) }
        set { setAgentCoreBool(newValue, key: "jarvis.snapNearMissClicks") }
    }

    /// Draw numbered marks on screenshots sent to custom (non-Claude) models, one per interactive element, so
    /// they can answer with an element id instead of pixel coordinates. Default OFF.
    var numberedMarksForCustomModels: Bool {
        get { agentCoreBool("jarvis.numberedMarksForCustomModels", default: false) }
        set { setAgentCoreBool(newValue, key: "jarvis.numberedMarksForCustomModels") }
    }

    /// Show a 3-second countdown before opening a link to a site the user did not ask for while web or
    /// message content is on screen. Default ON.
    var guardUnrequestedLinks: Bool {
        get { agentCoreBool("jarvis.guardUnrequestedLinks", default: true) }
        set { setAgentCoreBool(newValue, key: "jarvis.guardUnrequestedLinks") }
    }
}
