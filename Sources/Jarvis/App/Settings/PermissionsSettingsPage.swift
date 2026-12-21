import AppKit
import AVFoundation
import Speech
import SwiftUI

/// Each macOS permission with its live status and a way to fix it, plus the demo and a test command.
struct PermissionsSettingsPage: View {
    @ObservedObject var appState: AppState

    private enum Field: Hashable {
        case manualCommand
    }

    @FocusState private var focusedField: Field?
    @State private var manualCommand = ""
    @State private var permissionRepairNote = ""

    var body: some View {
        SettingsForm(page: .permissions) {
            staleRepairSection

            Section {
                permissionRow(
                    title: "Microphone",
                    detail: "Hears your wake phrase and commands on this Mac.",
                    symbol: "mic.fill",
                    granted: appState.permissions.microphone,
                    actionTitle: micActionTitle,
                    pane: .microphone,
                    entry: SettingsIndex.micPermission
                ) {
                    SettingsActions.requestMicrophone(appState)
                }
                permissionRow(
                    title: "Accessibility",
                    detail: "Clicks, types, scrolls and reads labels for you.",
                    symbol: "hand.point.up.left.fill",
                    granted: appState.permissions.accessibility,
                    actionTitle: "Allow…",
                    pane: .accessibility,
                    entry: SettingsIndex.accessibilityPermission
                ) {
                    SettingsActions.requestAccessibility(appState)
                }
                permissionRow(
                    title: "Screen Recording",
                    detail: "Sees your screen, only when a task needs it.",
                    symbol: "macwindow",
                    granted: appState.permissions.screenRecording,
                    actionTitle: "Allow…",
                    pane: .screenRecording,
                    entry: SettingsIndex.screenRecordingPermission
                ) {
                    SettingsActions.requestScreenRecording(appState)
                }
            } header: {
                Text("Needed")
            } footer: {
                Text("Status updates on its own after you change it in System Settings.")
                    .foregroundStyle(.secondary)
            }

            Section {
                permissionRow(
                    title: "Keyboard shortcuts",
                    detail: appState.permissions.inputMonitoring
                        ? "Esc twice and push to talk are working."
                        : "Esc twice and push to talk need Input Monitoring (or Accessibility). The Stop button still works.",
                    detailTint: appState.permissions.inputMonitoring ? nil : .orange,
                    symbol: "keyboard",
                    granted: appState.permissions.inputMonitoring,
                    actionTitle: "Allow…",
                    pane: .inputMonitoring,
                    entry: SettingsIndex.inputMonitoringPermission
                ) {
                    SettingsActions.requestInputMonitoring(appState)
                }
                if SettingsActions.needsSpeechPermission(appState) {
                    permissionRow(
                        title: "Speech Recognition",
                        detail: "Needed by Apple Speech, the engine Benson uses right now.",
                        symbol: "waveform",
                        granted: appState.permissions.speechRecognition,
                        actionTitle: speechActionTitle,
                        pane: .speechRecognition,
                        entry: SettingsIndex.speechPermission
                    ) {
                        SettingsActions.requestSpeechRecognition(appState)
                    }
                }
            } header: {
                Text("Optional")
            }

            tryItSection
        }
    }

    private var micActionTitle: String {
        let status = AVCaptureDevice.authorizationStatus(for: .audio)
        return (status == .denied || status == .restricted) ? "Open Settings…" : "Allow…"
    }

    private var speechActionTitle: String {
        let status = SFSpeechRecognizer.authorizationStatus()
        return (status == .denied || status == .restricted) ? "Open Settings…" : "Allow…"
    }

    private func permissionRow(
        title: String,
        detail: String,
        detailTint: Color? = nil,
        symbol: String,
        granted: Bool,
        actionTitle: String,
        pane: SettingsActions.PrivacyPane,
        entry: SettingsSearchEntry,
        action: @escaping () -> Void
    ) -> some View {
        LabeledContent {
            if granted {
                HStack(spacing: 6) {
                    SettingsStatusBadge(text: "Allowed", systemImage: "checkmark", tint: .green)
                        .accessibilityLabel("\(title) allowed")
                    Button {
                        SettingsActions.openSystemSettings(pane)
                    } label: {
                        Image(systemName: "arrow.up.forward.app")
                    }
                    .buttonStyle(.borderless)
                    .help("Open \(title) in System Settings")
                    .accessibilityLabel("Open \(title) in System Settings")
                }
            } else {
                Button(actionTitle, action: action)
                    .buttonStyle(.borderedProminent)
                    .help("Click to grant \(title)")
                    .accessibilityLabel("Grant \(title) permission")
            }
        } label: {
            HStack(spacing: 10) {
                SettingsRowIcon(symbol: symbol, tint: granted ? .green : .orange)
                SettingLabel(title: title, detail: detail, detailTint: detailTint)
            }
        }
        .settingAnchor(entry)
    }

