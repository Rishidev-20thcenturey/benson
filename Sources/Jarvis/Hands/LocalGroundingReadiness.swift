import Foundation
import os

/// "Local grounding is ready": the local click model can be relied on to find click targets right now.
///
/// True only when all of these hold:
/// - the "Local click model" switch is on,
/// - its llama-server is running with the model loaded (so a lookup costs no start-up time),
/// - recent lookups have mostly worked: of the last 20, at least half gave a target that passed the gates,
///   and none of the last 3 failed outright (timeout, server error, malformed answer). With fewer than 5
///   lookups so far there is no evidence against it, so it counts as fine.
///
/// Thread-safe and cheap (one lock, no disk or network), so any code may read it at any time. It is meant
/// for deciding when a cloud request can be lighter (for example skipping a screenshot) because clicks can
/// be grounded on the Mac. It changes nothing by itself.
public enum LocalGroundingReadiness {
    public struct Snapshot: Sendable, Equatable {
        public let switchedOn: Bool
        public let serverLoaded: Bool
        /// Share of recent lookups that gave a usable target, nil before the first one.
        public let recentSuccessRate: Double?
        public let recentLookups: Int
        public let recentHardFailures: Int
        public let isReady: Bool
    }

    public enum Outcome: Sendable, Equatable {
        /// The model gave a target that passed its gates.
        case usable
        /// It answered, but nothing passed the gates (often a target that is not on screen).
        case notUsable
        /// Timeout, server error or malformed answer.
        case failed
    }

    public static let window = 20
    public static let minimumSamples = 5
    public static let minimumSuccessRate = 0.5

    private struct State {
        var serverLoaded = false
        var outcomes: [Outcome] = []
    }

    private static let state = OSAllocatedUnfairLock(initialState: State())

    public static func setServerLoaded(_ loaded: Bool) {
        state.withLock { $0.serverLoaded = loaded }
    }

    public static func record(_ outcome: Outcome) {
        state.withLock { st in
            st.outcomes.append(outcome)
            if st.outcomes.count > window { st.outcomes.removeFirst(st.outcomes.count - window) }
        }
    }

    public static func reset() {
        state.withLock { $0 = State() }
    }

    /// Pure rule behind `isReady`, for tests.
    public static func evaluate(switchedOn: Bool, serverLoaded: Bool, outcomes: [Outcome]) -> Snapshot {
        let recent = Array(outcomes.suffix(window))
        let usable = recent.filter { $0 == .usable }.count
        let rate: Double? = recent.isEmpty ? nil : Double(usable) / Double(recent.count)
        let hardRecent = recent.suffix(3).filter { $0 == .failed }.count
        let rateOK = recent.count < minimumSamples || (rate ?? 1) >= minimumSuccessRate
        let ready = switchedOn && serverLoaded && rateOK && hardRecent == 0
        return Snapshot(
            switchedOn: switchedOn,
            serverLoaded: serverLoaded,
            recentSuccessRate: rate,
            recentLookups: recent.count,
            recentHardFailures: recent.filter { $0 == .failed }.count,
            isReady: ready
        )
    }

    public static func snapshot() -> Snapshot {
        let st = state.withLock { $0 }
        return evaluate(switchedOn: LocalClickLayer.isSwitchedOn, serverLoaded: st.serverLoaded, outcomes: st.outcomes)
    }

    /// The signal: toggle on, server loaded, recent success rate fine.
    public static var isReady: Bool { snapshot().isReady }
}
