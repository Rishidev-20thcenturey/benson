using Benson.Core.Brain;
using NUnit.Framework;

namespace Benson.Tests;

[TestFixture]
public sealed class AgentCoreSchedulerTests
{
    private string _tempDir = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"benson-sched-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Test]
    public void NextOccurrenceAndResolveFireDate_AuditFix_ClampsLessThan5SecondsAheadInsteadOfWrappingToTomorrow()
    {
        var utc = TimeZoneInfo.Utc;
        // 14:00:57 -> "14:01" is 3 seconds ahead (< MinDelaySeconds = 5s).
        // Must clamp to now + 5s (14:01:02) instead of wrapping to tomorrow (+24h0m3s) and failing MaxDelaySeconds!
        var now = new DateTimeOffset(2026, 6, 15, 14, 0, 57, TimeSpan.Zero);
        var next = LocalScheduler.NextOccurrence("14:01", now, utc);
        Assert.That(next, Is.Not.Null);
        Assert.That((next!.Value - now).TotalSeconds, Is.EqualTo(LocalScheduler.MinDelaySeconds).Within(0.01));

        var resolved = LocalScheduler.ResolveFireDate(now, delaySeconds: null, clockTime: "14:01", timeZone: utc);
        Assert.That(resolved.Ok, Is.True);
        Assert.That(resolved.FireAt, Is.EqualTo(now.AddSeconds(LocalScheduler.MinDelaySeconds)));

        // Standard formats: "17:30", "5:30pm", "5 PM", "0900".
        var atFiveThirty = LocalScheduler.NextOccurrence("5:30pm", now, utc);
        Assert.That(atFiveThirty, Is.EqualTo(new DateTimeOffset(2026, 6, 15, 17, 30, 0, TimeSpan.Zero)));

        var tomorrowNine = LocalScheduler.NextOccurrence("0900", now, utc);
        Assert.That(tomorrowNine, Is.EqualTo(new DateTimeOffset(2026, 6, 16, 9, 0, 0, TimeSpan.Zero)));

        // Out-of-range delays fail cleanly.
        Assert.That(LocalScheduler.ResolveFireDate(now, delaySeconds: 2, clockTime: null, utc).Error, Is.EqualTo(ScheduleError.TooSoonOrTooFar));
        Assert.That(LocalScheduler.ResolveFireDate(now, delaySeconds: 90_000, clockTime: null, utc).Error, Is.EqualTo(ScheduleError.TooSoonOrTooFar));
        Assert.That(LocalScheduler.ResolveFireDate(now, delaySeconds: null, clockTime: "not-a-time", utc).Error, Is.EqualTo(ScheduleError.NoTime));
    }

    [Test]
    public void CommandAsksForLater_AuditFix_RejectsRetrospectiveAndNonTimePhrases()
    {
        // Audit fix: retrospective phrases and non-time numbers must NEVER trigger scheduling.
        string[] notForLater =
        [
            "summarize the last 5 minutes",
            "clip that quote from the last minute",
            "what happened in the past 10 minutes",
            "look at 5 items",
            "click at 500 300",
            "scroll down 3 pages",
            "open Notepad",
            "it took 5 minutes to build",
            "zoom at 2x"
        ];
        foreach (var cmd in notForLater)
        {
            Assert.That(LocalScheduler.CommandAsksForLater(cmd), Is.False, $"Should NOT ask for later: {cmd}");
        }

        string[] asksForLater =
        [
            "in 5 minutes remind me to check the oven",
            "in 10m open Slack",
            "after 2 hours stop the recording",
            "at 5pm open my calendar",
            "at 17:30 tell me to leave",
            "at 5 open my calendar",
            "remind me to call Alex",
            "schedule a check tomorrow"
        ];
        foreach (var cmd in asksForLater)
        {
            Assert.That(LocalScheduler.CommandAsksForLater(cmd), Is.True, $"Should ask for later: {cmd}");
        }
    }

