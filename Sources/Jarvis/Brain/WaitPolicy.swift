import Foundation

/// Limits for local waiting (`wait_for`, and the optional `expect` on any step).
public enum WaitPolicy {
    public static let defaultWaitForTimeoutMs = 3000
    public static let defaultExpectTimeoutMs = 2500
    public static let minTimeoutMs = 200
    public static let maxTimeoutMs = 15000
    public static let pollIntervalMs = 200

    public static func clampedTimeout(_ requested: Int?, defaultMs: Int) -> Int {
        min(max(requested ?? defaultMs, minTimeoutMs), maxTimeoutMs)
    }
}
