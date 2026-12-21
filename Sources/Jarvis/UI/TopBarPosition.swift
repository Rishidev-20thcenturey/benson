import AppKit
import CoreGraphics

// MARK: - Where the user put the bar

/// Where the top bar sits on one display.
public enum TopBarSpot: Equatable, Sendable, Codable {
    /// Centered under the menu bar (and the notch). The default.
    case topCenter
    /// The old "Top Left" slot.
    case topLeft
    /// The old "Top Right" slot.
    case topRight
    /// Anywhere else. `x` and `y` place the bar within the room it has inside the display's visible
    /// frame: x 0 is flush left and 1 flush right, y 0 is just under the menu bar and 1 just above
    /// the Dock. Fractions keep the spot sensible when the resolution changes.
    case custom(x: Double, y: Double)

    /// The three spots the old left, center and right setting offered. Dragging near one snaps to it.
    public static let snapSpots: [TopBarSpot] = [.topCenter, .topLeft, .topRight]

    init(legacy placement: StatusPillPlacement) {
        switch placement {
        case .topLeft: self = .topLeft
        case .topCenter: self = .topCenter
        case .topRight: self = .topRight
        }
    }

    /// The old setting this spot matches, if any.
    var legacyPlacement: StatusPillPlacement? {
        switch self {
        case .topLeft: return .topLeft
        case .topCenter: return .topCenter
        case .topRight: return .topRight
        case .custom: return nil
        }
    }

    public var displayName: String {
        switch self {
        case .topCenter: return "Top center"
        case .topLeft: return "Top left"
        case .topRight: return "Top right"
        case .custom: return "Moved"
        }
    }
}

/// The bar's spot on every display the user moved it on, remembered separately for each display.
public struct TopBarPositions: Equatable, Sendable, Codable {
    public static let storageKey = "jarvis.topBar.positions"
    /// The old left, center or right setting. Read once to migrate; never written again.
    public static let legacyPlacementKey = "jarvis.statusPillPlacement"

    /// Spot for any display the user has not moved the bar on. Top center, unless the old
    /// setting said left or right.
    public var fallback: TopBarSpot
    /// Spots the user dragged the bar to, by display (see `TopBarDisplay.key(for:)`).
    public var byDisplay: [String: TopBarSpot]

    public init(fallback: TopBarSpot = .topCenter, byDisplay: [String: TopBarSpot] = [:]) {
        self.fallback = fallback
        self.byDisplay = byDisplay
    }

    /// Top center everywhere.
    public static let standard = TopBarPositions()

    /// The spot for a display. A display that is not remembered, or no display at all, gets the
    /// fallback.
    public func spot(forDisplay key: String?) -> TopBarSpot {
        guard let key, let stored = byDisplay[key] else { return fallback }
        return stored
    }

    public mutating func setSpot(_ spot: TopBarSpot, forDisplay key: String) {
        byDisplay[key] = spot
    }

    public var isTopCenterEverywhere: Bool {
        fallback == .topCenter && byDisplay.values.allSatisfy { $0 == .topCenter }
    }

    /// Short state for Settings: "Top center", "Top left", "Moved", "Moved on 2 displays".
    public func summary(forDisplay key: String?) -> String {
        if isTopCenterEverywhere { return TopBarSpot.topCenter.displayName }
        let movedDisplays = byDisplay.values.filter { $0 != .topCenter }.count
        if fallback == .topCenter, movedDisplays > 1 {
            return "Moved on \(movedDisplays) displays"
        }
        return spot(forDisplay: key).displayName
    }

    /// One line for diagnostics.
    public var diagnosticsSummary: String {
        let moved = byDisplay.values.filter { $0 != .topCenter }.count
        return "\(fallback.displayName.lowercased()), \(moved) display\(moved == 1 ? "" : "s") moved"
    }

    // MARK: Storage

    /// Reads the saved spots. Without any, migrates the old left, center or right setting so the
    /// bar stays exactly where it was.
    public static func load(from defaults: UserDefaults) -> TopBarPositions {
        if let data = defaults.data(forKey: storageKey),
           let decoded = try? JSONDecoder().decode(TopBarPositions.self, from: data) {
            return decoded
        }
        let legacy = StatusPillPlacement(rawValue: defaults.string(forKey: legacyPlacementKey) ?? "") ?? .topCenter
        return TopBarPositions(fallback: TopBarSpot(legacy: legacy))
    }

    public func save(to defaults: UserDefaults) {
        guard let data = try? JSONEncoder().encode(self) else { return }
        defaults.set(data, forKey: Self.storageKey)
    }
}

