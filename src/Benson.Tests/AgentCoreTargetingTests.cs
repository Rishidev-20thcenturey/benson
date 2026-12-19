using Benson.Core.Abstractions;
using Benson.Core.Brain;
using Benson.Core.Models;
using NUnit.Framework;

namespace Benson.Tests;

[TestFixture]
public sealed class AgentCoreTargetingTests
{
    [Test]
    public void NormalizedRoleAndTextScore_HandleAxAndWindowsUiaRolesAndScoreLadder()
    {
        Assert.That(TargetResolver.NormalizedRole("AXButton"), Is.EqualTo("button"));
        Assert.That(TargetResolver.NormalizedRole("ControlType.Button"), Is.EqualTo("button"));
        Assert.That(TargetResolver.NormalizedRole("ButtonControlType"), Is.EqualTo("button"));
        Assert.That(TargetResolver.NormalizedRole("UIA_Edit"), Is.EqualTo("edit"));

        Assert.That(TargetResolver.IsInteractive("ControlType.Button"), Is.True);
        Assert.That(TargetResolver.IsInteractive("ControlType.Edit"), Is.True);
        Assert.That(TargetResolver.IsInteractive("AXStaticText"), Is.False);

        Assert.That(TargetResolver.TextScore("Send", "Send"), Is.EqualTo(100));
        Assert.That(TargetResolver.TextScore("Send", "Send Message"), Is.EqualTo(70));
        Assert.That(TargetResolver.TextScore("Send", "Click Send Now"), Is.EqualTo(55));
        Assert.That(TargetResolver.TextScore("Send", "Resend"), Is.EqualTo(40));
        Assert.That(TargetResolver.TextScore("Send Button", "Send"), Is.EqualTo(35));
        Assert.That(TargetResolver.TextScore("Send", "Cancel"), Is.EqualTo(0));
    }

    [Test]
    public void BestMatch_DisambiguatesByRoleNearAnchorAndEnabledState()
    {
        var nodes = new List<AXNodeSnapshot>
        {
            new(1, "ControlType.Text", "Email", null, 100, 100, 80, 24),
            new(2, "ControlType.Button", "Delete", null, 120, 140, 80, 32, IsEnabled: false),
            new(3, "ControlType.Button", "Delete", null, 120, 180, 80, 32, IsEnabled: true),
            new(4, "ControlType.Text", "Billing", null, 100, 500, 80, 24),
            new(5, "ControlType.Button", "Delete", null, 120, 530, 80, 32, IsEnabled: true),
            new(6, "ControlType.Edit", "Search", "Search mail", 400, 50, 220, 30)
        };

        // Spatial `near` picks the Delete button next to Billing over the one near Email.
        var nearBilling = TargetResolver.BestMatch("Delete", nodes, role: "button", near: "Billing");
        Assert.That(nearBilling, Is.Not.Null);
        Assert.That(nearBilling!.Node.Id, Is.EqualTo(5));

        // Enabled button beats disabled button at equal position/anchor.
        var nearEmail = TargetResolver.BestMatch("Delete", nodes, role: "button", near: "Email");
        Assert.That(nearEmail, Is.Not.Null);
        Assert.That(nearEmail!.Node.Id, Is.EqualTo(3));

        // Role synonym "field" matches ControlType.Edit.
        var searchField = TargetResolver.BestMatch("Search", nodes, role: "field");
        Assert.That(searchField, Is.Not.Null);
        Assert.That(searchField!.Node.Id, Is.EqualTo(6));
    }

    [Test]
    public void BestOcrMatch_UsesSpatialNearAcrossOcrAndAxAnchors()
    {
        var ocrTargets = new List<OcrTextTarget>
        {
            new("Settings", new RectD(50, 100, 80, 20), new PointD(90, 110)),
            new("Edit", new RectD(150, 100, 50, 20), new PointD(175, 110)),
            new("Profile", new RectD(50, 400, 80, 20), new PointD(90, 410)),
            new("Edit", new RectD(150, 400, 50, 20), new PointD(175, 410))
        };

        var nearProfile = TargetResolver.BestOcrMatch("Edit", ocrTargets, near: "Profile");
        Assert.That(nearProfile, Is.Not.Null);
        Assert.That(nearProfile!.Target.Center.Y, Is.EqualTo(410.0));

        var axAnchor = new List<AXNodeSnapshot>
        {
            new(1, "ControlType.Text", "Account Banner", null, 50, 95, 100, 25)
        };
        var nearAx = TargetResolver.BestOcrMatch("Edit", ocrTargets, near: "Account Banner", axAnchors: axAnchor);
        Assert.That(nearAx, Is.Not.Null);
        Assert.That(nearAx!.Target.Center.Y, Is.EqualTo(110.0));
    }

