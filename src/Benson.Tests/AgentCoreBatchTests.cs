using Benson.Core.Brain;
using Benson.Core.Models;
using NUnit.Framework;

namespace Benson.Tests;

[TestFixture]
public sealed class AgentCoreBatchTests
{
    [Test]
    public void BatchResultLines_PrefixOkAndErrWithAsciiPunctuation()
    {
        var ok = BatchExecutionPolicy.ResultLine("click", "clicked at (100,200)", failed: false);
        var err = BatchExecutionPolicy.ResultLine("click", "target not found", failed: true);

        Assert.That(ok, Is.EqualTo("OK click: clicked at (100,200)"));
        Assert.That(err, Is.EqualTo("ERR click: target not found"));
        Assert.That(BatchExecutionPolicy.NotExecutedReason, Does.Not.Contain("\u2014"));
        Assert.That(BatchExecutionPolicy.NotExecutedReason, Does.Not.Contain("\u2013"));
        Assert.That(BatchExecutionPolicy.UnchangedClickBeforeKeysNote, Does.Not.Contain("\u2014"));
        Assert.That(BatchExecutionPolicy.UnchangedClickBeforeKeysNote, Does.Not.Contain("\u2013"));
    }

    [Test]
    public void BatchNotExecutedLines_ReportsEveryRemainingStepInOrder()
    {
        var remaining = new List<ActionStep>
        {
            new() { Op = "type_text", Text = "hello" },
            new() { Op = "key", Key = "return" }
        };

        var lines = BatchExecutionPolicy.NotExecutedLines(remaining);
        Assert.That(lines, Has.Count.EqualTo(2));
        Assert.That(lines[0], Is.EqualTo($"ERR type_text: {BatchExecutionPolicy.NotExecutedReason}"));
        Assert.That(lines[1], Is.EqualTo($"ERR key: {BatchExecutionPolicy.NotExecutedReason}"));
        Assert.That(BatchExecutionPolicy.NotExecutedLines([]), Is.Empty);
    }

    [Test]
    public void BatchShouldStopBeforeKeys_GuardsUnchangedClickUnlessTextInputFocused()
    {
        Assert.That(BatchExecutionPolicy.ShouldStopBeforeKeys(true, "key", focusIsTextInput: false), Is.True);
        Assert.That(BatchExecutionPolicy.ShouldStopBeforeKeys(true, "hotkey", focusIsTextInput: false), Is.True);
        Assert.That(BatchExecutionPolicy.ShouldStopBeforeKeys(true, "key", focusIsTextInput: true), Is.False);
        Assert.That(BatchExecutionPolicy.ShouldStopBeforeKeys(true, "hotkey", focusIsTextInput: true), Is.False);
        Assert.That(BatchExecutionPolicy.ShouldStopBeforeKeys(false, "key", focusIsTextInput: false), Is.False);
        Assert.That(BatchExecutionPolicy.ShouldStopBeforeKeys(true, "click", focusIsTextInput: false), Is.False);
        Assert.That(BatchExecutionPolicy.ShouldStopBeforeKeys(true, "type_text", focusIsTextInput: false), Is.False);
    }

    [Test]
    public void ResolveIdTargetedPointerAction_ClickBecomesAxPress()
    {
        var action = new ActionStep { Op = "click", Id = 7 };
        var resolved = TargetResolver.ResolveIdTargetedPointerAction(action, node: null, frame: null);

        Assert.That(resolved.Op, Is.EqualTo("ax_press"));
        Assert.That(resolved.Id, Is.EqualTo(7));
        Assert.That(resolved.X, Is.Null);
        Assert.That(resolved.Y, Is.Null);
    }

    [Test]
    public void ResolveIdTargetedPointerAction_DoubleClickHoverRightClickProjectCenterToModelSpace()
    {
        var node = new AXNodeSnapshot(12, "AXButton", "Play", null, 400, 200, 200, 100);
        // Logical center is (500, 250). Frame spans (0,0,1000,500) -> encoded 2000x1000.
        var frame = new CapturedFrame(
            JpegData: [],
            LogicalBounds: new RectD(0, 0, 1000, 500),
            EncodedSize: new SizeD(2000, 1000),
            DHash: 1,
            CaptureMs: 10,
            IsWindowCrop: false,
            RedactedCount: 0);

        var dbl = TargetResolver.ResolveIdTargetedPointerAction(
            new ActionStep { Op = "double_click", Id = 12 }, node, frame, ModelCoordinateSpace.Pixels);
        Assert.That(dbl.Op, Is.EqualTo("double_click"));
        Assert.That(dbl.X, Is.EqualTo(1000.0).Within(0.1));
        Assert.That(dbl.Y, Is.EqualTo(500.0).Within(0.1));

        var hover = TargetResolver.ResolveIdTargetedPointerAction(
            new ActionStep { Op = "hover", Id = 12 }, node, frame, ModelCoordinateSpace.Normalized1000);
        Assert.That(hover.Op, Is.EqualTo("hover"));
        Assert.That(hover.X, Is.EqualTo(500.0).Within(0.1));
        Assert.That(hover.Y, Is.EqualTo(500.0).Within(0.1));

        var right = TargetResolver.ResolveIdTargetedPointerAction(
            new ActionStep { Op = "right_click", Id = 12 }, node, frame: null);
        Assert.That(right.X, Is.EqualTo(500.0).Within(0.1));
        Assert.That(right.Y, Is.EqualTo(250.0).Within(0.1));

        // Explicit x/y is untouched.
        var explicitClick = new ActionStep { Op = "click", Id = 12, X = 10, Y = 20 };
        var unchanged = TargetResolver.ResolveIdTargetedPointerAction(explicitClick, node, frame);
        Assert.That(unchanged.Op, Is.EqualTo("click"));
        Assert.That(unchanged.X, Is.EqualTo(10.0));
        Assert.That(unchanged.Y, Is.EqualTo(20.0));
    }

