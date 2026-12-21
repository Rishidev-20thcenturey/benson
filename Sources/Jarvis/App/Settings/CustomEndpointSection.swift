import SwiftUI

/// The optional local or custom OpenAI-compatible endpoint (Ollama, LM Studio, MLX, oMLX, vLLM,
/// Vercel AI Gateway). Shown in the main area while it is the active provider, otherwise under
/// "Show advanced" on Model & Keys.
struct CustomEndpointSection: View {
    @ObservedObject var appState: AppState
    var focusedField: FocusState<ModelKeysSettingsPage.Field?>.Binding
    @Binding var customKeyInput: String
    @Binding var detectedModels: [String]
    @Binding var detectedModelsBaseURL: String
    @Binding var endpointStatusNote: String
    @Binding var isDetectingModels: Bool
    let keyStatusNote: String?
    let keyStatusIsWarning: Bool
    let isCheckingKey: Bool
    let onToggle: (Bool) -> Void
    let onSaveKey: () -> Void
    let onClearKey: () -> Void
    let onDismissFocus: () -> Void
    /// False while the endpoint is the active provider: the Provider section's "Use Cloud" turns it off.
    var showsToggle: Bool = true

    private var isGeminiCustomEndpoint: Bool {
        let u = appState.customBaseURL.lowercased()
        let m = appState.customModelID.lowercased()
        return u.contains("googleapis.com") || u.contains("gemini") || m.contains("gemini")
    }

    private var customEndpointWarning: String? {
        if isGeminiCustomEndpoint {
            return "Experimental. Auto uses 0-1000 coordinates for Gemini. Benson is tuned best for Claude Haiku 5.5."
        }
        let lowModel = appState.customModelID.lowercased()
        if !lowModel.contains("haiku-5-5") && !lowModel.contains("haiku-5.5") {
            return "Experimental. Benson is tuned for Claude Haiku 5.5 (or use the OpenRouter provider)."
        }
        return nil
    }

    /// True when the Custom endpoint is plain HTTP on this Mac, the one case where a saved key is
    /// sent without TLS.
    private var customEndpointIsLocalHTTP: Bool {
        guard let url = CustomOpenAIClient.resolvedEndpointURL(from: appState.customBaseURL) else { return false }
        return url.scheme?.lowercased() == "http" && CustomOpenAIClient.isLocalEndpoint(url)
    }

