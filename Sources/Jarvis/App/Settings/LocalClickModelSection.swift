import AppKit
import SwiftUI

public extension AppState {
    /// Optional local click model (Swooplet-Omni-2B). Default OFF. UserDefaults-backed, so it never touches
    /// `AppState`'s initializer.
    var useLocalClickModel: Bool {
        get { UserDefaults.standard.bool(forKey: LocalClickLayer.defaultsKey) }
        set {
            objectWillChange.send()
            UserDefaults.standard.set(newValue, forKey: LocalClickLayer.defaultsKey)
        }
    }

    /// Experiment: the local model is asked first for every click. Default OFF; needs the model switched on.
    var localClickHandlesAllClicks: Bool {
        get { UserDefaults.standard.bool(forKey: LocalClickLayer.allClicksDefaultsKey) }
        set {
            objectWillChange.send()
            UserDefaults.standard.set(newValue, forKey: LocalClickLayer.allClicksDefaultsKey)
        }
    }
}

/// The experimental local click model on the Local Models page, plus its search entries and its line on
/// the About page.
enum LocalClickModelSlot {
    static let isAvailable = true

    static let model = SettingsSearchEntry(
        id: "local.clickModel",
        title: "Local click model",
        page: .localModels,
        keywords: ["swooplet", "click", "experimental", "on-device", "offline", "llama", "find buttons"]
    )
    static let allClicks = SettingsSearchEntry(
        id: "local.clickModelAllClicks",
        title: "Local model handles all clicks",
        page: .localModels,
        keywords: ["swooplet", "experiment", "every click", "compare", "click log"]
    )

    static let searchEntries: [SettingsSearchEntry] = [model, allClicks]

    /// The credit line, shown with the model on Local Models.
    static let creditLine: String? = LocalClickModelInfo.credit

    struct Credit {
        let name: String
        let detail: String
        let licence: String
    }

    /// Rows under Credits on the About page.
    static let credits: [Credit] = [
        Credit(
            name: "Swooplet-Omni-2B",
            detail: "Local click model by Kareem Gameel, built on Liquid AI's LFM3-Omni-2B. Downloaded only when you switch it on.",
            licence: "LFM Open License"
        ),
        Credit(name: "llama.cpp", detail: "Runs the local click model, by the ggml authors.", licence: "MIT")
    ]
}

/// Switch, download, delete, click log and the "all clicks" experiment for the local click model.
struct LocalClickModelSection: View {
    @ObservedObject var appState: AppState
    @ObservedObject private var store = LocalClickModelStore.shared

    private var runtimeIncluded: Bool { LocalClickServer.serverBinaryURL() != nil }

    var body: some View {
        SettingsToggleWithAccessory(
            title: "Local click model",
            detail: runtimeIncluded
                ? "Finds what to click with a small model that runs on this Mac. Nothing leaves the Mac. The download is about 1.4 GB, and it needs about 1.5 GB of memory while in use."
                : "This build does not include the local model runtime.",
            detailTint: runtimeIncluded ? nil : .orange,
            isOn: Binding(
                get: { appState.useLocalClickModel },
                set: { on in
                    appState.useLocalClickModel = on
                    if on {
                        store.install()
                    } else {
                        store.cancel()
                        Task { await LocalClickServer.shared.stop(reason: "switched off") }
                    }
                }
            ),
            isToggleEnabled: runtimeIncluded || appState.useLocalClickModel,
            entry: LocalClickModelSlot.model
        ) {
            SettingsStatusBadge(text: "Experimental", tint: .orange)
        }

        if runtimeIncluded && (appState.useLocalClickModel || store.isInstalled || store.isWorking) {
            statusRows
        }

        SettingsToggle(
            title: "Local model handles all clicks",
            detail: "Experiment: asks the local model first for every click, even when Benson already knows the button, and logs how its choice compares. Safety checks still apply.",
            isOn: Binding(
                get: { appState.localClickHandlesAllClicks },
                set: { appState.localClickHandlesAllClicks = $0 }
            ),
            entry: LocalClickModelSlot.allClicks
        )
        .disabled(!(appState.useLocalClickModel && store.isInstalled))

        SettingsNote(text: LocalClickModelInfo.credit)
    }

    /// "Running, 540 MB" while the server is up (what Activity Monitor shows for it).
    private static func serverStatus() -> String {
        if let bytes = LocalClickServer.serverFootprintBytes() {
            return "Installed. Running, \(Int((Double(bytes) / 1_048_576).rounded())) MB."
        }
        return "Installed. Starts when a command needs it."
    }

    @ViewBuilder
    private var statusRows: some View {
        switch store.phase {
        case .working(let message, let fraction):
            VStack(alignment: .leading, spacing: 6) {
                SettingsRow(title: "Model", detail: fraction.map { "\(message) \(Int(($0 * 100).rounded()))%" } ?? message) {
                    if fraction == nil {
                        ProgressView().controlSize(.small)
                    }
                    Button("Cancel") { store.cancel() }
                }
                if let fraction {
                    ProgressView(value: min(max(fraction, 0), 1))
                        .controlSize(.small)
                        .accessibilityLabel("Local click model download")
                }
            }
        case .installed:
            TimelineView(.periodic(from: .now, by: 5)) { _ in
                SettingsRow(title: "Model", detail: Self.serverStatus()) {
                    Button("Show Click Log") {
                        let url = ClickPathLog.shared.persistURL ?? LocalClickServer.logFileURL()
                        if FileManager.default.fileExists(atPath: url.path) {
                            NSWorkspace.shared.activateFileViewerSelecting([url])
                        } else {
                            NSWorkspace.shared.open(url.deletingLastPathComponent())
                        }
                    }
                    .help("Each click: which path found it, how long it took and the local model's confidence")
                    Button("Delete…", role: .destructive) {
                        appState.useLocalClickModel = false
                        appState.localClickHandlesAllClicks = false
                        store.delete()
                    }
                    .accessibilityLabel("Delete the local click model")
                }
            }
        case .failed(let message):
            SettingsRow(title: "Model", detail: message, detailTint: .orange) {
                Button("Try Again") { store.install() }
            }
        case .notInstalled:
            SettingsRow(title: "Model", detail: "Not downloaded (about 1.4 GB).") {
                Button("Download") { store.install() }
            }
        }
    }
}