// MARK: - Displays

/// A display as the bar sees it, in AppKit screen coordinates (origin at the bottom left).
public struct TopBarScreen: Equatable, Sendable {
    public var key: String
    public var frame: CGRect
    /// The frame minus the menu bar and the Dock.
    public var visibleFrame: CGRect
    /// Height of the notch, 0 without one.
    public var safeAreaTop: CGFloat

    public init(key: String, frame: CGRect, visibleFrame: CGRect, safeAreaTop: CGFloat = 0) {
        self.key = key
        self.frame = frame
        self.visibleFrame = visibleFrame
        self.safeAreaTop = safeAreaTop
    }
}

enum TopBarDisplay {
    /// A stable name for a display: its UUID, which survives reboots and resolution changes.
    static func key(for screen: NSScreen) -> String {
        let number = screen.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? NSNumber
        guard let id = number?.uint32Value else { return "screen-\(screen.localizedName)" }
        if let uuid = CGDisplayCreateUUIDFromDisplayID(id)?.takeRetainedValue(),
           let text = CFUUIDCreateString(nil, uuid) as String? {
            return text
        }
        return "display-\(id)"
    }

    static func screen(_ screen: NSScreen) -> TopBarScreen {
        TopBarScreen(
            key: key(for: screen),
            frame: screen.frame,
            visibleFrame: screen.visibleFrame,
            safeAreaTop: screen.safeAreaInsets.top
        )
    }
}

// MARK: - Geometry (pure)

/// The maths behind placing, dragging, snapping and clamping the bar. Everything is in AppKit
/// screen coordinates, and "bar frame" means the visible pill at rest, not its window.
public enum TopBarGeometry {
    /// Room kept between the bar and the sides of the screen or the Dock.
    public static let edgeMargin: CGFloat = 8
    /// Gap between the menu bar and the top of the bar, as before (2 pt window gap and 6 pt padding).
    public static let gapBelowMenuBar: CGFloat = 8
    /// The old side slots put the bar's center this far from the screen's edge (an 8 pt margin plus
    /// half of the old 420 pt window).
    public static let legacySideCenterInset: CGFloat = 218
    /// A drag that brings the bar within this many points of a snap spot lands on it.
    public static let snapDistance: CGFloat = 24
    /// A press that moves less than this is a click, never a drag.
    public static let dragThreshold: CGFloat = 5

    /// Where the bar may go on a display: inside the visible frame, so never under the menu bar
    /// (or the notch) or the Dock.
    public static func bounds(on screen: TopBarScreen) -> CGRect {
        let menuBarBottom = min(screen.visibleFrame.maxY, screen.frame.maxY - max(screen.safeAreaTop, 26))
        let top = menuBarBottom - gapBelowMenuBar
        let bottom = screen.visibleFrame.minY + edgeMargin
        let left = screen.visibleFrame.minX + edgeMargin
        let right = screen.visibleFrame.maxX - edgeMargin
        return CGRect(x: left, y: bottom, width: max(0, right - left), height: max(0, top - bottom))
    }

    /// Moves `rect` the least distance that puts it fully inside `bounds`. Too wide or too tall, it
    /// keeps to the left or the top.
    public static func clamp(_ rect: CGRect, into bounds: CGRect) -> CGRect {
        var result = rect
        if rect.width >= bounds.width {
            result.origin.x = bounds.minX
        } else {
            result.origin.x = min(max(rect.minX, bounds.minX), bounds.maxX - rect.width)
        }
        if rect.height >= bounds.height {
            result.origin.y = bounds.maxY - rect.height
        } else {
            result.origin.y = min(max(rect.minY, bounds.minY), bounds.maxY - rect.height)
        }
        return result
    }

    /// The bar's frame for a spot, kept fully on screen.
    public static func barFrame(for spot: TopBarSpot, barSize: CGSize, on screen: TopBarScreen) -> CGRect {
        let area = bounds(on: screen)
        let w = barSize.width
        let h = barSize.height
        let raw: CGRect
        switch spot {
        case .topCenter:
            raw = CGRect(x: screen.frame.midX - w / 2, y: area.maxY - h, width: w, height: h)
        case .topLeft:
            raw = CGRect(x: screen.frame.minX + legacySideCenterInset - w / 2, y: area.maxY - h, width: w, height: h)
        case .topRight:
            raw = CGRect(x: screen.frame.maxX - legacySideCenterInset - w / 2, y: area.maxY - h, width: w, height: h)
        case .custom(let x, let y):
            let roomX = max(0, area.width - w)
            let roomY = max(0, area.height - h)
            raw = CGRect(
                x: area.minX + roomX * CGFloat(unit(x)),
                y: area.maxY - h - roomY * CGFloat(unit(y)),
                width: w,
                height: h
            )
        }
        return clamp(raw.withWholePointOrigin, into: area)
    }

