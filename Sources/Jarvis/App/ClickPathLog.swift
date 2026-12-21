import Foundation
import os

/// Which path found a click target.
public enum ClickPath: String, Codable, Sendable, CaseIterable {
    /// The label matched an element in the accessibility list.
    case accessibility
    /// The planner named an element id from the accessibility list.
    case accessibilityID = "accessibility-id"
    /// The label matched after a fresh accessibility look.
    case accessibilityFresh = "accessibility-fresh"
    /// On-screen text found by local OCR.
    case ocr
    /// The local model picked from the accessibility list.
    case localList = "local-list"
    /// The local model found it on a screenshot (with the close-up).
    case localScreenshot = "local-screenshot"
    /// Cloud grounding (Jev) located it.
    case cloudGrounding = "cloud-grounding"
    /// The cloud planner gave screen coordinates itself.
    case cloudCoordinates = "cloud-coordinates"
    /// Nothing found it.
    case none
}

/// One resolved (or unresolved) click, for the owner's local test of the click layer.
public struct ClickPathRecord: Codable, Equatable, Sendable {
    public var at: Date
    /// The step: `press`, `ocr_click`, `click`, ... or `tier0` for a command handled before the planner.
    public var op: String
    public var path: ClickPath
    /// Time to find the target, in milliseconds (for `press`, from the start of the step to the click).
    public var ms: Int
    /// The local model's confidence when it was asked (0...1).
    public var localConfidence: Double?
    /// Why the local model's answer was not used, or how it was used.
    public var localNote: String?
    /// Short, Privacy Shield redacted label that was asked for.
    public var target: String?
    public var failed: Bool
    /// Time per step of the search ("ocr 1.4 s, list skipped, capture 150 ms, first look 1.1 s, close-up 0.5 s").
    public var phases: String?

    // "Local model handles all clicks" experiment: what each side chose and how long it took.
    public var experiment: Bool?
    public var normalPath: ClickPath?
    public var normalTarget: String?
    public var normalMs: Int?
    public var localPath: ClickPath?
    public var localTarget: String?
    public var localMs: Int?
    /// Same element, or within a few points of each other. nil when one side found nothing.
    public var agree: Bool?

    // Check of a planner's pixel click against its label.
    /// Where the planner wanted to click (global points).
    public var originalPoint: String?
    /// "matches", "nothing to compare", "mismatch, kept" or "mismatch, corrected".
    public var verdict: String?
    /// Where the click went instead, when it was corrected.
    public var correctedPoint: String?
    /// Time for the accessibility check under the point.
    public var checkMs: Int?

    public init(at: Date = Date(), op: String, path: ClickPath, ms: Int, localConfidence: Double? = nil, localNote: String? = nil, target: String? = nil, failed: Bool = false) {
        self.at = at
        self.op = op
        self.path = path
        self.ms = ms
        self.localConfidence = localConfidence
        self.localNote = localNote
        self.target = target
        self.failed = failed
    }
}

/// Records which path resolved each click, how long it took and the local model's confidence.
/// Written only to `~/Library/Logs/Benson/click-paths.jsonl` (owner-only, last 500 lines). Nothing is sent anywhere.
public final class ClickPathLog: @unchecked Sendable {
    public static let shared = ClickPathLog(
        persistURL: FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Logs/Benson/click-paths.jsonl")
    )

    public static let maxHistory = 100
    private static let maxPersistedLines = 500

    public let persistURL: URL?
    private let state = OSAllocatedUnfairLock(initialState: [ClickPathRecord]())
    private let writeQueue = DispatchQueue(label: "com.kenveroworks.benson.clickpaths", qos: .utility)

    public init(persistURL: URL? = nil) {
        self.persistURL = persistURL
    }