    [Test]
    public void SnapTarget_SnapsNearMissOnlyToInteractiveControls()
    {
        var nodes = new List<AXNodeSnapshot>
        {
            new(1, "AXStaticText", "Label", null, 100, 100, 100, 30),
            new(2, "ControlType.Button", "Submit", null, 200, 200, 100, 40)
        };

        // Already inside interactive control -> no snap needed.
        Assert.That(TargetResolver.SnapTarget(new PointD(250, 220), nodes), Is.Null);

        // Near static text only -> ignored.
        Assert.That(TargetResolver.SnapTarget(new PointD(100, 95), nodes, tolerance: 10), Is.Null);

        // 5px outside Submit button -> snapped cleanly inside.
        var snap = TargetResolver.SnapTarget(new PointD(250, 195), nodes, tolerance: 10);
        Assert.That(snap, Is.Not.Null);
        Assert.That(snap!.Node.Id, Is.EqualTo(2));
        Assert.That(snap.Distance, Is.EqualTo(5.0).Within(0.01));
        Assert.That(nodes[1].Frame.Contains(snap.Point), Is.True);

        // Far away -> null.
        Assert.That(TargetResolver.SnapTarget(new PointD(500, 500), nodes, tolerance: 10), Is.Null);
    }

    [Test]
    public void Helpers_SoMBadgesFormatOcrTargetsDescribeWaitPolicyAndClickAccuracyLog()
    {
        var frame = new CapturedFrame(
            JpegData: [],
            LogicalBounds: new RectD(0, 0, 1000, 500),
            EncodedSize: new SizeD(1000, 500),
            DHash: 0,
            CaptureMs: 5,
            IsWindowCrop: false,
            RedactedCount: 0);

        var hits = new List<OcrHit>
        {
            new("Bottom", new PointD(100, 300), new RectD(80, 290, 40, 20), 0.99f),
            new("Top", new PointD(100, 100), new RectD(80, 90, 40, 20), 0.99f)
        };
        var formatted = TargetResolver.FormatOcrTargets(hits, frame);
        Assert.That(formatted, Is.Not.Null);
        Assert.That(formatted!.IndexOf("\"Top\"", StringComparison.Ordinal), Is.LessThan(formatted.IndexOf("\"Bottom\"", StringComparison.Ordinal)));

        var desktop = new AccessibilitySnapshot(
            Pid: 1, AppName: "App", ProcessIdOrBundle: "app", WindowTitle: "Main", WindowFrame: null,
            Nodes: [new AXNodeSnapshot(1, "ControlType.Button", "OK", null, 10, 10, 40, 20), new AXNodeSnapshot(2, "AXStaticText", "Hi", null, 10, 40, 40, 20)],
            SecureFieldRects: []);
        Assert.That(TargetResolver.BuildSoMBadges(desktop, enabled: false), Is.Empty);
        var badges = TargetResolver.BuildSoMBadges(desktop, enabled: true);
        Assert.That(badges, Has.Count.EqualTo(1));
        Assert.That(badges[0].Id, Is.EqualTo(1));

        Assert.That(TargetResolver.Describe("ControlType.Button", "Send"), Is.EqualTo("Button \"Send\""));
        Assert.That(TargetResolver.Describe("AXButton", "sk-ant-api03-1234567890abcdef1234"), Does.Contain("[REDACTED_SECRET]"));
        Assert.That(TargetResolver.TypedDetail(12, "Search box"), Is.EqualTo("typed 12 chars into Search box"));
        Assert.That(TargetResolver.RenumberedIdDetail(4), Does.Contain("#4"));

        // WaitPolicy caps wait at 2000ms and clamps wait_for timeouts.
        Assert.That(WaitPolicy.ClampedWaitMs(null), Is.EqualTo(WaitPolicy.DefaultWaitMs));
        Assert.That(WaitPolicy.ClampedWaitMs(10), Is.EqualTo(WaitPolicy.MinWaitMs));
        Assert.That(WaitPolicy.ClampedWaitMs(9000), Is.EqualTo(WaitPolicy.MaxWaitMs));
        Assert.That(WaitPolicy.ClampedTimeout(null, WaitPolicy.DefaultWaitForTimeoutMs), Is.EqualTo(3000));
        Assert.That(WaitPolicy.ClampedTimeout(50, 3000), Is.EqualTo(WaitPolicy.MinTimeoutMs));
        Assert.That(WaitPolicy.ClampedTimeout(60_000, 3000), Is.EqualTo(WaitPolicy.MaxTimeoutMs));

        // ClickAccuracyLog rolling telemetry.
        var log = new ClickAccuracyLog();
        log.Record(new ClickSample("claude-sonnet-4-6", LandedOnControl: true, Snapped: false, ChangedNothing: false, Failed: false));
        log.Record(new ClickSample("claude-sonnet-4-6", LandedOnControl: true, Snapped: true, ChangedNothing: false, Failed: false));
        var summary = ClickAccuracy.Summarize(log.Samples)["claude-sonnet-4-6"];
        Assert.That(summary.Clicks, Is.EqualTo(2));
        Assert.That(summary.OnControl, Is.EqualTo(1));
        Assert.That(summary.OffControl, Is.EqualTo(1));
        Assert.That(summary.OnControlRate, Is.EqualTo(0.5).Within(0.001));
        Assert.That(summary.TroubleRate, Is.EqualTo(0.5).Within(0.001));
        Assert.That(log.SummaryLine(0), Does.Contain("claude-sonnet-4-6"));
        Assert.That(log.SummaryLine(2), Is.Null);
    }
}
