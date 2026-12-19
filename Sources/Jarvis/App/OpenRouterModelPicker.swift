import SwiftUI

struct OpenRouterModelPicker: View {
    @Binding var selection: String
    var imageSelection: Binding<String>? = nil

    @State private var models: [OpenRouterCatalog.Model] = []
    @State private var imageModels: [OpenRouterCatalog.Model] = []
    @State private var query = ""
    @State private var imageQuery = ""
    @State private var showImagePicker = false
    @State private var refreshID = 0
    @State private var loading = true
    @State private var failed = false
    @FocusState private var searching: Bool
    @FocusState private var searchingImage: Bool

    private var results: [OpenRouterCatalog.Model] {
        let term = query.trimmingCharacters(in: .whitespacesAndNewlines)
        return models.filter { $0.matches(term) }
    }

    private var imageResults: [OpenRouterCatalog.Model] {
        let term = imageQuery.trimmingCharacters(in: .whitespacesAndNewlines)
        return imageModels.filter { $0.matches(term) }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                Text("Model").fontWeight(.medium)
                Text(selection)
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
                    .truncationMode(.middle)
                    .help(selection)
                Spacer(minLength: 4)
                if loading {
                    ProgressView().controlSize(.small)
                } else {
                    Button {
                        refreshID += 1
                    } label: {
                        Image(systemName: "arrow.clockwise")
                    }
                    .buttonStyle(.plain)
                    .accessibilityLabel("Refresh OpenRouter models")
                    .help("Refresh OpenRouter models")
                }
            }

            if failed {
                Text("Couldn’t refresh OpenRouter models. Your selection is saved.")
                    .font(.caption)
                    .foregroundStyle(.orange)
            } else if !loading && !models.contains(where: { $0.id == selection }) {
                Text("This model is no longer listed. Choose another model.")
                    .font(.caption)
                    .foregroundStyle(.orange)
            }

            if !models.isEmpty {
                TextField("Search by name or model ID", text: $query)
                    .textFieldStyle(.roundedBorder)
                    .focused($searching)
                    .onSubmit {
                        if let model = results.first { select(model) }
                    }

                if results.isEmpty {
                    Text("No matching models").font(.callout).foregroundStyle(.secondary)
                } else {
                    ScrollViewReader { proxy in
                        ScrollView {
                            LazyVStack(spacing: 2) {
                                ForEach(results) { model in
                                    row(model, isSelected: model.id == selection, priceLabel: model.chatPriceLabel, priceDetail: model.pricing?.chatPriceDetail) {
                                        select(model)
                                    }
                                }
                            }
                        }
                        .frame(height: 128)
                        .onAppear { proxy.scrollTo(selection, anchor: .center) }
                        .onChange(of: query) { _, value in
                            if value.isEmpty {
                                proxy.scrollTo(selection, anchor: .center)
                            } else if let first = results.first {
                                proxy.scrollTo(first.id, anchor: .top)
                            }
                        }
                    }
                }
                Text("\(models.count) models with image input and tool calling")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }

