import Foundation
import XCTest
@testable import JarvisCore

/// Time-based triggers: several at once, local, and only when the user asked for something later.
final class AgentCoreSchedulerTests: XCTestCase {

    private var calendar: Calendar {
        var cal = Calendar(identifier: .gregorian)
        cal.timeZone = TimeZone(identifier: "America/New_York") ?? .current
        return cal
    }

    /// 2026-12-19 14:00 local in the test calendar.
    private var now: Date {
        calendar.date(from: DateComponents(year: 2026, month: 12, day: 19, hour: 14, minute: 0)) ?? Date()
    }

    private func hourMinute(_ date: Date?) -> String {
        guard let date else { return "nil" }
        let c = calendar.dateComponents([.day, .hour, .minute], from: date)
        return String(format: "%02d %02d:%02d", c.day ?? 0, c.hour ?? 0, c.minute ?? 0)
    }

    func testClockTimesResolveToTheNextOccurrence() {
        XCTAssertEqual(hourMinute(LocalScheduler.nextOccurrence(ofClockTime: "17:30", now: now, calendar: calendar)), "19 17:30")
        XCTAssertEqual(hourMinute(LocalScheduler.nextOccurrence(ofClockTime: "5:30pm", now: now, calendar: calendar)), "19 17:30")
        XCTAssertEqual(hourMinute(LocalScheduler.nextOccurrence(ofClockTime: "5 PM", now: now, calendar: calendar)), "19 17:00")
        XCTAssertEqual(hourMinute(LocalScheduler.nextOccurrence(ofClockTime: "0900", now: now, calendar: calendar)), "20 09:00", "already past today, so tomorrow")
        XCTAssertEqual(hourMinute(LocalScheduler.nextOccurrence(ofClockTime: "12am", now: now, calendar: calendar)), "20 00:00")
        XCTAssertEqual(hourMinute(LocalScheduler.nextOccurrence(ofClockTime: "12 p.m.", now: now, calendar: calendar)), "20 12:00")
        for bad in ["", "25:00", "13pm", "soon", "5:75", "noonish"] {
            XCTAssertNil(LocalScheduler.nextOccurrence(ofClockTime: bad, now: now, calendar: calendar), bad)
        }
    }

    func testFireDateFromDelayOrClockTimeWithLimits() {
        XCTAssertEqual(try LocalScheduler.resolveFireDate(now: now, delaySeconds: 600, at: nil, calendar: calendar).get(), now.addingTimeInterval(600))
        XCTAssertEqual(hourMinute(try? LocalScheduler.resolveFireDate(now: now, delaySeconds: nil, at: "15:15", calendar: calendar).get()), "19 15:15")
        XCTAssertEqual(LocalScheduler.resolveFireDate(now: now, delaySeconds: nil, at: nil, calendar: calendar), .failure(.noTime))
        XCTAssertEqual(LocalScheduler.resolveFireDate(now: now, delaySeconds: 2, at: nil, calendar: calendar), .failure(.tooSoonOrTooFar))
        XCTAssertEqual(LocalScheduler.resolveFireDate(now: now, delaySeconds: 90_000, at: nil, calendar: calendar), .failure(.tooSoonOrTooFar))
        XCTAssertEqual(LocalScheduler.describe(delay: 45), "45 seconds")
        XCTAssertEqual(LocalScheduler.describe(delay: 600), "10 minutes")
        XCTAssertEqual(LocalScheduler.describe(delay: 7200), "2 hours")
        XCTAssertEqual(LocalScheduler.describe(delay: 9000), "2.5 hours")

        // Edge case: clock time less than 5 seconds ahead clamps cleanly instead of wrapping to tomorrow (86401s) and failing.
        let nearMinute = calendar.date(from: DateComponents(year: 2026, month: 12, day: 19, hour: 14, minute: 0, second: 57))!
        let nearResult = LocalScheduler.resolveFireDate(now: nearMinute, delaySeconds: nil, at: "14:01", calendar: calendar)
        switch nearResult {
        case .success(let fireDate):
            XCTAssertEqual(fireDate.timeIntervalSince(nearMinute), LocalScheduler.minDelaySeconds, accuracy: 0.001)
            XCTAssertEqual(calendar.component(.day, from: fireDate), 19)
        case .failure(let error):
            XCTFail("Expected <5s ahead clock time to succeed cleanly, got \(error)")
        }
    }

    func testOnlyTheUsersOwnWordsCanAskForLater() {
        for command in ["remind me in 10 minutes to stretch", "at 5 open my calendar", "check the build in an hour",
                        "set a timer for 20 minutes", "tomorrow email Sam the report", "wake me at 7:30 am",
                        "in 5 minutes open Slack", "after 10 minutes close Safari", "every 15 minutes check email",
                        "at 5pm email Sam"] {
            XCTAssertTrue(LocalScheduler.commandAsksForLater(command), command)
        }
        for command in ["open my calendar", "summarize this page", "click the blue button", "look at this chart",
                        "summarize the last 5 minutes", "look at 5 items", "click at 500 300",
                        "clip that quote from the last minute", "I am reading 3 files"] {
            XCTAssertFalse(LocalScheduler.commandAsksForLater(command), command)
        }
    }