    // MARK: - Stale permissions

    /// After an update, macOS can keep showing Benson as allowed while the permission no longer
    /// applies to the new copy. This explains the remove-and-re-add step and offers to do the
    /// removal.
    @ViewBuilder
    private var staleRepairSection: some View {
        let stale = PermissionRepair.staleKinds(
            hasCompletedOnboarding: appState.hasCompletedOnboarding,
            accessibility: appState.permissions.accessibility,
            screenRecording: appState.permissions.screenRecording
        )
        if !stale.isEmpty {
            Section {
                SettingsBanner(
                    systemImage: "exclamationmark.triangle.fill",
                    tint: .orange,
                    title: "\(stale.map(\.title).joined(separator: " and ")) needs to be granted again",
                    text: PermissionRepair.explanation
                )
                ForEach(stale, id: \.rawValue) { kind in
                    SettingsRow(title: kind.title) {
                        Button("Reset Benson's Entry") {
                            permissionRepairNote = SettingsActions.repairPermission(kind, appState: appState)
                        }
                        .help("Removes Benson's old entry so macOS asks again, then opens the \(kind.title) list")
                        Button("Open Settings…") {
                            if let url = URL(string: kind.settingsURL) {
                                NSWorkspace.shared.open(url)
                            }
                        }
                    }
                }
                if !permissionRepairNote.isEmpty {
                    SettingsNote(text: permissionRepairNote, systemImage: "info.circle")
                }
            } header: {
                Text("Needs attention")
            }
        }
    }

    // MARK: - Try it

    private var tryItSection: some View {
        let demoDisabled = !SettingsActions.canTryDemo(appState)
        let prominentDemo = SettingsActions.isSetupNeeded(appState)
        return Section {
            SettingsRow(
                title: "Try the demo",
                detail: "Previews the orb, the hand-drawn overlay and a reply card offline. No key or permissions needed.",
                entry: SettingsIndex.tryDemo
            ) {
                if prominentDemo {
                    Button {
                        SettingsActions.tryDemo(appState)
                    } label: {
                        Label("Try Demo", systemImage: "play.circle")
                    }
                    .buttonStyle(.borderedProminent)
                    .disabled(demoDisabled)
                } else {
                    Button {
                        SettingsActions.tryDemo(appState)
                    } label: {
                        Label("Try Demo", systemImage: "play.circle")
                    }
                    .disabled(demoDisabled)
                }
            }

            LabeledContent {
                HStack(spacing: 8) {
                    TextField("Test command", text: $manualCommand, prompt: Text(appState.commandShortcut.placeholder))
                        .textFieldStyle(.roundedBorder)
                        .labelsHidden()
                        .multilineTextAlignment(.leading)
                        .frame(minWidth: 200, idealWidth: 260, maxWidth: 300)
                        .focused($focusedField, equals: .manualCommand)
                        .onSubmit(runManual)
                        .accessibilityLabel("Test command")
                    Button("Run", action: runManual)
                        .disabled(manualCommand.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                    if appState.phase == .acting || appState.phase == .thinking {
                        Button("Stop", role: .destructive) {
                            JarvisOrchestrator.shared.emergencyStop()
                        }
                    }
                }
            } label: {
                SettingLabel(
                    title: "Run a command",
                    detail: (appState.commandShortcut.name.map { "\($0) opens the command bar. " } ?? "")
                        + "\(appState.abortHotkey.displayName) stops Benson."
                )
            }
            .settingAnchor(SettingsIndex.testCommand)

            if let warning = appState.commandShortcut.warning {
                SettingsNote(text: warning, systemImage: "exclamationmark.triangle.fill", tint: .orange)
            }
        } header: {
            Text("Try it")
        }
    }

    private func runManual() {
        let cmd = manualCommand
        guard !cmd.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return }
        manualCommand = ""
        focusedField = nil
        SettingsActions.runCommand(cmd)
    }
}