            if let imageBinding = imageSelection {
                Divider()
                    .padding(.vertical, 2)
                imageModelSection(imageBinding: imageBinding)
            }
        }
        .task(id: refreshID) {
            loading = true
            failed = false
            do {
                let catalog = try await OpenRouterCatalog.fetchCatalog()
                guard !Task.isCancelled else { return }
                models = catalog.chatModels
                imageModels = catalog.imageModels
            } catch {
                guard !Task.isCancelled else { return }
                failed = true
            }
            loading = false
        }
    }

    @ViewBuilder
    private func imageModelSection(imageBinding: Binding<String>) -> some View {
        let currentImageID = imageBinding.wrappedValue.trimmingCharacters(in: .whitespacesAndNewlines)
        VStack(alignment: .leading, spacing: 7) {
            HStack(spacing: 6) {
                Button {
                    withAnimation(.easeInOut(duration: 0.16)) {
                        showImagePicker.toggle()
                    }
                } label: {
                    HStack(spacing: 5) {
                        Image(systemName: showImagePicker ? "chevron.down" : "chevron.right")
                            .font(.system(size: 10, weight: .semibold))
                            .foregroundStyle(.secondary)
                            .frame(width: 10)
                        Text("Image model")
                            .fontWeight(.medium)
                            .foregroundStyle(.primary)
                        Text(currentImageID.isEmpty ? "Off" : currentImageID)
                            .font(.caption)
                            .foregroundStyle(currentImageID.isEmpty ? Color.secondary.opacity(0.65) : Color.secondary)
                            .lineLimit(1)
                            .truncationMode(.middle)
                            .help(currentImageID.isEmpty ? "Optional image generation via OpenRouter" : currentImageID)
                    }
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)

                Spacer(minLength: 4)

                if !currentImageID.isEmpty {
                    Button("Off") {
                        imageBinding.wrappedValue = ""
                        searchingImage = false
                        imageQuery = ""
                    }
                    .controlSize(.mini)
                    .help("Turn off OpenRouter image generation")
                }
            }

            if showImagePicker {
                if !loading && !currentImageID.isEmpty && !imageModels.isEmpty && !imageModels.contains(where: { $0.id == currentImageID }) {
                    Text("This image model is no longer listed. Choose another or turn it off.")
                        .font(.caption)
                        .foregroundStyle(.orange)
                }

                if loading && imageModels.isEmpty {
                    Text("Loading OpenRouter image models…")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                } else if imageModels.isEmpty {
                    Text("No image-generation models loaded.")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                } else {
                    TextField("Search image models", text: $imageQuery)
                        .textFieldStyle(.roundedBorder)
                        .focused($searchingImage)
                        .onSubmit {
                            if let model = imageResults.first {
                                selectImageModel(model, binding: imageBinding)
                            }
                        }

                    if imageResults.isEmpty {
                        Text("No matching image models").font(.callout).foregroundStyle(.secondary)
                    } else {
                        ScrollViewReader { proxy in
                            ScrollView {
                                LazyVStack(spacing: 2) {
                                    ForEach(imageResults) { model in
                                        row(
                                            model,
                                            isSelected: model.id == currentImageID,
                                            priceLabel: model.imagePriceLabel,
                                            priceDetail: model.pricing?.imagePriceDetail
                                        ) {
                                            selectImageModel(model, binding: imageBinding)
                                        }
                                    }
                                }
                            }
                            .frame(height: 112)
                            .onAppear {
                                if !currentImageID.isEmpty {
                                    proxy.scrollTo(currentImageID, anchor: .center)
                                }
                            }
                            .onChange(of: imageQuery) { _, value in
                                if value.isEmpty, !currentImageID.isEmpty {
                                    proxy.scrollTo(currentImageID, anchor: .center)
                                } else if let first = imageResults.first {
                                    proxy.scrollTo(first.id, anchor: .top)
                                }
                            }
                        }
                    }
                    Text("\(imageModels.count) image models · Generated images float on screen with Copy and Save")
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
        }
    }

    private func row(
        _ model: OpenRouterCatalog.Model,
        isSelected: Bool,
        priceLabel: String?,
        priceDetail: String?,
        onSelect: @escaping () -> Void
    ) -> some View {
        let tooltip = priceDetail.map { "\(model.id)\n\($0)" } ?? model.id
        return Button(action: onSelect) {
            HStack(spacing: 6) {
                VStack(alignment: .leading, spacing: 2) {
                    Text(model.name).font(.system(size: 12, weight: .medium))
                    Text(model.id).font(.caption).foregroundStyle(.secondary)
                }
                .lineLimit(1)
                .truncationMode(.middle)
                Spacer(minLength: 4)
                if let priceLabel {
                    Text(priceLabel)
                        .font(.system(size: 10, weight: .medium, design: .monospaced))
                        .foregroundStyle(.secondary)
                        .fixedSize()
                }
                if isSelected {
                    Image(systemName: "checkmark")
                        .font(.system(size: 11, weight: .semibold))
                        .foregroundStyle(.tint)
                }
            }
            .padding(.horizontal, 9)
            .frame(height: 41)
            .background(isSelected ? Color.accentColor.opacity(0.12) : Color.clear, in: RoundedRectangle(cornerRadius: 7))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(tooltip)
        .accessibilityAddTraits(isSelected ? .isSelected : [])
    }

    private func select(_ model: OpenRouterCatalog.Model) {
        selection = model.id
        searching = false
        query = ""
    }

    private func selectImageModel(_ model: OpenRouterCatalog.Model, binding: Binding<String>) {
        binding.wrappedValue = model.id
        searchingImage = false
        imageQuery = ""
    }
}
