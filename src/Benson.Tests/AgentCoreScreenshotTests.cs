using Benson.Core.Brain;
using Benson.Core.Models;
using Benson.Core.State;
using NUnit.Framework;

namespace Benson.Tests;

[TestFixture]
public sealed class AgentCoreScreenshotTests
{
    [Test]
    public void TurnWantsScreenshot_DefaultsEveryTurnExceptPureNonVisual()
    {
        Assert.That(ScreenshotPolicy.TurnWantsScreenshot(pureNonVisual: false, everyTurn: true, appIsVisual: false, forced: false), Is.True);
        Assert.That(ScreenshotPolicy.TurnWantsScreenshot(pureNonVisual: true, everyTurn: true, appIsVisual: true, forced: true), Is.False);
        Assert.That(ScreenshotPolicy.TurnWantsScreenshot(pureNonVisual: false, everyTurn: false, appIsVisual: false, forced: false), Is.False);
        Assert.That(ScreenshotPolicy.TurnWantsScreenshot(pureNonVisual: false, everyTurn: false, appIsVisual: true, forced: false), Is.True);
        Assert.That(ScreenshotPolicy.TurnWantsScreenshot(pureNonVisual: false, everyTurn: false, appIsVisual: false, forced: true), Is.True);
    }

    [Test]
    public void CommandWantsVision_DetectsVisualAndReadingCues()
    {
        Assert.That(ScreenshotPolicy.CommandWantsVision("what's on my screen right now"), Is.True);
        Assert.That(ScreenshotPolicy.CommandWantsVision("summarize this email"), Is.True);
        Assert.That(ScreenshotPolicy.CommandWantsVision("who sent this message"), Is.True);
        Assert.That(ScreenshotPolicy.CommandWantsVision("circle the export button"), Is.True);
        Assert.That(ScreenshotPolicy.CommandWantsVision("open Calculator"), Is.False);
    }

    [Test]
    public void HighResTierEstimationAndDimensions_StayWithinAnthropicLimits()
    {
        Assert.That(ScreenshotPolicy.SupportsHighResTier("claude-opus-4-7"), Is.True);
        Assert.That(ScreenshotPolicy.SupportsHighResTier("claude-sonnet-5-5"), Is.True);
        Assert.That(ScreenshotPolicy.SupportsHighResTier("claude-opus-5"), Is.True);
        Assert.That(ScreenshotPolicy.SupportsHighResTier("claude-sonnet-4-6"), Is.False);
        Assert.That(ScreenshotPolicy.SupportsHighResTier("gpt-5.4"), Is.False);

        Assert.That(ScreenshotPolicy.EstimatedImageTokens(0, 100), Is.EqualTo(0));
        Assert.That(ScreenshotPolicy.EstimatedImageTokens(28, 28), Is.EqualTo(1));
        Assert.That(ScreenshotPolicy.EstimatedImageTokens(29, 28), Is.EqualTo(2));

        Assert.That(ScreenshotPolicy.EstimatedBase64UploadBytes(0), Is.EqualTo(0));
        Assert.That(ScreenshotPolicy.EstimatedBase64UploadBytes(3), Is.EqualTo(4));
        Assert.That(ScreenshotPolicy.EstimatedBase64UploadBytes(4), Is.EqualTo(8));

        SizeD[] displays =
        [
            new(1512, 982),
            new(2560, 1440),
            new(3440, 1440),
            new(2732, 2048)
        ];
        foreach (var size in displays)
        {
            int maxW = ScreenshotPolicy.HighResMaxWidth(size);
            int scaledH = (int)Math.Floor(maxW * (size.Height / size.Width));
            Assert.That(maxW, Is.GreaterThanOrEqualTo(320));
            Assert.That(Math.Max(maxW, scaledH), Is.LessThanOrEqualTo(ScreenshotPolicy.HighResMaxLongEdge));
            Assert.That(
                ScreenshotPolicy.EstimatedImageTokens(maxW, scaledH),
                Is.LessThanOrEqualTo(ScreenshotPolicy.HighResMaxImageTokens));
        }

        // Standard 1512x982 stays native 1:1.
        Assert.That(ScreenshotPolicy.HighResMaxWidth(new SizeD(1512, 982)), Is.EqualTo(1512));
    }

    [Test]
    public void MetricsLineAndAgentCoreSettingsDefaults_AreConsistent()
    {
        var line = ScreenshotPolicy.MetricsLine(
            width: 1280,
            height: 720,
            bytes: 65_536,
            captureMs: 24,
            encodeMs: 11.4,
            highRes: true,
            reused: false);
        Assert.That(line, Does.Contain("1280x720 px"));
        Assert.That(line, Does.Contain("capture 24 ms"));
        Assert.That(line, Does.Contain("encode 11 ms"));
        Assert.That(line, Does.Contain("64 KB"));
        Assert.That(line, Does.Contain("high-res"));

        var reusedLine = ScreenshotPolicy.MetricsLine(1024, 640, 32_768, 0, null, highRes: false, reused: true);
        Assert.That(reusedLine, Does.Contain("reused"));
        Assert.That(reusedLine, Does.Contain("encode cached"));
        Assert.That(reusedLine, Does.Not.Contain("high-res"));

        var defaults = new AppSettings();
        Assert.That(AgentCoreSettings.ScreenshotEveryTurn(defaults), Is.True);
        Assert.That(AgentCoreSettings.ConfirmSends(defaults), Is.True);
        Assert.That(AgentCoreSettings.GuardUnrequestedLinks(defaults), Is.True);
        Assert.That(AgentCoreSettings.SnapNearMissClicks(defaults), Is.True);
        Assert.That(AgentCoreSettings.UseLocalAddresseeFilter(defaults), Is.True);
        Assert.That(AgentCoreSettings.PauseListeningWhenLocked(defaults), Is.True);
        Assert.That(AgentCoreSettings.ListeningEnabled(defaults), Is.True);
        Assert.That(AgentCoreSettings.GetCompletionCheckSetting(defaults), Is.EqualTo(CompletionCheckSetting.Local));
        Assert.That(AgentCoreSettings.VerifyCompletionLocally(defaults), Is.True);
        Assert.That(AgentCoreSettings.ModelCompletionCheck(defaults), Is.False);
        Assert.That(AgentCoreSettings.GetStatusPillPlacement(defaults), Is.EqualTo(StatusPillPlacement.TopCenter));
    }
}
