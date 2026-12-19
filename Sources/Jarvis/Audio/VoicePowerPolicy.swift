import Foundation

/// How hard the always-on voice loop is allowed to work right now. In Low Power Mode or under
/// serious thermal pressure Benson eases off: the big speech model is released as soon as the
/// session sleeps, speculative work (early drafts, early refinement) is skipped, and the open
/// mic closes sooner.
public struct VoicePowerPolicy: Equatable, Sendable {
    public var lowPowerMode: Bool
    public var thermalPressure: Bool

    public init(lowPowerMode: Bool, thermalPressure: Bool) {
        self.lowPowerMode = lowPowerMode
        self.thermalPressure = thermalPressure
    }

    /// Reads the live system state. Cheap enough to call per utterance.
    public static var current: VoicePowerPolicy {
        let info = ProcessInfo.processInfo
        let thermal = info.thermalState
        return VoicePowerPolicy(
            lowPowerMode: info.isLowPowerModeEnabled,
            thermalPressure: thermal == .serious || thermal == .critical
        )
    }

    public var isConstrained: Bool { lowPowerMode || thermalPressure }

    /// Seconds the refining speech model stays in memory after the session goes dormant, so the
    /// first command after a short pause does not wait for a reload.
    public static let defaultParakeetLingerSeconds: Double = 300

    public var parakeetLingerSeconds: Double {
        isConstrained ? 0 : Self.defaultParakeetLingerSeconds
    }

    /// Open-session idle time before the mic returns to wake-word only.
    public func openSessionIdleSeconds(base: Int) -> Int {
        isConstrained ? max(20, base / 2) : base
    }

    /// One-line description for the activity log and diagnostics.
    public var summary: String {
        switch (lowPowerMode, thermalPressure) {
        case (false, false): return "normal"
        case (true, false): return "easing off (Low Power Mode)"
        case (false, true): return "easing off (thermal pressure)"
        case (true, true): return "easing off (Low Power Mode, thermal pressure)"
        }
    }
}
