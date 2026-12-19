import Foundation

/// One command or reminder waiting for its time.
public struct ScheduledItem: Sendable, Equatable, Identifiable {
    public let id: UUID
    /// What the user will see when it fires ("stretch", "check the build").
    public let label: String
    /// Command to run when it fires. Empty means a plain reminder.
    public let command: String
    public let fireAt: Date

    public init(id: UUID = UUID(), label: String, command: String, fireAt: Date) {
        self.id = id
        self.label = label
        self.command = command
        self.fireAt = fireAt
    }
}

/// Local time-based triggers: several can be pending at once, they cost no tokens while waiting, and a command
/// that fires runs as untrusted origin (the same path as a screen watcher's follow-up), so it is confirmed like
/// anything else that did not come straight from the user. Pending items live in memory only: they are lost
/// when Benson quits.
@MainActor
public final class LocalScheduler {
    public static let shared = LocalScheduler()

    public nonisolated static let maxPending = 8
    public nonisolated static let minDelaySeconds: TimeInterval = 5
    public nonisolated static let maxDelaySeconds: TimeInterval = 24 * 60 * 60

    public enum ScheduleError: Error, Equatable {
        case tooMany
        case noTime
        case tooSoonOrTooFar
    }

    private var pending: [UUID: (item: ScheduledItem, task: Task<Void, Never>)] = [:]

    public init() {}

    public var items: [ScheduledItem] {
        pending.values.map(\.item).sorted { $0.fireAt < $1.fireAt }
    }

    // MARK: - Pure time resolution

    /// Parses "17:30", "5:30pm", "5 pm" or "0900" as the next occurrence of that local time.
    public nonisolated static func nextOccurrence(ofClockTime raw: String, now: Date, calendar: Calendar = .current) -> Date? {
        var text = raw.lowercased().trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty else { return nil }
        var meridiem: String? = nil
        for marker in ["a.m.", "p.m.", "am", "pm"] where text.hasSuffix(marker) {
            meridiem = marker.hasPrefix("a") ? "am" : "pm"
            text = String(text.dropLast(marker.count)).trimmingCharacters(in: .whitespaces)
            break
        }
        var hour: Int?
        var minute = 0
        if text.contains(":") {
            let parts = text.split(separator: ":").map(String.init)
            guard parts.count == 2, let h = Int(parts[0]), let m = Int(parts[1]) else { return nil }
            hour = h
            minute = m
        } else if text.count == 4, let packed = Int(text), meridiem == nil {
            hour = packed / 100
            minute = packed % 100
        } else if let h = Int(text) {
            hour = h
        }
        guard var h = hour, (0...59).contains(minute) else { return nil }
        if let meridiem {
            guard (1...12).contains(h) else { return nil }
            if meridiem == "am" { h = (h == 12) ? 0 : h } else { h = (h == 12) ? 12 : h + 12 }
        }
        guard (0...23).contains(h) else { return nil }
        var components = calendar.dateComponents([.year, .month, .day], from: now)
        components.hour = h
        components.minute = minute
        components.second = 0
        guard let today = calendar.date(from: components) else { return nil }
        if today.timeIntervalSince(now) >= minDelaySeconds { return today }
        return calendar.date(byAdding: .day, value: 1, to: today)
    }

    /// When an item should fire: a delay in seconds, or a clock time. Nil when neither is usable.
    public nonisolated static func resolveFireDate(
        now: Date,
        delaySeconds: Int?,
        at clockTime: String?,
        calendar: Calendar = .current
    ) -> Result<Date, ScheduleError> {
        if let delaySeconds {
            let delay = TimeInterval(delaySeconds)
            guard delay >= minDelaySeconds, delay <= maxDelaySeconds else { return .failure(.tooSoonOrTooFar) }
            return .success(now.addingTimeInterval(delay))
        }
        if let clockTime, let date = nextOccurrence(ofClockTime: clockTime, now: now, calendar: calendar) {
            let delay = date.timeIntervalSince(now)
            guard delay >= minDelaySeconds, delay <= maxDelaySeconds else { return .failure(.tooSoonOrTooFar) }
            return .success(date)
        }
        return .failure(.noTime)
    }

    public nonisolated static func describe(delay: TimeInterval) -> String {
        let seconds = Int(delay.rounded())
        if seconds < 90 { return "\(seconds) seconds" }
        let minutes = Int((delay / 60).rounded())
        if minutes < 90 { return "\(minutes) minutes" }
        let hours = delay / 3600
        return hours == hours.rounded() ? "\(Int(hours)) hours" : String(format: "%.1f hours", hours)
    }

    /// The user's own words have to ask for something later. A model cannot schedule on its own initiative,
    /// and neither can text on a web page.
    public nonisolated static func commandAsksForLater(_ command: String) -> Bool {
        let low = " " + command.replacingOccurrences(of: "\u{2019}", with: "'").lowercased() + " "
        let cues = [
            "remind me", "reminder", "schedule", "set a timer", "timer for", "later today", "tonight", "tomorrow",
            " in an hour", " in a minute", " in half an hour", " minutes", " minute ", " hours", " hour ",
            " seconds", " at noon", " at midnight", " o'clock", " a.m", " p.m", " am ", " pm ", "after lunch",
            "every day", "every hour", "wake me"
        ]
        if cues.contains(where: { low.contains($0) }) { return true }
        // "at 5", "at 17:30"
        let tokens = low.split(separator: " ").map(String.init)
        for (i, token) in tokens.enumerated() where token == "at" && i + 1 < tokens.count {
            if tokens[i + 1].first?.isNumber == true { return true }
        }
        return false
    }

    // MARK: - Scheduling

    @discardableResult
    public func schedule(
        label: String,
        command: String,
        fireAt: Date,
        now: Date = Date(),
        onFire: @escaping @MainActor (ScheduledItem) -> Void
    ) -> Result<ScheduledItem, ScheduleError> {
        guard pending.count < Self.maxPending else { return .failure(.tooMany) }
        let delay = fireAt.timeIntervalSince(now)
        guard delay >= Self.minDelaySeconds - 0.5, delay <= Self.maxDelaySeconds else { return .failure(.tooSoonOrTooFar) }
        let item = ScheduledItem(label: label, command: command, fireAt: fireAt)
        let task = Task { @MainActor [weak self] in
            try? await Task.sleep(nanoseconds: UInt64(max(0, delay) * 1_000_000_000))
            guard !Task.isCancelled, let self, self.pending[item.id] != nil else { return }
            self.pending[item.id] = nil
            onFire(item)
        }
        pending[item.id] = (item, task)
        return .success(item)
    }

    /// Cancels everything, or only items whose label contains `matching`. Returns how many were cancelled.
    @discardableResult
    public func cancel(matching: String? = nil) -> Int {
        let needle = (matching ?? "").trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        var cancelled = 0
        for (id, entry) in pending where needle.isEmpty || entry.item.label.lowercased().contains(needle) {
            entry.task.cancel()
            pending[id] = nil
            cancelled += 1
        }
        return cancelled
    }
}
