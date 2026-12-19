import Foundation
import os

/// One executed pointer click and how it went.
public struct ClickSample: Sendable, Equatable {
    public let model: String
    /// Whether the pre-click hit-test found an interactive element under the pointer (nil when unknown).
    public let landedOnControl: Bool?
    /// The click was within 10 points of a control and was moved onto it.
    public let snapped: Bool
    /// The pixels around the click did not change (a likely miss or a disabled control).
    public let changedNothing: Bool
    public let failed: Bool

    public init(model: String, landedOnControl: Bool?, snapped: Bool, changedNothing: Bool, failed: Bool) {
        self.model = model
        self.landedOnControl = landedOnControl
        self.snapped = snapped
        self.changedNothing = changedNothing
        self.failed = failed
    }
}

public struct ClickAccuracySummary: Sendable, Equatable {
    public var clicks = 0
    public var onControl = 0
    public var offControl = 0
    public var snapped = 0
    public var changedNothing = 0
    public var failed = 0

    /// Share of clicks with a known landing that hit a control as sent (snapped clicks count as near misses).
    public var onControlRate: Double? {
        let known = onControl + offControl
        return known > 0 ? Double(onControl) / Double(known) : nil
    }

    /// Share of clicks that needed help or visibly did nothing.
    public var troubleRate: Double {
        clicks > 0 ? Double(snapped + changedNothing + failed) / Double(clicks) : 0
    }
}

/// Scores click accuracy per model from recorded samples. Works on live samples and on any recorded list,
/// so two models can be compared on the same set of tasks.
public enum ClickAccuracy {
    public static func summarize(_ samples: [ClickSample]) -> [String: ClickAccuracySummary] {
        var out: [String: ClickAccuracySummary] = [:]
        for s in samples {
            var summary = out[s.model] ?? ClickAccuracySummary()
            summary.clicks += 1
            if let landed = s.landedOnControl {
                if landed && !s.snapped { summary.onControl += 1 } else { summary.offControl += 1 }
            }
            if s.snapped { summary.snapped += 1 }
            if s.changedNothing { summary.changedNothing += 1 }
            if s.failed { summary.failed += 1 }
            out[s.model] = summary
        }
        return out
    }

    public static func line(model: String, summary: ClickAccuracySummary) -> String {
        var parts = ["\(summary.clicks) click\(summary.clicks == 1 ? "" : "s")"]
        if summary.onControl + summary.offControl > 0 {
            parts.append("\(summary.onControl) on a control")
        }
        if summary.snapped > 0 { parts.append("\(summary.snapped) snapped") }
        if summary.changedNothing > 0 { parts.append("\(summary.changedNothing) changed nothing") }
        if summary.failed > 0 { parts.append("\(summary.failed) failed") }
        return "Click accuracy (\(model.isEmpty ? "unknown model" : model)): " + parts.joined(separator: ", ")
    }
}

/// In-memory click record for the session. Nothing is written to disk.
public final class ClickAccuracyLog: @unchecked Sendable {
    public static let shared = ClickAccuracyLog()
    public static let maxSamples = 2000

    private let lock = OSAllocatedUnfairLock(initialState: [ClickSample]())

    public init() {}

    public func record(_ sample: ClickSample) {
        lock.withLock { samples in
            samples.append(sample)
            if samples.count > Self.maxSamples {
                samples.removeFirst(samples.count - Self.maxSamples)
            }
        }
    }

    public var count: Int { lock.withLock { $0.count } }

    public var samples: [ClickSample] { lock.withLock { $0 } }

    public func reset() { lock.withLock { $0.removeAll() } }

    /// One line per model for the samples recorded after `start`, or nil when there were none.
    public func summaryLine(since start: Int) -> String? {
        let recent: [ClickSample] = lock.withLock { samples in
            start < samples.count ? Array(samples[max(0, start)...]) : []
        }
        guard !recent.isEmpty else { return nil }
        return ClickAccuracy.summarize(recent)
            .sorted { $0.key < $1.key }
            .map { ClickAccuracy.line(model: $0.key, summary: $0.value) }
            .joined(separator: " | ")
    }
}