    /// The snap spot within `snapDistance` of a bar frame, nearest first.
    public static func snapSpot(near frame: CGRect, on screen: TopBarScreen) -> TopBarSpot? {
        var best: (spot: TopBarSpot, distance: CGFloat)?
        for spot in TopBarSpot.snapSpots {
            let target = barFrame(for: spot, barSize: frame.size, on: screen)
            let distance = hypot(target.midX - frame.midX, target.maxY - frame.maxY)
            if distance <= snapDistance, distance < (best?.distance ?? .greatestFiniteMagnitude) {
                best = (spot, distance)
            }
        }
        return best?.spot
    }

    /// Where to show the bar while it is dragged to `proposed`: on screen, and pulled onto a snap
    /// spot when close to one.
    public static func draggedBarFrame(proposed: CGRect, on screen: TopBarScreen) -> CGRect {
        let clamped = clamp(proposed, into: bounds(on: screen))
        if let snap = snapSpot(near: clamped, on: screen) {
            return barFrame(for: snap, barSize: proposed.size, on: screen)
        }
        return clamped
    }

    /// The spot to remember for a bar dropped at `frame`.
    public static func spot(forBarFrame frame: CGRect, on screen: TopBarScreen) -> TopBarSpot {
        let area = bounds(on: screen)
        let clamped = clamp(frame, into: area)
        if let snap = snapSpot(near: clamped, on: screen) { return snap }
        let roomX = area.width - frame.width
        let roomY = area.height - frame.height
        let x = roomX > 0 ? (clamped.minX - area.minX) / roomX : 0.5
        let y = roomY > 0 ? (area.maxY - clamped.maxY) / roomY : 0
        return .custom(x: rounded(Double(x)), y: rounded(Double(y)))
    }

    /// Cards (the confirmation, the background tab preview and replies) open above the bar when it
    /// sits in the lower half of its display, and below it otherwise.
    public static func cardsOpenAbove(barFrame: CGRect, on screen: TopBarScreen) -> Bool {
        barFrame.midY < screen.visibleFrame.midY
    }

    /// How far to shift something `width` wide, centered on the bar, so it stays inside the
    /// bounds. `leftRoom` and `rightRoom` are the distances from the bar's center to each side.
    public static func centeringOffset(width: CGFloat, leftRoom: CGFloat, rightRoom: CGFloat) -> CGFloat {
        let half = width / 2
        if half > leftRoom { return half - leftRoom }
        if half > rightRoom { return rightRoom - half }
        return 0
    }

    /// The display a bar centered at `point` belongs to: the one containing it, else the nearest.
    public static func screenIndex(for point: CGPoint, in frames: [CGRect]) -> Int? {
        if let inside = frames.firstIndex(where: { $0.contains(point) }) { return inside }
        var best: (index: Int, distance: CGFloat)?
        for (index, frame) in frames.enumerated() {
            let dx = max(frame.minX - point.x, 0, point.x - frame.maxX)
            let dy = max(frame.minY - point.y, 0, point.y - frame.maxY)
            let distance = hypot(dx, dy)
            if distance < (best?.distance ?? .greatestFiniteMagnitude) {
                best = (index, distance)
            }
        }
        return best?.index
    }

    /// The display for the bar: the one it was pinned to while still connected, else the one in
    /// use, else the main display (the first). Returns nil only without displays.
    public static func screenIndex(pinnedFrame: CGRect?, mouseLocation: CGPoint, frames: [CGRect]) -> Int? {
        if let pinnedFrame, let pinned = frames.firstIndex(of: pinnedFrame) { return pinned }
        if let inUse = frames.firstIndex(where: { $0.contains(mouseLocation) }) { return inUse }
        return frames.isEmpty ? nil : 0
    }

    private static func unit(_ value: Double) -> Double {
        guard value.isFinite else { return 0.5 }
        return min(1, max(0, value))
    }

    private static func rounded(_ value: Double) -> Double {
        (min(1, max(0, value)) * 10_000).rounded() / 10_000
    }
}

