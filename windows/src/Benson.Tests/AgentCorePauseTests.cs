using Benson.Core.Brain;
using Benson.Core.Models;
using Benson.Core.State;
using NUnit.Framework;

namespace Benson.Tests;

[TestFixture]
public sealed class AgentCorePauseTests
{
    [Test]
    public void IsResumeCommand_RecognizesStandardSingleAndMultiWordCustomWakeWords()
    {
        Assert.That(PausePolicy.IsResumeCommand("continue"), Is.True);
        Assert.That(PausePolicy.IsResumeCommand("ok Benson, please resume"), Is.True);
        Assert.That(PausePolicy.IsResumeCommand("keep going now"), Is.True);
        Assert.That(PausePolicy.IsResumeCommand("pick up where you left off"), Is.True);

        // Single-word custom wake word.
        Assert.That(PausePolicy.IsResumeCommand("Friday, continue please", wakeWord: "Friday"), Is.True);

        // Audit fix: multi-word custom wake words (both with filler prefix and two non-filler words).
        Assert.That(PausePolicy.IsResumeCommand("Hey Friday, continue", wakeWord: "Hey Friday"), Is.True);
        Assert.That(PausePolicy.IsResumeCommand("Friday, resume", wakeWord: "Hey Friday"), Is.True);
        Assert.That(PausePolicy.IsResumeCommand("Computer One, resume please", wakeWord: "Computer One"), Is.True);
        Assert.That(PausePolicy.IsResumeCommand("ok Computer One, keep going", wakeWord: "Computer One"), Is.True);
    }

    [Test]
    public void IsResumeCommand_RejectsRealCommandsAndEmptyInput()
    {
        Assert.That(PausePolicy.IsResumeCommand(""), Is.False);
        Assert.That(PausePolicy.IsResumeCommand("   "), Is.False);
        Assert.That(PausePolicy.IsResumeCommand("open Slack instead"), Is.False);
        Assert.That(PausePolicy.IsResumeCommand("continue to the second tab and close it"), Is.False);
        Assert.That(PausePolicy.IsResumeCommand("Hey Friday, open Chrome", wakeWord: "Hey Friday"), Is.False);
        Assert.That(PausePolicy.IsResumeCommand("Computer One", wakeWord: "Computer One"), Is.False);
    }

    [Test]
    public void PauseConstantsAndNotExecutedLines_AreCleanAndRegisteredInPillVocabulary()
    {
        Assert.That(StatusPillPolicy.AllowedActingLabels, Does.Contain(PausePolicy.PausedStatusLabel));
        Assert.That(PausePolicy.ExpirySeconds, Is.GreaterThanOrEqualTo(60.0));

        Assert.That(PausePolicy.PausedStatusLabel, Does.Not.Contain("\u2014"));
        Assert.That(PausePolicy.PausedStatusLabel, Does.Not.Contain("\u2013"));
        Assert.That(PausePolicy.ResumeNote, Does.Not.Contain("\u2014"));
        Assert.That(PausePolicy.ResumeNote, Does.Not.Contain("\u2013"));
        Assert.That(PausePolicy.NotExecutedReason, Does.Not.Contain("\u2014"));

        var actions = new List<ActionStep>
        {
            new() { Op = "click", X = 100, Y = 200 },
            new() { Op = "type_text", Text = "hello" }
        };
        var lines = PausePolicy.NotExecutedLines(actions);
        Assert.That(lines, Has.Count.EqualTo(2));
        Assert.That(lines[0], Is.EqualTo($"ERR click: {PausePolicy.NotExecutedReason}"));
        Assert.That(lines[1], Is.EqualTo($"ERR type_text: {PausePolicy.NotExecutedReason}"));
        Assert.That(PausePolicy.NotExecutedLines([]), Is.Empty);
    }
}
