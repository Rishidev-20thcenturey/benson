using Benson.Core.Brain;
using Benson.Core.Models;
using NUnit.Framework;

namespace Benson.Tests;

[TestFixture]
public sealed class AgentCoreCompletionTests
{
    [Test]
    public void ParseSettingAndToWireValue_RoundTripAndDefaults()
    {
        Assert.That(CompletionCheck.ParseSetting("off"), Is.EqualTo(CompletionCheckSetting.Off));
        Assert.That(CompletionCheck.ParseSetting("none"), Is.EqualTo(CompletionCheckSetting.Off));
        Assert.That(CompletionCheck.ParseSetting("disabled"), Is.EqualTo(CompletionCheckSetting.Off));
        Assert.That(CompletionCheck.ParseSetting("local"), Is.EqualTo(CompletionCheckSetting.Local));
        Assert.That(CompletionCheck.ParseSetting("model"), Is.EqualTo(CompletionCheckSetting.Model));
        Assert.That(CompletionCheck.ParseSetting("vision"), Is.EqualTo(CompletionCheckSetting.Model));
        Assert.That(CompletionCheck.ParseSetting(null), Is.EqualTo(CompletionCheckSetting.Local));
        Assert.That(CompletionCheck.ParseSetting("unknown"), Is.EqualTo(CompletionCheckSetting.Local));

        Assert.That(CompletionCheck.ToWireValue(CompletionCheckSetting.Off), Is.EqualTo("off"));
        Assert.That(CompletionCheck.ToWireValue(CompletionCheckSetting.Local), Is.EqualTo("local"));
        Assert.That(CompletionCheck.ToWireValue(CompletionCheckSetting.Model), Is.EqualTo("model"));
    }

    [Test]
    public void SelectMode_PrefersLocalWhenExpectedTextProvidedAndSkipsUnchangedOrUndoneTasks()
    {
        Assert.That(
            CompletionCheck.SelectMode(planDone: false, expect: "Saved", taskChangedSomething: true, CompletionCheckSetting.Model),
            Is.EqualTo(CompletionCheckMode.None));
        Assert.That(
            CompletionCheck.SelectMode(planDone: true, expect: "Saved", taskChangedSomething: false, CompletionCheckSetting.Model),
            Is.EqualTo(CompletionCheckMode.None));
        Assert.That(
            CompletionCheck.SelectMode(planDone: true, expect: "Saved", taskChangedSomething: true, CompletionCheckSetting.Off),
            Is.EqualTo(CompletionCheckMode.None));

        var local = CompletionCheck.SelectMode(planDone: true, expect: "  Message sent  ", taskChangedSomething: true, CompletionCheckSetting.Local);
        Assert.That(local.Kind, Is.EqualTo(CompletionCheckModeKind.Local));
        Assert.That(local.ExpectedText, Is.EqualTo("Message sent"));

        // Local setting with empty expect does not fall back to model call.
        var localEmpty = CompletionCheck.SelectMode(planDone: true, expect: "   ", taskChangedSomething: true, CompletionCheckSetting.Local);
        Assert.That(localEmpty, Is.EqualTo(CompletionCheckMode.None));

        // Model setting prefers free local match when expect is provided, otherwise uses model check.
        var modelWithExpect = CompletionCheck.SelectMode(planDone: true, expect: "Saved", taskChangedSomething: true, CompletionCheckSetting.Model);
        Assert.That(modelWithExpect.Kind, Is.EqualTo(CompletionCheckModeKind.Local));

        var modelNoExpect = CompletionCheck.SelectMode(planDone: true, expect: null, taskChangedSomething: true, CompletionCheckSetting.Model);
        Assert.That(modelNoExpect, Is.EqualTo(CompletionCheckMode.Model));

        // Direct bool overload when local disabled but model enabled.
        var modelOnly = CompletionCheck.SelectMode(planDone: true, expect: "Saved", taskChangedSomething: true, localEnabled: false, modelEnabled: true);
        Assert.That(modelOnly, Is.EqualTo(CompletionCheckMode.Model));
    }

    [Test]
    public void SearchTerms_IncludesOpeningFourWordsForLongExpectations()
    {
        Assert.That(CompletionCheck.SearchTerms(null), Is.Empty);
        Assert.That(CompletionCheck.SearchTerms("   "), Is.Empty);

        var shortTerms = CompletionCheck.SearchTerms("Order confirmed");
        Assert.That(shortTerms, Is.EqualTo(new List<string> { "Order confirmed" }));

        var mediumTerms = CompletionCheck.SearchTerms("Your invoice has been sent successfully");
        Assert.That(mediumTerms, Has.Count.EqualTo(2));
        Assert.That(mediumTerms[0], Is.EqualTo("Your invoice has been sent successfully"));
        Assert.That(mediumTerms[1], Is.EqualTo("Your invoice has been"));

        var veryLong = string.Join(" ", Enumerable.Repeat("word", 25));
        var longTerms = CompletionCheck.SearchTerms(veryLong);
        Assert.That(longTerms, Is.EqualTo(new List<string> { "word word word word" }));
    }

    [Test]
    public void RepliesAndModelPrompt_AreCleanBoundedAndDashFree()
    {
        var unconfirmed = CompletionCheck.UnconfirmedReply("Draft saved");
        Assert.That(unconfirmed, Does.Contain("Draft saved"));
        Assert.That(unconfirmed, Does.Not.Contain("\u2014"));
        Assert.That(unconfirmed, Does.Not.Contain("\u2013"));

        var prompt = CompletionCheck.ModelCheckPrompt("Line one\nLine two");
        Assert.That(prompt, Does.Contain("COMPLETION CHECK"));
        Assert.That(prompt, Does.Contain("Line one ; Line two"));
        Assert.That(prompt, Does.Not.Contain("\u2014"));

        var (confirmedEmpty, missingEmpty) = CompletionCheck.ModelVerdict(new ModelPlanResponse { Done = true, Say = "   " });
        Assert.That(confirmedEmpty, Is.True);
        Assert.That(missingEmpty, Is.Empty);

        var (confirmedMiss, missingText) = CompletionCheck.ModelVerdict(new ModelPlanResponse { Done = true, Say = "The send dialog is still open." });
        Assert.That(confirmedMiss, Is.False);
        Assert.That(missingText, Is.EqualTo("The send dialog is still open."));

        var modelReply = CompletionCheck.ModelUnconfirmedReply(missingText);
        Assert.That(modelReply, Is.EqualTo("That may not have finished: The send dialog is still open."));
        Assert.That(modelReply, Does.Not.Contain("\u2014"));
        Assert.That(CompletionCheck.RetryCommand, Does.Not.Contain("\u2014"));
    }
}