    var body: some View {
        Section {
            if showsToggle {
                SettingsToggle(
                    title: "Use a local or custom endpoint",
                    detail: "Experimental. Any OpenAI-compatible server, such as Ollama, LM Studio, MLX, vLLM or Vercel AI Gateway.",
                    isOn: Binding(
                        get: { appState.providerChoice == .custom },
                        set: { onToggle($0) }
                    ),
                    entry: SettingsIndex.customEndpoint
                )
            }

            if appState.providerChoice == .custom {
                if let warning = customEndpointWarning {
                    SettingsNote(text: warning, systemImage: "exclamationmark.triangle.fill", tint: .orange)
                }

                LabeledContent {
                    VStack(alignment: .trailing, spacing: 6) {
                        HStack(spacing: 5) {
                            presetChip("Ollama", url: "http://localhost:11434/v1", model: "qwen3.5:9b")
                            presetChip("LM Studio", url: "http://localhost:1234/v1", model: "local-model")
                            presetChip("MLX", url: "http://localhost:8080/v1", model: "mlx-community/Qwen3.5-4B-4bit")
                            presetChip("oMLX", url: "http://127.0.0.1:8000/v1", model: "")
                                .help("oMLX (github.com/jundot/omlx): run `omlx serve`, then Detect Models. If you started it with --api-key, paste that key below.")
                        }
                        HStack(spacing: 5) {
                            presetChip("vLLM", url: "http://localhost:8000/v1", model: "Qwen/Qwen3.8-27B")
                                .help("Local or SSH-tunneled vLLM / SGLang server (e.g. Qwen/Qwen3.8-27B or Hcompany/Holo3.1-35B-A3B)")
                            presetChip(
                                "Vercel DeepSeek 1k/s",
                                url: "https://ai-gateway.vercel.sh/v1",
                                model: "deepseek/deepseek-v4.1-flash-1017-ultrafast"
                            )
                            .help("Vercel AI Gateway: deepseek-v4.1-flash-1017-ultrafast (~1,000 tok/s, needs a Vercel AI Gateway API key)")
                        }
                    }
                } label: {
                    SettingLabel(title: "Presets", detail: "Fills in the server and model for you.")
                }
                .settingAnchor(showsToggle ? nil : SettingsIndex.customEndpoint)

                SettingsRow(title: "Base URL", detail: "Where the server listens.") {
                    TextField("Base URL", text: $appState.customBaseURL, prompt: Text("http://localhost:11434/v1"))
                        .textFieldStyle(.roundedBorder)
                        .labelsHidden()
                        .multilineTextAlignment(.leading)
                        .frame(minWidth: 200, idealWidth: 260, maxWidth: 300)
                        .focused(focusedField, equals: .customBaseURL)
                        .accessibilityLabel("Base URL")
                }

                SettingsRow(title: "Model ID", detail: "Pick a vision model, because Benson sends screenshots.") {
                    TextField("Model ID", text: $appState.customModelID, prompt: Text("qwen3.5:9b"))
                        .textFieldStyle(.roundedBorder)
                        .labelsHidden()
                        .multilineTextAlignment(.leading)
                        .frame(minWidth: 200, idealWidth: 260, maxWidth: 300)
                        .focused(focusedField, equals: .customModelID)
                        .accessibilityLabel("Model ID")
                }

                SettingsRow(
                    title: "Detect models",
                    detail: detectedModels.isEmpty && !endpointStatusNote.isEmpty
                        ? endpointStatusNote
                        : "Lists the models served at the Base URL. With none set, it looks for Ollama on this Mac."
                ) {
                    Button {
                        detectEndpointModels()
                    } label: {
                        if isDetectingModels {
                            ProgressView().controlSize(.small)
                        } else {
                            // Named for what it will do: with no server set it looks for Ollama.
                            Text(CustomOpenAIClient.modelDetectionTarget(configuredBaseURL: appState.customBaseURL).isFallback
                                 ? "Detect Ollama" : "Detect Models")
                        }
                    }
                    .help("Lists the models served at the Base URL above. With no URL, or the default OpenRouter URL, it looks for Ollama on localhost:11434 instead. Your saved key only goes to the Base URL you set.")
                    .disabled(isDetectingModels)
                }

                if !detectedModels.isEmpty {
                    VStack(alignment: .leading, spacing: 6) {
                        if !endpointStatusNote.isEmpty {
                            Text(endpointStatusNote)
                                .font(.subheadline)
                                .foregroundStyle(.secondary)
                        }
                        ScrollView(.horizontal, showsIndicators: false) {
                            HStack(spacing: 5) {
                                ForEach(detectedModels, id: \.self) { model in
                                    Button(model) {
                                        if !detectedModelsBaseURL.isEmpty {
                                            appState.customBaseURL = detectedModelsBaseURL
                                        }
                                        appState.customModelID = model
                                        endpointStatusNote = "Selected model: \(model)"
                                    }
                                    .help("Benson sends screenshots, so pick a vision model (for example Qwen-VL, GLM-4V or Pixtral).")
                                    .buttonStyle(.bordered)
                                    .controlSize(.small)
                                    .tint(model == appState.customModelID ? Color.accentColor : nil)
                                }
                            }
                        }
                    }
                }

                Picker(selection: $appState.customCoordinateSpace) {
                    ForEach(ModelCoordinateSpace.allCases) { space in
                        Text(space.shortLabel).tag(space)
                    }
                } label: {
                    SettingLabel(title: "Click coordinates", detail: coordinateDetail)
                }
                .pickerStyle(.segmented)
                .help("Click coordinate scale for custom models. Auto picks 0-1000 for Gemini, Qwen3+, Holo, and GUI-Owl; 0-1 for Moondream; exact pixels otherwise.")
                .accessibilityLabel("Click coordinates")

                SettingsKeyRow(
                    title: "API key",
                    detail: keyStatusNote ?? (appState.hasCustomKey && customEndpointIsLocalHTTP
                        ? "The saved key is sent to this local server. Remove it if the server does not need one."
                        : "Needed for cloud servers, optional on this Mac."),
                    detailTint: keyStatusNote != nil && keyStatusIsWarning ? .orange : nil,
                    placeholder: "Required for cloud; optional for localhost",
                    isSaved: appState.hasCustomKey,
                    input: $customKeyInput,
                    focus: focusedField,
                    field: .customKey,
                    onSave: onSaveKey,
                    onClear: onClearKey
                )
                if isCheckingKey {
                    HStack(spacing: 6) {
                        ProgressView().controlSize(.small)
                        Text("Checking the key…")
                            .font(.subheadline)
                            .foregroundStyle(.secondary)
                    }
                    .accessibilityElement(children: .combine)
                }
            }
        } header: {
            Text("Custom endpoint")
        }
    }