    [Test]
    public void DescribeDelay_FormatsSecondsMinutesAndHours()
    {
        Assert.That(LocalScheduler.DescribeDelay(45), Is.EqualTo("45 seconds"));
        Assert.That(LocalScheduler.DescribeDelay(300), Is.EqualTo("5 minutes"));
        Assert.That(LocalScheduler.DescribeDelay(7200), Is.EqualTo("2 hours"));
        Assert.That(LocalScheduler.DescribeDelay(5400), Is.EqualTo("1.5 hours"));
    }

    [Test]
    public void Schedule_PersistenceWakeSafeCheckAndTaintPropagation()
    {
        var file = Path.Combine(_tempDir, "schedules.json");
        var clock = new DateTimeOffset(2026, 6, 15, 10, 0, 0, TimeSpan.Zero);

        using (var first = new LocalScheduler(file, utcNow: () => clock))
        {
            var added = first.Schedule(
                label: "Stand up",
                command: "Open Calendar",
                fireAt: clock.AddMinutes(10),
                now: clock,
                fromUntrustedPlan: true);
            Assert.That(added.Ok, Is.True);
            Assert.That(added.Item!.FromUntrustedPlan, Is.True);
            Assert.That(File.Exists(file), Is.True);
        }

        // Reload from disk in a fresh instance and simulate a system wake 15 minutes later!
        var fired = new List<ScheduledItem>();
        using (var reloaded = new LocalScheduler(file, utcNow: () => clock))
        {
            Assert.That(reloaded.Items, Has.Count.EqualTo(1));
            Assert.That(reloaded.Items[0].Label, Is.EqualTo("Stand up"));
            Assert.That(reloaded.Items[0].FromUntrustedPlan, Is.True);

            reloaded.ItemFired += item => fired.Add(item);

            // Before deadline: nothing fires.
            Assert.That(reloaded.CheckDueItemsNow(clock.AddMinutes(5)), Is.EqualTo(0));
            Assert.That(fired, Is.Empty);

            // After wake past deadline: fires immediately via wall-clock comparison!
            // The wake time is passed in rather than set on `clock`: the scheduler's own background
            // driver reads `clock` too, and moving it would let the driver fire the item first and
            // leave this explicit check with nothing to do.
            var afterWake = clock.AddMinutes(15);
            Assert.That(reloaded.CheckDueItemsNow(afterWake), Is.EqualTo(1));
            Assert.That(fired, Has.Count.EqualTo(1));
            Assert.That(fired[0].FromUntrustedPlan, Is.True);
            Assert.That(reloaded.Items, Is.Empty);
        }
    }

    [Test]
    public void Schedule_EnforcesMaxPendingAndCancelFiltersByLabel()
    {
        var clock = new DateTimeOffset(2026, 6, 15, 10, 0, 0, TimeSpan.Zero);
        using var scheduler = new LocalScheduler(storagePath: null, utcNow: () => clock);

        for (int i = 1; i <= LocalScheduler.MaxPending; i++)
        {
            var res = scheduler.Schedule($"Task {i}", $"cmd {i}", clock.AddMinutes(i * 5), now: clock);
            Assert.That(res.Ok, Is.True);
        }

        var overflow = scheduler.Schedule("Overflow", "cmd", clock.AddMinutes(60), now: clock);
        Assert.That(overflow.Ok, Is.False);
        Assert.That(overflow.Error, Is.EqualTo(ScheduleError.TooMany));

        Assert.That(scheduler.Cancel("Task 3"), Is.EqualTo(1));
        Assert.That(scheduler.Items, Has.Count.EqualTo(LocalScheduler.MaxPending - 1));
        Assert.That(scheduler.Cancel(), Is.EqualTo(LocalScheduler.MaxPending - 1));
        Assert.That(scheduler.Items, Is.Empty);
    }
}
