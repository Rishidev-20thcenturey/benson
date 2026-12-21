import SwiftUI

/// What Benson can see, when it asks first, and how it drives apps.
struct PrivacySettingsPage: View {
    @ObservedObject var appState: AppState
    @EnvironmentObject private var navigator: SettingsNavigator

    private enum Field: Hashable {
        case newBlockedApp, cdpPort
    }

    @FocusState private var focusedField: Field?
    @State private var newBlockedAppInput = ""

    var body: some View {
        SettingsForm(page: .privacy) {
            privacySection
            safetySection

            SettingsAdvancedToggle(page: .privacy)
            if navigator.isAdvancedExpanded(.privacy) {
                automationSection
            }
        }
    }

    // MARK: - Privacy

    private var privacySection: some View {
        Section {
            SettingsToggle(
                title: "Privacy shield",
                detail: "Hides the apps you choose and masks keys, cards and passwords on this Mac before a screenshot is sent"
                    + (appState.lastRedactionCount > 0 ? ". Last screenshot: \(appState.lastRedactionCount) item(s) masked." : "."),
                isOn: $appState.enablePrivacyShield,
                entry: SettingsIndex.privacyShield
            )

            if appState.enablePrivacyShield {
                VStack(alignment: .leading, spacing: 8) {
                    SettingLabel(title: "Hidden apps", detail: "Left out of every screenshot while the shield is on.")
                    hiddenAppChips
                    HStack(spacing: 8) {
                        TextField("App to hide", text: $newBlockedAppInput, prompt: Text("Hide another app (for example Banking or WhatsApp)"))
                            .textFieldStyle(.roundedBorder)
                            .labelsHidden()
                            .multilineTextAlignment(.leading)
                            .focused($focusedField, equals: .newBlockedApp)
                            .onSubmit(addBlockedApp)
                            .accessibilityLabel("App to hide")
                        Button("Hide", action: addBlockedApp)
                            .disabled(newBlockedAppInput.trimmingCharacters(in: .whitespaces).isEmpty)
                    }
                }
                .settingAnchor(SettingsIndex.hiddenApps)
            }

            SettingsToggle(
                title: "Hide Benson when sharing your screen",
                detail: "Keeps the orb, top bar and drawings out of Zoom, Meet and Discord shares.",
                isOn: $appState.stealthOnScreenShare,
                entry: SettingsIndex.stealthOnScreenShare
            )
        } header: {
            Text("Privacy")
        }
    }

    private var hiddenAppChips: some View {
        FlowLayout(spacing: 6) {
            ForEach(appState.excludedAppNamesList(), id: \.self) { app in
                HStack(spacing: 4) {
                    Text(app)
                        .font(.system(size: 11.5, weight: .medium))
                    Button {
                        appState.removeExcludedApp(app)
                    } label: {
                        Image(systemName: "xmark")
                            .font(.system(size: 8.5, weight: .bold))
                            .foregroundStyle(.secondary)
                            .frame(width: 14, height: 14)
                            .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .accessibilityLabel("Stop hiding \(app)")
                }
                .padding(.leading, 9)
                .padding(.trailing, 5)
                .padding(.vertical, 4)
                .background(Capsule().fill(Color.primary.opacity(0.07)))
                .overlay(Capsule().strokeBorder(Color.primary.opacity(0.08), lineWidth: 0.5))
            }
        }
    }

    private func addBlockedApp() {
        let name = newBlockedAppInput.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !name.isEmpty else { return }
        appState.addExcludedApp(name)
        newBlockedAppInput = ""
        focusedField = nil
        SettingsActions.dismissFocus()
    }

    // MARK: - Safety

    private var safetySection: some View {
        Section("Safety") {
            SettingsToggle(
                title: "Confirm before risky actions",
                detail: "Asks you to confirm (click or say \u{201C}confirm\u{201D}) before deleting, sending or running commands. Requests that follow web or message content always ask.",
                isOn: $appState.requireVoiceConfirmation,
                entry: SettingsIndex.confirmRiskyActions
            )
            SettingsToggle(
                title: "Countdown before sending messages",
                detail: "Shows the message and where it is going, then sends after 3 seconds unless you cancel.",
                isOn: $appState.confirmSends,
                entry: SettingsIndex.countdownBeforeSending
            )
            SettingsToggle(
                title: "Countdown before unrequested links",
                detail: "After reading web or message content, links to sites you did not name wait 3 seconds.",
                isOn: $appState.guardUnrequestedLinks,
                entry: SettingsIndex.countdownBeforeLinks
            )
            SettingsToggle(
                title: "Terminal and AppleScript commands",
                detail: "Lets Benson run shell and AppleScript steps. Each one still asks first.",
                isOn: $appState.allowShellCommands,
                entry: SettingsIndex.terminalCommands
            )
        }
    }

    // MARK: - Advanced: automation

    private var automationSection: some View {
        Section("Automation") {
            SettingsToggle(
                title: "Instant app and tab shortcuts",
                detail: "Switches apps and reuses browser tabs quickly with Benson's own scripts.",
                isOn: $appState.enableShellAndAppleScript,
                entry: SettingsIndex.instantShortcuts
            )
            SettingsToggle(
                title: "Background mode",
                detail: "Prefers background Accessibility actions and scripts, and puts your pointer back after a click.",
                isOn: $appState.backgroundModeEnabled,
                entry: SettingsIndex.backgroundMode
            )
            SettingsToggleWithAccessory(
                title: "Background browser control (CDP)",
                detail: "Optional. Reads pages and opens links through the debug port of Brave, Chrome or Arc. Clicks and typing still use the front window.",
                isOn: $appState.enableBrowserCDP,
                entry: SettingsIndex.browserCDP
            ) {
                if appState.enableBrowserCDP {
                    TextField("Debugging port", value: $appState.cdpPort, format: .number, prompt: Text("9222"))
                        .textFieldStyle(.roundedBorder)
                        .labelsHidden()
                        .multilineTextAlignment(.leading)
                        .frame(width: 64)
                        .focused($focusedField, equals: .cdpPort)
                        .help("Local debugging port (default 9222)")
                        .accessibilityLabel("Debugging port")
                }
            }
        }
    }
}

/// Lays chips out in rows that wrap, left to right.
struct FlowLayout: Layout {
    var spacing: CGFloat = 6

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        let maxWidth = proposal.width ?? .infinity
        var x: CGFloat = 0
        var y: CGFloat = 0
        var rowHeight: CGFloat = 0
        var widest: CGFloat = 0
        for subview in subviews {
            let size = subview.sizeThatFits(.unspecified)
            if x > 0 && x + size.width > maxWidth {
                y += rowHeight + spacing
                x = 0
                rowHeight = 0
            }
            x += size.width + spacing
            rowHeight = max(rowHeight, size.height)
            widest = max(widest, x - spacing)
        }
        return CGSize(width: proposal.width ?? widest, height: y + rowHeight)
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        var x = bounds.minX
        var y = bounds.minY
        var rowHeight: CGFloat = 0
        for subview in subviews {
            let size = subview.sizeThatFits(.unspecified)
            if x > bounds.minX && x + size.width > bounds.maxX {
                y += rowHeight + spacing
                x = bounds.minX
                rowHeight = 0
            }
            subview.place(at: CGPoint(x: x, y: y), proposal: ProposedViewSize(size))
            x += size.width + spacing
            rowHeight = max(rowHeight, size.height)
        }
    }
}