    @MainActor
    func testWakeCheckFiresWallClockDueItemsImmediately() {
        let scheduler = LocalScheduler()
        let base = Date()
        var fired: [String] = []
        let result = scheduler.schedule(
            label: "post-wake reminder",
            command: "",
            fireAt: base.addingTimeInterval(600),
            now: base
        ) { item in
            fired.append(item.label)
        }
        if case .failure(let error) = result { XCTFail("unexpected \(error)") }
        XCTAssertEqual(scheduler.items.count, 1)

        // Still before deadline: nothing fires.
        scheduler.checkDueItemsNow(now: base.addingTimeInterval(300))
        XCTAssertTrue(fired.isEmpty)
        XCTAssertEqual(scheduler.items.count, 1)

        // Wall-clock jumped past deadline (for example after Mac wakes from sleep): fires immediately.
        scheduler.checkDueItemsNow(now: base.addingTimeInterval(605))
        XCTAssertEqual(fired, ["post-wake reminder"])
        XCTAssertTrue(scheduler.items.isEmpty)
    }

    @MainActor
    func testSeveralItemsCanBePendingAndCancelledByLabel() {
        let scheduler = LocalScheduler()
        let base = Date()
        for i in 0..<3 {
            let result = scheduler.schedule(label: "reminder \(i)", command: "", fireAt: base.addingTimeInterval(600 + Double(i)), now: base) { _ in }
            if case .failure(let error) = result { XCTFail("unexpected \(error)") }
        }
        _ = scheduler.schedule(label: "check the build", command: "open Xcode", fireAt: base.addingTimeInterval(900), now: base) { _ in }
        XCTAssertEqual(scheduler.items.count, 4)
        XCTAssertEqual(scheduler.items.first?.label, "reminder 0", "soonest first")
        XCTAssertEqual(scheduler.cancel(matching: "BUILD"), 1)
        XCTAssertEqual(scheduler.items.count, 3)
        XCTAssertEqual(scheduler.cancel(), 3)
        XCTAssertTrue(scheduler.items.isEmpty)
        XCTAssertEqual(scheduler.cancel(), 0)
    }

    @MainActor
    func testPendingLimitAndTimeBounds() {
        let scheduler = LocalScheduler()
        let base = Date()
        for i in 0..<LocalScheduler.maxPending {
            _ = scheduler.schedule(label: "item \(i)", command: "", fireAt: base.addingTimeInterval(3600), now: base) { _ in }
        }
        XCTAssertEqual(scheduler.schedule(label: "one more", command: "", fireAt: base.addingTimeInterval(3600), now: base) { _ in }, .failure(.tooMany))
        scheduler.cancel()
        XCTAssertEqual(scheduler.schedule(label: "now", command: "", fireAt: base.addingTimeInterval(1), now: base) { _ in }, .failure(.tooSoonOrTooFar))
        XCTAssertEqual(scheduler.schedule(label: "next week", command: "", fireAt: base.addingTimeInterval(8 * 86_400), now: base) { _ in }, .failure(.tooSoonOrTooFar))
        scheduler.cancel()
    }

    func testScheduledCommandsAreConfirmedAndRemindersAreNot() throws {
        // A reminder with no command needs nothing.
        XCTAssertNil(SafetyGate.evaluateRisk(for: ActionStep(op: "schedule", label: "stretch", delay_s: 600)))
        // A command that runs later is confirmed now.
        let later = try XCTUnwrap(SafetyGate.evaluateRisk(for: ActionStep(op: "schedule", label: "email Sam", then_command: "email Sam the report", delay_s: 600)))
        XCTAssertFalse(later.hardBlocked)
        XCTAssertFalse(later.allowSessionRemember)
        // After web content, even a reminder is asked about, with confirmations off.
        let tainted = try XCTUnwrap(SafetyGate.evaluateRisk(for: ActionStep(op: "schedule", label: "stretch", delay_s: 600), webTainted: true))
        XCTAssertTrue(tainted.ignoresGlobalToggle)
        // Credential-touching commands can never be scheduled.
        XCTAssertEqual(SafetyGate.evaluateRisk(for: ActionStep(op: "schedule", label: "x", then_command: "run security dump-keychain", delay_s: 600))?.hardBlocked, true)

        let step = try JSONDecoder().decode(ActionStep.self, from: Data(#"{"op":"schedule","label":"stretch","at":"17:30"}"#.utf8))
        XCTAssertEqual(step.at, "17:30")
        XCTAssertNil(step.delay_s)
    }
}