private extension CGRect {
    /// Whole-point origin without changing the size, so the bar stays crisp.
    var withWholePointOrigin: CGRect {
        CGRect(x: origin.x.rounded(), y: origin.y.rounded(), width: width, height: height)
    }
}

// MARK: - Form (pure)

/// How big the bar is drawn.
public enum TopBarForm: Equatable, Sendable {
    /// At rest at top center on a display with a notch: exactly the notch's width, flush with it
    /// and black, so it reads as part of the notch.
    case notch
    /// At rest anywhere else: a small pill.
    case compact
    /// The full bar ("Ask Benson…", Benson's status, typing).
    case full
}

/// When the bar rests small and when it opens up.
public enum TopBarFormPolicy {
    /// Visible strip of the notch-width bar below the notch itself.
    public static let notchLip: CGFloat = 4
    public static let notchCornerRadius: CGFloat = 10
    public static let compactSize = CGSize(width: 96, height: 24)

    public struct Inputs: Equatable, Sendable {
        public var mode: UnifiedBarDisplayMode
        /// The pointer is on the bar, or left it a moment ago.
        public var isPointerHolding: Bool = false
        /// Benson finished a moment ago, so the bar waits before shrinking.
        public var isHeldOpen: Bool = false
        public var isDragging: Bool = false
        public var isReplyShowing: Bool = false
        public var isMenuBarPanelOpen: Bool = false
        public var spot: TopBarSpot = .topCenter
        public var hasNotch: Bool = false

        public init(
            mode: UnifiedBarDisplayMode,
            isPointerHolding: Bool = false,
            isHeldOpen: Bool = false,
            isDragging: Bool = false,
            isReplyShowing: Bool = false,
            isMenuBarPanelOpen: Bool = false,
            spot: TopBarSpot = .topCenter,
            hasNotch: Bool = false
        ) {
            self.mode = mode
            self.isPointerHolding = isPointerHolding
            self.isHeldOpen = isHeldOpen
            self.isDragging = isDragging
            self.isReplyShowing = isReplyShowing
            self.isMenuBarPanelOpen = isMenuBarPanelOpen
            self.spot = spot
            self.hasNotch = hasNotch
        }
    }

    /// The small form at rest: the notch's width at top center on a display with a notch, a
    /// compact pill everywhere else (no notch, or moved away from top center).
    public static func restingForm(spot: TopBarSpot, hasNotch: Bool) -> TopBarForm {
        spot == .topCenter && hasNotch ? .notch : .compact
    }

    /// True while something other than the pointer needs the full bar: typing, listening,
    /// working, a confirmation, the undo chip, the open mic, a reply, or a drag.
    public static func needsFullBar(_ inputs: Inputs) -> Bool {
        switch inputs.mode {
        case .typing, .working, .undoChip, .ready(isOpenMic: true):
            return true
        case .ready(isOpenMic: false):
            return inputs.isReplyShowing || inputs.isDragging
        case .hidden:
            return false
        }
    }

    public static func form(_ inputs: Inputs) -> TopBarForm {
        if needsFullBar(inputs) { return .full }
        let resting = restingForm(spot: inputs.spot, hasNotch: inputs.hasNotch)
        // The menu bar panel drops from the right of the menu bar: an idle bar shrinks out of its way.
        if inputs.isMenuBarPanelOpen { return resting }
        if inputs.isPointerHolding || inputs.isHeldOpen { return .full }
        return resting
    }

    /// The bar's size in a form. `fullSize` is the full bar's size in the current state.
    public static func size(for form: TopBarForm, fullSize: CGSize, notchWidth: CGFloat, notchHeight: CGFloat, topBleed: CGFloat) -> CGSize {
        switch form {
        case .notch: return CGSize(width: notchWidth, height: topBleed + notchHeight + notchLip)
        case .compact: return compactSize
        case .full: return fullSize
        }
    }
}

extension TopBarGeometry {
    /// How far to move `content` sideways so it stays clear of `obstacle` (the menu bar panel)
    /// and inside `bounds`. 0 when they do not touch; nil when there is no room on either side.
    public static func sidewaysClearance(for content: CGRect, avoiding obstacle: CGRect, within bounds: CGRect, gap: CGFloat = 8) -> CGFloat? {
        let blocked = obstacle.insetBy(dx: -gap, dy: -gap)
        guard content.intersects(blocked) else { return 0 }
        let toLeft = blocked.minX - content.maxX
        if content.minX + toLeft >= bounds.minX { return toLeft }
        let toRight = blocked.maxX - content.minX
        if content.maxX + toRight <= bounds.maxX { return toRight }
        return nil
    }
}
