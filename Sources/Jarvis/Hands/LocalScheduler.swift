import AppKit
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
    public nonisolated static let maxPollChunkSeconds: TimeInterval = 5

    public enum ScheduleError: Error, Equatable {
        case tooMany
        case noTime
        case tooSoonOrTooFar
    }

    private struct PendingEntry {
        let item: ScheduledItem
        let onFire: @MainActor (ScheduledItem) -> Void
    }

    private var pending: [UUID: PendingEntry] = [:]
    private var driverTask: Task<Void, Never>?
    private let wakeObserver = WakeObserverBox()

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
        let delta = today.timeIntervalSince(now)
        if delta >= minDelaySeconds { return today }
        if delta > 0 { return now.addingTimeInterval(minDelaySeconds) }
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

    private nonisolated static func isCompactDurationToken(_ token: String) -> Bool {
        let suffixes = ["secs", "sec", "mins", "min", "hrs", "hr", "s", "m", "h"]
        for suffix in suffixes where token.hasSuffix(suffix) && token.count > suffix.count {
            let numPart = String(token.dropLast(suffix.count))
            if let value = Int(numPart), value > 0 {
                return true
            }
        }
        return false
    }

    private nonisolated static func isExplicitClockToken(_ token: String) -> Bool {
        var core = token
        var hasMeridiem = false
        for marker in ["a.m.", "p.m.", "a.m", "p.m", "am", "pm"] where core.hasSuffix(marker) && core.count > marker.count {
            hasMeridiem = true
            core = String(core.dropLast(marker.count))
            break
        }
        if core.contains(":") {
            let parts = core.split(separator: ":", omittingEmptySubsequences: false).map(String.init)
            guard parts.count == 2, parts[1].count == 2,
                  let h = Int(parts[0]), let m = Int(parts[1]),
                  (0...59).contains(m) else {
                return false
            }
            return hasMeridiem ? (1...12).contains(h) : (0...23).contains(h)
        }
        if hasMeridiem {
            guard let h = Int(core), (1...12).contains(h) else { return false }
            return true
        }
        if core.count == 4, core.allSatisfy(\.isNumber), let packed = Int(core) {
            let h = packed / 100
            let m = packed % 100
            return (0...23).contains(h) && (0...59).contains(m)
        }
        return false
    }

    /// The user's own words have to ask for something later. A model cannot schedule on its own initiative,
    /// and neither can text on a web page.
    public nonisolated static func commandAsksForLater(_ command: String) -> Bool {
        let normalized = command
            .replacingOccurrences(of: "\u{2019}", with: "'")
            .lowercased()
        let low = " " + normalized + " "
        let explicitCues = [
            "remind me", "reminder", "schedule", "set a timer", "set timer", "timer for",
            "later today", "tonight", "tomorrow", "after lunch", "after dinner", "wake me",
            "at noon", "at midnight", "every day", "every morning", "every evening", "every night",
            "every hour", "every minute", "every week",
            " in an hour", " in a minute", " in a second", " in half an hour",
            " in a few minutes", " in a couple minutes", " in a couple of minutes",
            " after an hour", " after a minute", " after half an hour"
        ]
        if explicitCues.contains(where: { low.contains($0) }) { return true }

        let punct = CharacterSet.punctuationCharacters.subtracting(CharacterSet(charactersIn: ":'"))
        let tokens = normalized
            .split(whereSeparator: { $0.isWhitespace })
            .map { String($0).trimmingCharacters(in: punct) }
            .filter { !$0.isEmpty }
        guard !tokens.isEmpty else { return false }

        let numberWords: Set<String> = [
            "a", "an", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten",
            "eleven", "twelve", "fifteen", "twenty", "thirty", "forty", "forty-five", "fifty", "sixty", "half"
        ]
        let timeUnits: Set<String> = [
            "second", "seconds", "sec", "secs",
            "minute", "minutes", "min", "mins",
            "hour", "hours", "hr", "hrs"
        ]
        let durationPrepositions: Set<String> = ["in", "after", "every"]

        func isNumberToken(_ tok: String) -> Bool {
            if numberWords.contains(tok) { return true }
            if let n = Double(tok), n > 0 { return true }
            return false
        }

        // Relative durations must be introduced by a scheduling preposition ("in 5 minutes", "after 10 mins", "every 15 minutes").
        for i in 0..<tokens.count {
            let tok = tokens[i]
            if durationPrepositions.contains(tok) {
                if i + 2 < tokens.count && isNumberToken(tokens[i + 1]) && timeUnits.contains(tokens[i + 2]) {
                    return true
                }
                if i + 1 < tokens.count && isCompactDurationToken(tokens[i + 1]) {
                    return true
                }
            }
        }

        // Clock times: "at 5pm", "at 17:30", "at 7:30 am", "at 5 o'clock", or bare "at 5 open my calendar"
        // (excluding non-time phrases such as "look at 5 items" or "click at 500 300").
        let nonTimeVerbsBeforeAt: Set<String> = [
            "look", "looking", "looked", "stare", "staring", "point", "pointing",
            "click", "clicking", "tap", "tapping", "hover", "hovering", "zoom", "zooming",
            "scroll", "scrolling", "glance", "peek", "aim", "stop", "stopped", "capped", "priced", "starts", "starting"
        ]
        let nonTimeWordsAfterBareHour: Set<String> = [
            "item", "items", "thing", "things", "people", "person", "percent", "dollars", "bucks",
            "euros", "pounds", "px", "pixels", "points", "page", "pages", "line", "lines",
            "file", "files", "result", "results", "option", "options", "tab", "tabs",
            "window", "windows", "message", "messages", "email", "emails", "photo", "photos",
            "video", "videos", "song", "songs", "second", "seconds", "minute", "minutes",
            "hour", "hours", "x", "by", "of", "out"
        ]
        let meridiemTokens: Set<String> = ["am", "pm", "a.m", "p.m", "a.m.", "p.m.", "o'clock", "oclock"]
        let clockPrepositions: Set<String> = ["at", "by", "around", "until"]

        for i in 0..<tokens.count where clockPrepositions.contains(tokens[i]) && i + 1 < tokens.count {
            let prep = tokens[i]
            let prev = i > 0 ? tokens[i - 1] : ""
            if prep == "at" && nonTimeVerbsBeforeAt.contains(prev) { continue }
            let next = tokens[i + 1]
            let after = (i + 2 < tokens.count) ? tokens[i + 2] : nil

            if isExplicitClockToken(next) {
                return true
            }
            if let hour = Int(next), (1...23).contains(hour) {
                if let after, meridiemTokens.contains(after) {
                    return true
                }
                if prep == "at" {
                    if let after, nonTimeWordsAfterBareHour.contains(after) || after.first?.isNumber == true {
                        continue
                    }
                    return true
                }
            }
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
        pending[item.id] = PendingEntry(item: item, onFire: onFire)
        rescheduleDriver()
        return .success(item)
    }

    /// Immediately evaluates wall-clock deadlines (called on system wake from sleep and on each scheduler poll).
    public func checkDueItemsNow(now: Date = Date()) {
        fireDueItems(now: now)
        rescheduleDriver()
    }

    /// Cancels everything, or only items whose label contains `matching`. Returns how many were cancelled.
    @discardableResult
    public func cancel(matching: String? = nil) -> Int {
        let needle = (matching ?? "").trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        var cancelled = 0
        for (id, entry) in pending where needle.isEmpty || entry.item.label.lowercased().contains(needle) {
            pending[id] = nil
            cancelled += 1
        }
        rescheduleDriver()
        return cancelled
    }

    private func fireDueItems(now: Date) {
        let dueEntries = pending.values
            .filter { now >= $0.item.fireAt }
            .sorted { $0.item.fireAt < $1.item.fireAt }
        guard !dueEntries.isEmpty else { return }
        for entry in dueEntries {
            pending[entry.item.id] = nil
        }
        for entry in dueEntries {
            entry.onFire(entry.item)
        }
    }

    private func rescheduleDriver() {
        driverTask?.cancel()
        driverTask = nil
        guard !pending.isEmpty else {
            wakeObserver.remove()
            return
        }
        wakeObserver.installIfNeeded { [weak self] in
            Task { @MainActor in
                self?.checkDueItemsNow()
            }
        }
        driverTask = Task { @MainActor [weak self] in
            while !Task.isCancelled, let self, !self.pending.isEmpty {
                self.fireDueItems(now: Date())
                guard !Task.isCancelled, !self.pending.isEmpty else { break }
                let nextFireAt = self.pending.values.map(\.item.fireAt).min()
                    ?? Date().addingTimeInterval(Self.maxPollChunkSeconds)
                let remaining = nextFireAt.timeIntervalSince(Date())
                if remaining <= 0 {
                    continue
                }
                let chunk = min(remaining, Self.maxPollChunkSeconds)
                try? await Task.sleep(nanoseconds: UInt64(max(0.05, chunk) * 1_000_000_000))
            }
            if !Task.isCancelled, let self, self.pending.isEmpty {
                self.driverTask = nil
                self.wakeObserver.remove()
            }
        }
    }
}

private final class WakeObserverBox: @unchecked Sendable {
    private let lock = NSLock()
    private var token: NSObjectProtocol?

    func installIfNeeded(handler: @escaping @Sendable () -> Void) {
        let alreadyInstalled = lock.withLock { token != nil }
        guard !alreadyInstalled else { return }
        let obs = NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.didWakeNotification,
            object: nil,
            queue: .main
        ) { _ in
            handler()
        }
        let duplicate: NSObjectProtocol? = lock.withLock {
            if token != nil { return obs }
            token = obs
            return nil
        }
        if let duplicate {
            NSWorkspace.shared.notificationCenter.removeObserver(duplicate)
        }
    }

    func remove() {
        let existing: NSObjectProtocol? = lock.withLock {
            let t = token
            token = nil
            return t
        }
        if let existing {
            NSWorkspace.shared.notificationCenter.removeObserver(existing)
        }
    }

    deinit {
        remove()
    }
}
