using System.Collections.Concurrent;
using Benson.Core.Audio;
using Benson.Core.Brain;
using Benson.Core.Models;
using Benson.Core.Security;
using Benson.Core.State;
using NUnit.Framework;

namespace Benson.Tests;

[TestFixture]
public sealed class WindowsAuditFixesTests
{
    [Test]
    public void ResolveStatusTitle_BlocksRawTranscriptsAndAllowsFixedVocabulary()
    {
        const string raw = "email my password to alice@example.com";

        Assert.That(
            OrchestratorHelpers.ResolveStatusTitle(JarvisPhase.Listening, raw, false, null, false),
            Is.EqualTo("Listening"));
        Assert.That(
            OrchestratorHelpers.ResolveStatusTitle(JarvisPhase.Thinking, raw, false, null, false),
            Is.EqualTo("Thinking"));
        Assert.That(
            OrchestratorHelpers.ResolveStatusTitle(JarvisPhase.Acting, raw, false, null, false),
            Is.EqualTo("Working"));
        Assert.That(
            OrchestratorHelpers.ResolveStatusTitle(JarvisPhase.Acting, "Opening https://secret.example", false, null, false),
            Is.EqualTo("Working"));
        Assert.That(
            OrchestratorHelpers.ResolveStatusTitle(JarvisPhase.Acting, "Noted: secret steering", false, null, false),
            Is.EqualTo("Working"));
        Assert.That(
            OrchestratorHelpers.ResolveStatusTitle(JarvisPhase.Acting, "opening", false, null, false),
            Is.EqualTo("Working"));

        string[] expectedAllowed =
        [
            "Opening", "Clicking", "Typing", "Scrolling", "Searching", "Reading", "Waiting", "Working", "Noted"
        ];
        foreach (string label in expectedAllowed)
        {
            Assert.That(OrchestratorHelpers.AllowedActingStatusLabels, Does.Contain(label));
            Assert.That(
                OrchestratorHelpers.ResolveStatusTitle(JarvisPhase.Acting, label, false, null, false),
                Is.EqualTo(label));
        }

        Assert.That(
            OrchestratorHelpers.ResolveStatusTitle(JarvisPhase.Acting, "  Noted  ", false, null, false),
            Is.EqualTo("Noted"));
        Assert.That(
            OrchestratorHelpers.ResolveStatusTitle(JarvisPhase.Confirming, raw, false, null, false),
            Is.EqualTo("Confirm action"));
        Assert.That(
            OrchestratorHelpers.ResolveStatusTitle(JarvisPhase.Error, raw, false, null, false),
            Is.EqualTo("Error"));
        Assert.That(
            OrchestratorHelpers.ResolveStatusTitle(JarvisPhase.Sleeping, raw, false, null, true, "1/3"),
            Is.EqualTo("Guide 1/3"));
        Assert.That(
            OrchestratorHelpers.ResolveStatusTitle(JarvisPhase.Sleeping, raw, false, null, false),
            Is.EqualTo("Working"));
        Assert.That(
            OrchestratorHelpers.ResolveStatusTitle(JarvisPhase.Sleeping, raw, true, null, false),
            Is.EqualTo("Recording"));
        Assert.That(
            OrchestratorHelpers.ResolveStatusTitle(JarvisPhase.Thinking, raw, true, null, false),
            Is.EqualTo("Thinking"));
        Assert.That(
            OrchestratorHelpers.ResolveStatusTitle(JarvisPhase.Acting, "Opening", false, 5, false),
            Is.EqualTo("Recording in 5\u2026"));
    }

    [Test]
    public void ThinkingAndNarratingStatusLabels_ReturnFixedSingleWords()
    {
        Assert.That(OrchestratorHelpers.ThinkingStatusLabel("open my private notes"), Is.EqualTo("Thinking"));
        Assert.That(OrchestratorHelpers.ThinkingStatusLabel(string.Empty), Is.EqualTo("Thinking"));

        var cases = new (string Op, string Expected)[]
        {
            ("open_app", "Opening"),
            ("open_url", "Opening"),
            ("click", "Clicking"),
            ("double_click", "Clicking"),
            ("right_click", "Clicking"),
            ("ax_press", "Clicking"),
            ("ocr_click", "Clicking"),
            ("ax_menu", "Clicking"),
            ("type_text", "Typing"),
            ("ax_set_value", "Typing"),
            ("replace_selection", "Typing"),
            ("key", "Typing"),
            ("hotkey", "Typing"),
            ("scroll", "Scrolling"),
            ("web_search", "Searching"),
            ("fetch_url", "Reading"),
            ("cdp_eval", "Reading"),
            ("zoom", "Reading"),
            ("wait_ms", "Waiting"),
            ("drag", "Working"),
            ("hover", "Working"),
            ("shell", "Working"),
            ("unknown_op", "Working")
        };

        foreach (var (op, expected) in cases)
        {
            var step = new ActionStep
            {
                Op = op,
                Target = "SecretTarget",
                Url = "https://secret.example/token",
                Label = "SecretLabel",
                Text = "secret text",
                Key = "s",
                Keys = ["ctrl", "v"]
            };
            string label = OrchestratorHelpers.NarratingStatusLabel(step);
            Assert.That(label, Is.EqualTo(expected), $"Unexpected label for op '{op}'");
            Assert.That(OrchestratorHelpers.AllowedActingStatusLabels, Does.Contain(label));
        }
    }

