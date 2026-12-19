import AppKit
import Combine
import SwiftUI

/// Non-activating draggable floating panel for displaying generated images without stealing app focus.
private final class GeneratedImageFloatingPanel: NSPanel {
    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }
}

/// Manages the floating on-screen preview card for OpenRouter-generated images.
/// Creates the panel lazily when an image is shown and releases it cleanly when closed (0 MB idle RAM).
@MainActor
public final class GeneratedImagePanelController {
    public static let shared = GeneratedImagePanelController()

    private var panel: GeneratedImageFloatingPanel?
    private var cancellables: Set<AnyCancellable> = []
    private weak var boundAppState: AppState?

    private static let shadowPad: CGFloat = 24
    private static let cardWidth: CGFloat = 384

    private init() {}

    public func start(appState: AppState) {
        boundAppState = appState
        cancellables.removeAll()

        appState.$generatedImage
            .receive(on: RunLoop.main)
            .sink { [weak self] artifact in
                self?.syncPanel(with: artifact, appState: appState)
            }
            .store(in: &cancellables)

        appState.$stealthOnScreenShare
            .receive(on: RunLoop.main)
            .sink { [weak self] stealth in
                self?.panel?.sharingType = stealth ? .none : .readOnly
            }
            .store(in: &cancellables)
    }

    private func syncPanel(with artifact: GeneratedImageArtifact?, appState: AppState) {
        guard let artifact, let nsImage = NSImage(data: artifact.imageData) else {
            closePanel()
            return
        }

        let imgSize = Self.fittedPreviewSize(for: nsImage.size, maxWidth: Self.cardWidth - 20, maxHeight: 340)
        let cardHeight = imgSize.height + 76
        let totalSize = NSSize(
            width: Self.cardWidth + Self.shadowPad * 2,
            height: cardHeight + Self.shadowPad * 2
        )

        let targetPanel = ensurePanel(size: totalSize, appState: appState)
        let cardView = GeneratedImageCardView(
            artifact: artifact,
            image: nsImage,
            previewSize: imgSize,
            cardWidth: Self.cardWidth,
            shadowPad: Self.shadowPad,
            onCopy: {
                Self.copyToPasteboard(image: nsImage, data: artifact.imageData, mimeType: artifact.mimeType)
            },
            onSave: {
                Self.saveToDesktop(artifact: artifact)
            },
            onClose: {
                appState.dismissGeneratedImage()
            }
        )

        let host = NSHostingView(rootView: cardView)
        host.frame = NSRect(origin: .zero, size: totalSize)
        host.autoresizingMask = [.width, .height]
        targetPanel.contentView = host

        let origin = Self.defaultOrigin(for: totalSize)
        targetPanel.setFrame(NSRect(origin: origin, size: totalSize), display: true)
        targetPanel.sharingType = appState.stealthOnScreenShare ? .none : .readOnly
        targetPanel.orderFrontRegardless()
    }

    private func ensurePanel(size: NSSize, appState: AppState) -> GeneratedImageFloatingPanel {
        if let existing = panel {
            return existing
        }
        let created = GeneratedImageFloatingPanel(
            contentRect: NSRect(origin: Self.defaultOrigin(for: size), size: size),
            styleMask: [.borderless, .nonactivatingPanel],
            backing: .buffered,
            defer: false
        )
        created.level = .floating
        created.sharingType = appState.stealthOnScreenShare ? .none : .readOnly
        created.backgroundColor = .clear
        created.isOpaque = false
        created.hasShadow = false
        created.isMovableByWindowBackground = true
        created.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .ignoresCycle]
        created.isReleasedWhenClosed = false
        self.panel = created
        return created
    }

    private func closePanel() {
        guard let existing = panel else { return }
        existing.orderOut(nil)
        existing.contentView = nil
        existing.close()
        panel = nil
    }

    private static func fittedPreviewSize(for rawSize: NSSize, maxWidth: CGFloat, maxHeight: CGFloat) -> CGSize {
        let w = max(1, rawSize.width)
        let h = max(1, rawSize.height)
        let scale = min(maxWidth / w, maxHeight / h, 1.0)
        return CGSize(
            width: max(180, (w * scale).rounded()),
            height: max(120, (h * scale).rounded())
        )
    }

    private static func defaultOrigin(for panelSize: NSSize) -> NSPoint {
        let mouse = NSEvent.mouseLocation
        let screen = NSScreen.screens.first(where: { $0.frame.contains(mouse) }) ?? NSScreen.main ?? NSScreen.screens.first
        guard let visible = screen?.visibleFrame else {
            return NSPoint(x: 120, y: 120)
        }
        let x = (visible.maxX - panelSize.width - 12).rounded()
        let y = (visible.maxY - panelSize.height - 28).rounded()
        return NSPoint(
            x: max(visible.minX + 8, x),
            y: max(visible.minY + 8, y)
        )
    }

    public static func copyToPasteboard(image: NSImage, data: Data, mimeType: String) {
        let pb = NSPasteboard.general
        pb.clearContents()
        pb.writeObjects([image])
        if mimeType.lowercased() == "image/png" {
            pb.setData(data, forType: .png)
        } else if let tiff = image.tiffRepresentation {
            pb.setData(tiff, forType: .tiff)
        }
    }

    @discardableResult
    public static func saveToDesktop(artifact: GeneratedImageArtifact) -> URL? {
        guard let desktop = FileManager.default.urls(for: .desktopDirectory, in: .userDomainMask).first else {
            return nil
        }
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.dateFormat = "yyyyMMdd-HHmmss"
        let stamp = formatter.string(from: Date())
        let ext = artifact.fileExtension

        var candidate = desktop.appendingPathComponent("Benson-Image-\(stamp).\(ext)")
        var suffix = 2
        while FileManager.default.fileExists(atPath: candidate.path) && suffix < 100 {
            candidate = desktop.appendingPathComponent("Benson-Image-\(stamp)-\(suffix).\(ext)")
            suffix += 1
        }
        do {
            try artifact.imageData.write(to: candidate, options: .atomic)
            AppState.shared.appendLog("Saved generated image to \(candidate.lastPathComponent)")
            return candidate
        } catch {
            AppState.shared.appendLog("Failed to save generated image: \(error.localizedDescription)")
            return nil
        }
    }
}