    [Test]
    public void MissingPointerTargetDetail_ExplainsStaleId()
    {
        var withId = TargetResolver.MissingPointerTargetDetail(new ActionStep { Op = "double_click", Id = 99 });
        var withoutId = TargetResolver.MissingPointerTargetDetail(new ActionStep { Op = "click" });

        Assert.That(withId, Does.Contain("#99"));
        Assert.That(withId, Does.Contain("accessibility"));
        Assert.That(withoutId, Does.Contain("x/y"));
    }

    [Test]
    public void ClickLeftPixelsUnchanged_TightRoiCatchesSmallToggleChange()
    {
        Assert.That(ClickAccuracy.ClickLeftPixelsUnchanged(wideDiffBits: 0, tightDiffBits: 0), Is.True);
        Assert.That(ClickAccuracy.ClickLeftPixelsUnchanged(wideDiffBits: 1, tightDiffBits: 1), Is.True);
        Assert.That(ClickAccuracy.ClickLeftPixelsUnchanged(wideDiffBits: 0, tightDiffBits: 2), Is.False);
        Assert.That(ClickAccuracy.ClickLeftPixelsUnchanged(wideDiffBits: 1, tightDiffBits: 4), Is.False);
        Assert.That(ClickAccuracy.ClickLeftPixelsUnchanged(wideDiffBits: 2, tightDiffBits: 0), Is.False);
        Assert.That(ClickAccuracy.ClickLeftPixelsUnchanged(wideDiffBits: 0, tightDiffBits: null), Is.True);
        Assert.That(ClickAccuracy.ClickLeftPixelsUnchanged(wideDiffBits: 3, tightDiffBits: null), Is.False);
    }

    [Test]
    public void CachedCenterStillMatches_RefusesStaleControlAtRememberedPoint()
    {
        Assert.That(TargetResolver.CachedCenterStillMatches("AXButton", "Save", "AXButton", "Save"), Is.True);
        Assert.That(TargetResolver.CachedCenterStillMatches("AXButton", "Save", "AXButton", "Save Document"), Is.True);
        Assert.That(TargetResolver.CachedCenterStillMatches("AXButton", "Save", "AXButton", "Delete"), Is.False);
        Assert.That(TargetResolver.CachedCenterStillMatches("AXButton", "Save", "AXButton", ""), Is.False);
        Assert.That(TargetResolver.CachedCenterStillMatches("AXButton", "", "ControlType.Button", ""), Is.True);
        Assert.That(TargetResolver.CachedCenterStillMatches("AXButton", "", "AXTextField", ""), Is.False);
    }

    [Test]
    public void BackgroundModePolicy_DistinguishesSilentAndForegroundSteps()
    {
        Assert.That(BackgroundModePolicy.NeedsForeground("type_text", "typed 5 chars"), Is.True);
        Assert.That(BackgroundModePolicy.NeedsForeground("key", "pressed return"), Is.True);
        Assert.That(BackgroundModePolicy.NeedsForeground("hotkey", "ctrl+s"), Is.True);
        Assert.That(BackgroundModePolicy.NeedsForeground("ax_press", "Invoked button"), Is.False);
        Assert.That(BackgroundModePolicy.NeedsForeground("ax_press", "Clicked center of AX element"), Is.True);
        Assert.That(BackgroundModePolicy.NeedsForeground("press", "OCR clicked \"Send\""), Is.True);
        Assert.That(BackgroundModePolicy.NeedsForeground("click", "Background click-and-restore"), Is.True);

        var results = new List<string>
        {
            "OK ax_press: Invoked button",
            "OK type_text: typed 10 chars",
            "ERR key: not executed",
            "OK press: OCR clicked \"Send\""
        };
        Assert.That(BackgroundModePolicy.ForegroundSteps(results), Is.EqualTo(2));
        Assert.That(BackgroundModePolicy.LogLine(1), Is.EqualTo("Background Mode: 1 step needed the front window"));
        Assert.That(BackgroundModePolicy.LogLine(3), Is.EqualTo("Background Mode: 3 steps needed the front window"));

        var explanation = BackgroundModePolicy.Explanation(2);
        Assert.That(explanation, Does.Contain("2 steps"));
        Assert.That(explanation, Does.Not.Contain("\u2014"));
        Assert.That(explanation, Does.Not.Contain("\u2013"));
    }
}
