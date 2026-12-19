import AppKit

/// Geometry of the Notch Command Bar. The visible bar keeps its original size and position; the
/// panel around it is larger, with transparent margins on the left, right and bottom, so the
/// drop shadow can be drawn in SwiftUI around the rounded shape (an AppKit window shadow is
/// rectangular and showed square corners outside the rounded bottom).
enum NotchBarLayout {
    static let barWidth: CGFloat = 456
    static let cornerRadius: CGFloat = 20
    /// Transparent margin on each side of the bar, wide enough for the full 3-sigma SwiftUI shadow blur.
    static let sidePadding: CGFloat = 46
    /// Transparent margin below the bar (full 3-sigma shadow blur plus its downward offset).
    static let bottomPadding: CGFloat = 54
    /// How far the bar extends past the top of the screen so no gap shows against the bezel.
    static let topBleed: CGFloat = 1
    /// Height at the top of the outline where no stroke is drawn, so the bar meets the bezel
    /// with pure black instead of a pale hairline.
    static let openTopInset: CGFloat = 3

    static func barHeight(notchTop: CGFloat) -> CGFloat {
        notchTop > 0 ? notchTop + 56 : 58
    }

    /// The bar's visible rect in AppKit screen coordinates (bottom-left origin).
    static func barFrame(screenFrame: NSRect, notchTop: CGFloat) -> NSRect {
        let height = barHeight(notchTop: notchTop)
        return NSRect(
            x: screenFrame.midX - barWidth / 2.0,
            y: screenFrame.maxY - height,
            width: barWidth,
            height: height
        )
    }

    /// The panel frame: the bar, its shadow margins, and `topBleed` above the screen edge.
    static func panelFrame(screenFrame: NSRect, notchTop: CGFloat, topBleed: CGFloat) -> NSRect {
        let bar = barFrame(screenFrame: screenFrame, notchTop: notchTop)
        return NSRect(
            x: bar.minX - sidePadding,
            y: bar.minY - bottomPadding,
            width: bar.width + sidePadding * 2.0,
            height: bar.height + bottomPadding + topBleed
        )
    }

    /// The bar's rect inside the panel's content view (top-left origin, as SwiftUI lays it out).
    static func barRectInPanel(notchTop: CGFloat, topBleed: CGFloat) -> CGRect {
        CGRect(
            x: sidePadding,
            y: 0,
            width: barWidth,
            height: barHeight(notchTop: notchTop) + topBleed
        )
    }

    /// Bleeding past the top edge is only safe when no other display sits directly above;
    /// otherwise a 1 pt black line would show along the bottom of that display.
    static func resolvedTopBleed(screenFrame: NSRect, otherScreenFrames: [NSRect]) -> CGFloat {
        let probe = NSPoint(x: screenFrame.midX, y: screenFrame.maxY + topBleed)
        let hasDisplayAbove = otherScreenFrames.contains { $0 != screenFrame && $0.insetBy(dx: 0, dy: -0.5).contains(probe) }
        return hasDisplayAbove ? 0 : topBleed
    }
}

/// Thin facade routing Notch Command Bar interactions into Benson's single unified top bar
/// (`StatusPillController`), so typing, steering, voice listening, and status share one surface.
@MainActor
public final class NotchCommandBarController: NSObject {
    public static let shared = NotchCommandBarController()

    /// Strictly above the resting bar (`statusBar + 1`) while actively typing.
    public nonisolated static var panelWindowLevel: NSWindow.Level {
        NSWindow.Level(rawValue: NSWindow.Level.statusBar.rawValue + 2)
    }

    private override init() {
        super.init()
    }

    public var isVisible: Bool {
        StatusPillController.shared.isCommandBarVisible
    }

    public func recordCommandHistory(_ raw: String) {
        StatusPillController.shared.recordCommandHistory(raw)
    }

    public func navigateHistoryUp() {
        StatusPillController.shared.navigateHistoryUp()
    }

    public func navigateHistoryDown() {
        StatusPillController.shared.navigateHistoryDown()
    }

    public func toggle() {
        StatusPillController.shared.toggleCommandBar()
    }

    public func show(preferredPreviousApp: NSRunningApplication? = nil) {
        StatusPillController.shared.showCommandBar(preferredPreviousApp: preferredPreviousApp)
    }

    public func hide(restoreFocus: Bool = false) {
        StatusPillController.shared.hideCommandBar(restoreFocus: restoreFocus)
    }
}