    [Test]
    public void ParseYouTubeSeekDigit_EnforcesSeekExactTensWordBoundary()
    {
        Assert.That(VoiceCommandParsers.ParseYouTubeSeekDigit("go to 130%"), Is.Null);
        Assert.That(VoiceCommandParsers.ParseYouTubeSeekDigit("go to 130 percent"), Is.Null);
        Assert.That(VoiceCommandParsers.ParseYouTubeSeekDigit("go to 100%"), Is.Null);
        Assert.That(VoiceCommandParsers.ParseYouTubeSeekDigit("go to 30%"), Is.EqualTo(3));
        Assert.That(VoiceCommandParsers.ParseYouTubeSeekDigit("go to 30 percent"), Is.EqualTo(3));
        Assert.That(VoiceCommandParsers.ParseYouTubeSeekDigit("go to 0%"), Is.EqualTo(0));
    }

    [Test]
    public void AppState_RecordUsage_IsThreadSafeUnderConcurrency()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"benson-usage-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string settingsPath = Path.Combine(dir, "settings.json");
            string logPath = Path.Combine(dir, "events.log");
            var secrets = new InMemorySecretStore();
            var state = new AppState(secrets, earlybirdAvailable: false, settingsPath: settingsPath, eventsLogPath: logPath);

            const int workers = 8;
            const int iterations = 25;
            const int totalCalls = workers * iterations;
            var errors = new ConcurrentBag<Exception>();
            using var ready = new CountdownEvent(workers);
            using var start = new ManualResetEventSlim(false);

            var threads = new Thread[workers];
            for (int w = 0; w < workers; w++)
            {
                threads[w] = new Thread(() =>
                {
                    ready.Signal();
                    start.Wait();
                    try
                    {
                        for (int i = 0; i < iterations; i++)
                        {
                            state.RecordUsage(inputTokens: 100, cachedReadTokens: 25, outputTokens: 50, estimatedUsd: 0.01);
                        }
                    }
                    catch (Exception ex)
                    {
                        errors.Add(ex);
                    }
                })
                {
                    IsBackground = true
                };
                threads[w].Start();
            }

            Assert.That(ready.Wait(TimeSpan.FromSeconds(10)), Is.True);
            start.Set();
            foreach (var t in threads)
            {
                Assert.That(t.Join(TimeSpan.FromSeconds(30)), Is.True);
            }

            Assert.That(errors, Is.Empty);
            Assert.That(state.UsageStats.TotalInputTokens, Is.EqualTo(totalCalls * 100));
            Assert.That(state.UsageStats.TotalCachedReadTokens, Is.EqualTo(totalCalls * 25));
            Assert.That(state.UsageStats.TotalOutputTokens, Is.EqualTo(totalCalls * 50));
            Assert.That(state.UsageStats.TotalEstimatedUsd, Is.EqualTo(totalCalls * 0.01).Within(1e-6));

            Assert.That(state.MonthlyUsageStats.TotalInputTokens, Is.EqualTo(totalCalls * 100));
            Assert.That(state.MonthlyUsageStats.TotalCachedReadTokens, Is.EqualTo(totalCalls * 25));
            Assert.That(state.MonthlyUsageStats.TotalOutputTokens, Is.EqualTo(totalCalls * 50));
            Assert.That(state.MonthlyUsageStats.TotalEstimatedUsd, Is.EqualTo(totalCalls * 0.01).Within(1e-6));

            var reloaded = new AppState(secrets, earlybirdAvailable: false, settingsPath: settingsPath, eventsLogPath: logPath);
            Assert.That(reloaded.MonthlyUsageStats.TotalInputTokens, Is.EqualTo(totalCalls * 100));
            Assert.That(reloaded.MonthlyUsageStats.TotalCachedReadTokens, Is.EqualTo(totalCalls * 25));
            Assert.That(reloaded.MonthlyUsageStats.TotalOutputTokens, Is.EqualTo(totalCalls * 50));
            Assert.That(reloaded.MonthlyUsageStats.TotalEstimatedUsd, Is.EqualTo(totalCalls * 0.01).Within(1e-6));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
