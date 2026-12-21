import AppKit
import SwiftUI

public extension AppState {
    /// Optional local click model (Swooplet-Omni-2B). Default OFF. Declared here, UserDefaults-backed, so it
    /// never touches `AppState`'s initializer.
    var useLocalClickModel: Bool {
        get { UserDefaults.standard.bool(forKey: LocalClickLayer.defaultsKey) }
        set {
            objectWillChange.send()
            UserDefaults.standard.set(newValue, forKey: LocalClickLayer.defaultsKey)
        }
    }
}

/// Settings row for the local click model: the switch, a short explanation, the download and the credit.
public struct LocalClickSettingsRow: View {
    @ObservedObject private var appState: AppState
    @ObservedObject private var store = LocalClickModelStore.shared

    public init(appState: AppState) {
        self.appState = appState
    }

    private var runtimeIncluded: Bool { LocalClickServer.serverBinaryURL() != nil }

    public var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            Toggle(isOn: Binding(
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
            )) {
                VStack(alignment: .leading, spacing: 1) {
                    Text("Local Click Model (Experimental)")
                    Text("Finds what to click with a small model that runs on this Mac. Nothing leaves the Mac. The download is about 1.4 GB, and it needs about 1.5 GB of memory while in use.")
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
            .disabled(!runtimeIncluded && !appState.useLocalClickModel)

            if !runtimeIncluded {
                Text("This build does not include the local model runtime.")
                    .font(.caption2)
                    .foregroundStyle(.orange)
            } else if appState.useLocalClickModel || store.isInstalled || store.isWorking {
                statusRow
            }

            Text(LocalClickModelInfo.credit)
                .font(.caption2)
                .foregroundStyle(.tertiary)
                .fixedSize(horizontal: false, vertical: true)
        }
        .onAppear { store.refresh() }
    }

    /// "Running, 540 MB" while the server is up (what Activity Monitor shows for it), else when it starts.
    private static func serverStatus() -> String {
        if let bytes = LocalClickServer.serverFootprintBytes() {
            return "Model installed. Running, \(Int((Double(bytes) / 1_048_576).rounded())) MB."
        }
        return "Model installed. Starts when a command needs it."
    }

    @ViewBuilder
    private var statusRow: some View {
        switch store.phase {
        case .working(let message, let fraction):
            HStack(spacing: 8) {
                if let fraction {
                    ProgressView(value: min(max(fraction, 0), 1))
                        .frame(maxWidth: 160)
                    Text("\(message) \(Int((fraction * 100).rounded()))%")
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                } else {
                    ProgressView().controlSize(.mini)
                    Text(message)
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                }
                Spacer()
                Button("Cancel") { store.cancel() }
                    .controlSize(.mini)
            }
        case .installed:
            HStack(spacing: 8) {
                TimelineView(.periodic(from: .now, by: 5)) { _ in
                    Text(Self.serverStatus())
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                }
                Spacer()
                Button("Show Click Log") {
                    let url = ClickPathLog.shared.persistURL ?? LocalClickServer.logFileURL()
                    if FileManager.default.fileExists(atPath: url.path) {
                        NSWorkspace.shared.activateFileViewerSelecting([url])
                    } else {
                        NSWorkspace.shared.open(url.deletingLastPathComponent())
                    }
                }
                .controlSize(.mini)
                .help("Each click: which path found it, how long it took and the local model's confidence")
                Button("Delete Model", role: .destructive) {
                    appState.useLocalClickModel = false
                    store.delete()
                }
                    .controlSize(.mini)
            }
        case .failed(let message):
            HStack(spacing: 8) {
                Text(message)
                    .font(.caption2)
                    .foregroundStyle(.orange)
                    .fixedSize(horizontal: false, vertical: true)
                Spacer()
                Button("Try Again") { store.install() }
                    .controlSize(.mini)
            }
        case .notInstalled:
            HStack(spacing: 8) {
                Text("Model not downloaded.")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
                Spacer()
                Button("Download (1.4 GB)") { store.install() }
                    .controlSize(.mini)
            }
        }
    }
}