    public func record(_ record: ClickPathRecord) {
        var rec = record
        func short(_ t: String?) -> String? {
            guard let t else { return nil }
            let flat = PrivacyRedactor.redactText(t).split(whereSeparator: \.isNewline).joined(separator: " ")
            return flat.count > 40 ? String(flat.prefix(40)) + "..." : flat
        }
        rec.target = short(rec.target)
        rec.normalTarget = short(rec.normalTarget)
        rec.localTarget = short(rec.localTarget)
        let finished = rec
        state.withLock { history in
            history.append(finished)
            if history.count > Self.maxHistory { history.removeFirst(history.count - Self.maxHistory) }
        }
        persist(finished)
    }

    /// Records only while the local click model is switched on, so nothing changes for anyone else.
    public func recordIfLocalLayerOn(_ record: ClickPathRecord) {
        guard LocalClickLayer.isSwitchedOn else { return }
        self.record(record)
    }

    public func recent(_ limit: Int = ClickPathLog.maxHistory) -> [ClickPathRecord] {
        state.withLock { Array($0.suffix(max(0, limit))) }
    }

    public func reset() { state.withLock { $0.removeAll() } }

    /// "press local-screenshot 2.1 s (conf 0.62) "Save"".
    public static func line(_ r: ClickPathRecord) -> String {
        let time = r.ms >= 1000 ? String(format: "%.1f s", Double(r.ms) / 1000) : "\(r.ms) ms"
        var parts = ["\(r.op) \(r.path.rawValue) \(time)"]
        if let c = r.localConfidence { parts.append(String(format: "conf %.2f", c)) }
        if let n = r.localNote, !n.isEmpty { parts.append(n) }
        if let p = r.phases, !p.isEmpty { parts.append(p) }
        if let v = r.verdict {
            var check = "check: \(v)"
            if let o = r.originalPoint { check += " at \(o)" }
            if let c = r.correctedPoint { check += " -> \(c)" }
            if let m = r.checkMs { check += " (\(m) ms)" }
            parts.append(check)
        }
        if r.experiment == true {
            let agree = r.agree.map { $0 ? "agree" : "differ" } ?? "one side found nothing"
            parts.append("normal \(r.normalPath?.rawValue ?? "none") \(r.normalMs ?? 0) ms vs local \(r.localPath?.rawValue ?? "none") \(r.localMs ?? 0) ms, \(agree)")
        }
        if r.failed { parts.append("failed") }
        var out = parts.joined(separator: ", ")
        if let t = r.target, !t.isEmpty { out += " \"\(t)\"" }
        return out
    }

    /// Count and median time per path, for diagnostics.
    public static func summary(_ records: [ClickPathRecord]) -> [String] {
        var out: [String] = []
        for path in ClickPath.allCases {
            let ms = records.filter { $0.path == path }.map(\.ms).sorted()
            guard !ms.isEmpty else { continue }
            let median = ms[ms.count / 2]
            out.append("\(path.rawValue): \(ms.count) click\(ms.count == 1 ? "" : "s"), median \(median) ms")
        }
        return out
    }

    private func persist(_ rec: ClickPathRecord) {
        guard let persistURL else { return }
        writeQueue.async {
            let encoder = JSONEncoder()
            encoder.dateEncodingStrategy = .iso8601
            encoder.outputFormatting = [.sortedKeys]
            guard let data = try? encoder.encode(rec), let line = String(data: data, encoding: .utf8) else { return }
            let fm = FileManager.default
            try? fm.createDirectory(at: persistURL.deletingLastPathComponent(), withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
            var lines: [String] = []
            if let existing = try? String(contentsOf: persistURL, encoding: .utf8) {
                lines = existing.split(whereSeparator: \.isNewline).map(String.init)
            }
            lines.append(line)
            if lines.count > Self.maxPersistedLines {
                lines.removeFirst(lines.count - Self.maxPersistedLines)
            }
            try? Data((lines.joined(separator: "\n") + "\n").utf8).write(to: persistURL, options: [.atomic])
            try? fm.setAttributes([.posixPermissions: 0o600], ofItemAtPath: persistURL.path)
        }
    }
}
