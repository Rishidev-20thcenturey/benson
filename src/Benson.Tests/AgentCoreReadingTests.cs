using Benson.Core.Brain;
using Benson.Core.Models;
using Benson.Core.Security;
using NUnit.Framework;

namespace Benson.Tests;

[TestFixture]
public sealed class AgentCoreReadingTests
{
    [Test]
    public void ParseScope_MapsAliasesAndDefaultsToFocusedWindow()
    {
        Assert.That(WindowTextReaderHelpers.ParseScope("page"), Is.EqualTo(ReadTextScope.Page));
        Assert.That(WindowTextReaderHelpers.ParseScope("browser"), Is.EqualTo(ReadTextScope.Page));
        Assert.That(WindowTextReaderHelpers.ParseScope("selection"), Is.EqualTo(ReadTextScope.Selection));
        Assert.That(WindowTextReaderHelpers.ParseScope("selected"), Is.EqualTo(ReadTextScope.Selection));
        Assert.That(WindowTextReaderHelpers.ParseScope("document"), Is.EqualTo(ReadTextScope.Document));
        Assert.That(WindowTextReaderHelpers.ParseScope("pdf"), Is.EqualTo(ReadTextScope.Document));
        Assert.That(WindowTextReaderHelpers.ParseScope(null), Is.EqualTo(ReadTextScope.FocusedWindow));
        Assert.That(WindowTextReaderHelpers.ParseScope("window"), Is.EqualTo(ReadTextScope.FocusedWindow));
    }

    [Test]
    public void Assemble_CleansDedupesRedactsSecretsAndRespectsMaxChars()
    {
        string[] fragments =
        [
            "  First line  ",
            "",
            "First line",
            "Secret key: sk-ant-api03-1234567890abcdef1234",
            "   Final paragraph   "
        ];

        var (text, truncated) = WindowTextReaderHelpers.Assemble(fragments, maxChars: 500, redactSecrets: true);
        Assert.That(truncated, Is.False);
        Assert.That(text, Is.EqualTo("First line\nSecret key: [REDACTED_SECRET]\nFinal paragraph"));
        Assert.That(text, Does.Not.Contain("sk-ant-api03"));

        var (capped, wasTruncated) = WindowTextReaderHelpers.Assemble(fragments, maxChars: 18, redactSecrets: true);
        Assert.That(wasTruncated, Is.True);
        Assert.That(capped.Length, Is.LessThanOrEqualTo(18));
    }

    [Test]
    public void ChunkText_SplitsAtBoundariesRespectsMaxChunksAndRedactsSecrets()
    {
        var raw = "Paragraph one with several words.\nParagraph two has token ghp_1234567890abcdefghij1234 inside.\nParagraph three closes out.";
        var chunks = WindowTextReaderHelpers.ChunkText(raw, chunkSize: 45, maxChunks: 2, redactSecrets: true);

        Assert.That(chunks, Has.Count.EqualTo(2));
        Assert.That(string.Join("\n", chunks), Does.Not.Contain("ghp_1234567890abcdefghij1234"));
        Assert.That(WindowTextReaderHelpers.ChunkText("   "), Is.Empty);
    }

    [Test]
    public void FormattedAndPageTextScript_AreReadOnlyAndRedactSecrets()
    {
        var result = new WindowTextReadResult(
            Ok: true,
            Text: "Auth: Bearer eyJhbGciOiJIUzI1NiJ9.abcdefghijk.lmnopqrstuv",
            Source: "accessibility",
            Truncated: true);
        var formatted = WindowTextReaderHelpers.Formatted(
            result,
            app: "Google Chrome",
            windowTitle: "Token sk-proj-abcdefghijklmnop123456 - Docs",
            redactSecrets: true);

        Assert.That(formatted, Does.StartWith("TEXT OF Google Chrome: Token [REDACTED_SECRET] - Docs"));
        Assert.That(formatted, Does.Contain("from accessibility, cut off at"));
        Assert.That(formatted, Does.Not.Contain("sk-proj-abcdefghijklmnop123456"));
        Assert.That(formatted, Does.Not.Contain("eyJhbGciOiJIUzI1NiJ9"));

        var js = WindowTextReaderHelpers.PageTextScript(4000);
        Assert.That(js, Does.Contain("document.body"));
        Assert.That(js, Does.Contain("innerText"));
        Assert.That(js, Does.Not.Contain("fetch("));
        Assert.That(js, Does.Not.Contain("cookie"));
        Assert.That(js, Does.Not.Contain("localStorage"));
    }

    [Test]
    public void SafetyGate_AllowsReadTextEvenWhenWebTainted()
    {
        Assert.That(SafetyGate.EvaluateRisk(new ActionStep { Op = "read_text" }, webTainted: false), Is.Null);
        Assert.That(SafetyGate.EvaluateRisk(new ActionStep { Op = "read_text" }, webTainted: true), Is.Null);
    }
}