    private var coordinateDetail: String {
        if appState.customCoordinateSpace == .auto {
            let resolved = appState.customCoordinateSpace.resolved(
                modelID: appState.customModelID,
                baseURL: appState.customBaseURL
            )
            return "Auto is using \(resolved.shortLabel) for this model."
        }
        return "The scale the model answers clicks in."
    }

    private func presetChip(_ title: String, url: String, model: String) -> some View {
        let isSelected = appState.customBaseURL.trimmingCharacters(in: .whitespacesAndNewlines) == url
        return Button(title) {
            appState.customBaseURL = url
            appState.customModelID = model
            detectedModels = []
            detectedModelsBaseURL = ""
            endpointStatusNote = ""
            onDismissFocus()
        }
        .font(.system(size: 11, weight: isSelected ? .semibold : .regular))
        .buttonStyle(.bordered)
        .tint(isSelected ? Color.accentColor : nil)
        .controlSize(.small)
        .accessibilityAddTraits(isSelected ? .isSelected : [])
    }

    /// Lists the models a Custom endpoint serves with `GET {base}/models`. Works for Ollama,
    /// LM Studio, MLX servers and oMLX. Probes the Base URL the user set; with none set (or the
    /// untouched OpenRouter default) it looks for Ollama on localhost:11434, as "Detect Ollama" did.
    /// The saved Custom key follows the chat client's rule (`shouldAttachBearerKey`) and is never
    /// sent to the Ollama fallback, a server the user did not point Benson at.
    private func detectEndpointModels() {
        guard !isDetectingModels else { return }
        isDetectingModels = true
        endpointStatusNote = ""
        Task { @MainActor in
            defer { isDetectingModels = false }
            @MainActor func fail(_ note: String) {
                detectedModels = []
                detectedModelsBaseURL = ""
                endpointStatusNote = note
            }
            let target = CustomOpenAIClient.modelDetectionTarget(configuredBaseURL: appState.customBaseURL)
            let probeBase = target.baseURL
            guard let url = CustomOpenAIClient.modelsURL(from: probeBase),
                  let scheme = url.scheme?.lowercased(), scheme == "http" || scheme == "https",
                  let host = url.host, !host.isEmpty else {
                fail("Enter a valid Base URL first")
                return
            }
            var req = URLRequest(url: url)
            req.timeoutInterval = 3.0
            let apiKey = target.isFallback ? "" : (KeychainStore.load(.custom) ?? "")
            let sentKey = CustomOpenAIClient.shouldAttachBearerKey(apiKey, scheme: scheme, isLocal: CustomOpenAIClient.isLocalEndpoint(url))
            if sentKey {
                req.setValue("Bearer \(apiKey)", forHTTPHeaderField: "Authorization")
            }
            do {
                let (data, resp) = try await URLSession.shared.data(for: req)
                guard let http = resp as? HTTPURLResponse else {
                    fail("Unexpected response from \(host)")
                    return
                }
                if http.statusCode == 401 || http.statusCode == 403 {
                    fail(sentKey
                        ? "The server at \(host) rejected the saved API key. Save the correct key below (for oMLX, the one passed to --api-key)."
                        : "The server at \(host) needs an API key. Save it below (for oMLX, the one passed to --api-key).")
                    return
                }
                guard (200..<300).contains(http.statusCode),
                      let obj = try JSONSerialization.jsonObject(with: data) as? [String: Any],
                      let models = obj["data"] as? [[String: Any]] else {
                    fail(http.statusCode == 200
                        ? "Server responded, but no OpenAI-style model list"
                        : "Server responded HTTP \(http.statusCode)")
                    return
                }
                let ids = models.compactMap { $0["id"] as? String }.filter { !$0.isEmpty }
                detectedModels = ids
                detectedModelsBaseURL = probeBase
                if let first = ids.first {
                    let currentModel = appState.customModelID.trimmingCharacters(in: .whitespacesAndNewlines)
                    if target.isFallback {
                        // "Detect Ollama" found one: point Benson at it, so URL and model match.
                        appState.customBaseURL = probeBase
                        if !ids.contains(currentModel) { appState.customModelID = first }
                    } else if currentModel.isEmpty {
                        appState.customModelID = first
                    }
                }
                endpointStatusNote = ids.isEmpty
                    ? "Server is running, but no models are loaded yet"
                    : "Found \(ids.count) model(s) on \(host)"
            } catch {
                fail(target.isFallback
                    ? "No Ollama on localhost:11434. Set a Base URL above to check another server."
                    : "No server reachable at \(probeBase)")
            }
        }
    }
}
