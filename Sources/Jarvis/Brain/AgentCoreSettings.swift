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

/// Toggle rows for the agent-core settings, kept next to the settings themselves so the Settings window only
/// needs one line to show them.
public struct AgentCoreSettingsRows: View {
    @ObservedObject private var appState: AppState

    public init(appState: AppState) {
        self.appState = appState
    }

    private func row(_ title: String, _ detail: String, isOn: Binding<Bool>) -> some View {
        Toggle(isOn: isOn) {
            VStack(alignment: .leading, spacing: 1) {
                Text(title)
                Text(detail)
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }
        }
    }

    public var body: some View {
        row(
            "Terminal & AppleScript Commands",
            "Lets Benson run shell and AppleScript steps (each one still asks first)",
            isOn: $appState.allowShellCommands
        )
        row(
            "Countdown Before Sending Messages",
            "Shows the message and where it is going, then sends after 3 seconds unless you cancel",
            isOn: $appState.confirmSends
        )
        row(
            "Screenshot on Every Turn",
            "Sends a screenshot with each step, not only in browsers and chat apps (off = fewer image tokens)",
            isOn: $appState.screenshotEveryTurn
        )
        row(
            "High-Resolution Screenshots",
            "Experimental: native resolution on Claude models. Sharper small text, bigger uploads; compare timings in the log",
            isOn: $appState.highResScreenshots
        )
        row(
            "Anthropic: Server-Side Web Search",
            "Experimental: search results arrive in the same reply. $10 per 1,000 searches; local search stays as the fallback",
            isOn: $appState.anthropicServerWebSearch
        )
        row(
            "OpenAI: Use GPT-6.1 Terra for Screenshots",
            "Stronger vision on the OpenAI route, about 10x the token price of Luna",
            isOn: $appState.openAIUseTerraForVision
        )
        row(
            "Check Finished Tasks",
            "After a change, looks for the text that proves it worked and tells you if it is missing (local, free)",
            isOn: $appState.verifyCompletionLocally
        )
        row(
            "Ask the Model to Double-Check",
            "Experimental: one extra small model call per task when there is nothing to look for locally",
            isOn: $appState.modelCompletionCheck
        )
        row(
            "Snap Near-Miss Clicks",
            "Moves a click that lands within 10 points of a button or field onto it",
            isOn: $appState.snapNearMissClicks
        )
        row(
            "Numbered Marks for Custom Models",
            "Experimental: labels controls on screenshots so non-Claude models can click by number",
            isOn: $appState.numberedMarksForCustomModels
        )
        row(
            "Countdown Before Unrequested Links",
            "After reading web or message content, links to sites you did not name wait 3 seconds",
            isOn: $appState.guardUnrequestedLinks
        )
    }
}
