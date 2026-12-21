import AppKit
import SwiftUI

/// Owns Benson's Settings window. Closing the window tears its views down, so typed keys and
/// pending key checks never outlive it (as they never outlived the old popover).
@MainActor
public final class SettingsWindowController: NSObject, NSWindowDelegate {
    public static let shared = SettingsWindowController()

    /// Opens the first-run setup window; wired by the app delegate.
    public var onRerunSetup: (() -> Void)?
    /// Set once launch-time window restoration is over, so a restored SwiftUI Settings scene
    /// window never opens this window by itself.
    var allowsSceneRedirect = false

    private var window: NSWindow?
    let navigator = SettingsNavigator()

    private static let autosaveName = "BensonSettingsWindow"
    static let defaultSize = NSSize(width: 820, height: 620)
    static let minimumSize = NSSize(width: 720, height: 480)

    private override init() {
        super.init()
    }

    public var isVisible: Bool {
        window?.isVisible ?? false
    }

    /// Shows the window (creating it if needed) and optionally jumps to a page.
    public func show(page: SettingsPage? = nil) {
        if let page {
            navigator.searchText = ""
            navigator.show(page)
        }
        let win = window ?? makeWindow()
        window = win
        if win.contentViewController == nil {
            // Fresh views each time the window opens; keep the frame the user left it at.
            let frame = win.frame
            win.contentViewController = makeHost()
            win.setFrame(frame, display: false)
        }
        NSApp.activate()
        win.makeKeyAndOrderFront(nil)
        // Nothing starts focused, so no key field or search is selected when the window opens.
        DispatchQueue.main.async {
            win.makeFirstResponder(nil)
        }
    }

    public func close() {
        window?.performClose(nil)
    }

    private func makeHost() -> NSViewController {
        let root = SettingsRootView(
            appState: AppState.shared,
            navigator: navigator,
            onRerunSetup: { [weak self] in self?.onRerunSetup?() }
        )
        let host = NSHostingController(rootView: root)
        host.sceneBridgingOptions = [.toolbars, .title]
        return host
    }

    private func makeWindow() -> NSWindow {
        let win = NSWindow(
            contentRect: NSRect(origin: .zero, size: Self.defaultSize),
            styleMask: [.titled, .closable, .miniaturizable, .resizable, .fullSizeContentView],
            backing: .buffered,
            defer: false
        )
        win.contentViewController = makeHost()
        win.title = "Benson Settings"
        win.toolbarStyle = .unified
        win.titlebarSeparatorStyle = .automatic
        win.isReleasedWhenClosed = false
        win.isRestorable = false
        win.contentMinSize = Self.minimumSize
        win.setContentSize(Self.defaultSize)
        win.delegate = self
        win.collectionBehavior.insert(.fullScreenNone)
        if !win.setFrameUsingName(Self.autosaveName) {
            win.center()
        }
        win.setFrameAutosaveName(Self.autosaveName)
        return win
    }

    public func windowWillClose(_ notification: Notification) {
        NotificationCenter.default.post(name: .bensonSettingsWindowClosed, object: nil)
        navigator.searchText = ""
        navigator.scrollTarget = nil
        // Drop the views: their typed fields, tasks and pending key checks go with them. The
        // window itself is kept, so its saved size and position stay attached to it.
        let closing = window
        DispatchQueue.main.async {
            // Unless it was reopened in the meantime.
            guard let closing, !closing.isVisible else { return }
            closing.contentViewController = nil
        }
    }
}

/// Content of the SwiftUI `Settings` scene. ⌘, (or a restored scene window) lands here; it
/// opens the real Settings window and closes itself.
struct SettingsSceneRedirectView: View {
    var body: some View {
        Color.clear
            .frame(width: 1, height: 1)
            .onAppear {
                Task { @MainActor in
                    if SettingsWindowController.shared.allowsSceneRedirect {
                        SettingsWindowController.shared.show()
                    }
                    JarvisAppDelegate.dismissRestoredSettingsWindow()
                }
            }
    }
}