private struct GeneratedImageCardView: View {
    let artifact: GeneratedImageArtifact
    let image: NSImage
    let previewSize: CGSize
    let cardWidth: CGFloat
    let shadowPad: CGFloat
    let onCopy: () -> Void
    let onSave: () -> URL?
    let onClose: () -> Void

    @State private var copied = false
    @State private var savedURL: URL?

    var body: some View {
        VStack(spacing: 10) {
            ZStack(alignment: .topTrailing) {
                Image(nsImage: image)
                    .resizable()
                    .aspectRatio(contentMode: .fit)
                    .frame(width: previewSize.width, height: previewSize.height)
                    .clipShape(RoundedRectangle(cornerRadius: 11, style: .continuous))
                    .frame(maxWidth: .infinity)

                Button(action: onClose) {
                    Image(systemName: "xmark")
                        .font(.system(size: 10, weight: .bold))
                        .foregroundStyle(.white.opacity(0.9))
                        .frame(width: 24, height: 24)
                        .background(Color.black.opacity(0.62), in: Circle())
                        .overlay(Circle().stroke(Color.white.opacity(0.18), lineWidth: 0.7))
                }
                .buttonStyle(.plain)
                .padding(7)
                .help("Close image preview")
                .accessibilityLabel("Close image preview")
            }

            HStack(spacing: 8) {
                VStack(alignment: .leading, spacing: 1) {
                    Text(artifact.prompt)
                        .font(.system(size: 11.5, weight: .medium))
                        .foregroundStyle(.white.opacity(0.92))
                        .lineLimit(1)
                        .truncationMode(.tail)
                    Text(subtitleText)
                        .font(.system(size: 10, design: .monospaced))
                        .foregroundStyle(.white.opacity(0.55))
                        .lineLimit(1)
                        .truncationMode(.middle)
                }
                .help("\(artifact.prompt)\nModel: \(artifact.modelID)")

                Spacer(minLength: 6)

                Button {
                    onCopy()
                    copied = true
                    Task { @MainActor in
                        try? await Task.sleep(nanoseconds: 1_600_000_000)
                        copied = false
                    }
                } label: {
                    HStack(spacing: 4) {
                        Image(systemName: copied ? "checkmark" : "doc.on.doc")
                            .font(.system(size: 10, weight: .semibold))
                        Text(copied ? "Copied" : "Copy")
                            .font(.system(size: 11, weight: .semibold))
                    }
                    .foregroundStyle(.white)
                    .padding(.horizontal, 9)
                    .padding(.vertical, 5)
                    .background(
                        copied ? Color.green.opacity(0.32) : Color.white.opacity(0.13),
                        in: RoundedRectangle(cornerRadius: 7, style: .continuous)
                    )
                }
                .buttonStyle(.plain)
                .help("Copy image to clipboard")

                Button {
                    if let existing = savedURL {
                        NSWorkspace.shared.activateFileViewerSelecting([existing])
                    } else if let url = onSave() {
                        savedURL = url
                    }
                } label: {
                    HStack(spacing: 4) {
                        Image(systemName: savedURL != nil ? "folder" : "square.and.arrow.down")
                            .font(.system(size: 10, weight: .semibold))
                        Text(savedURL != nil ? "Reveal" : "Save")
                            .font(.system(size: 11, weight: .semibold))
                    }
                    .foregroundStyle(.white)
                    .padding(.horizontal, 9)
                    .padding(.vertical, 5)
                    .background(
                        savedURL != nil ? Color.accentColor.opacity(0.36) : Color.white.opacity(0.13),
                        in: RoundedRectangle(cornerRadius: 7, style: .continuous)
                    )
                }
                .buttonStyle(.plain)
                .help(savedURL != nil ? "Reveal saved image on Desktop" : "Save image to Desktop")
            }
            .padding(.horizontal, 4)
        }
        .padding(10)
        .frame(width: cardWidth)
        .background(
            RoundedRectangle(cornerRadius: 16, style: .continuous)
                .fill(Color(white: 0.07))
        )
        .overlay(
            RoundedRectangle(cornerRadius: 16, style: .continuous)
                .stroke(Color.white.opacity(0.14), lineWidth: 0.85)
        )
        .shadow(color: .black.opacity(0.45), radius: 16, x: 0, y: 8)
        .padding(shadowPad)
    }

    private var subtitleText: String {
        if let cost = artifact.estimatedCostUSD, cost > 0 {
            return "\(artifact.modelID) · \(OpenRouterCatalog.Pricing.formatUSD(cost))"
        }
        return artifact.modelID
    }
}
