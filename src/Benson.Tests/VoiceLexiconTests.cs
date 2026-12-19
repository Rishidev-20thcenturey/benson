using Benson.Core.Audio;
using NUnit.Framework;

namespace Benson.Tests;

/// <summary>
/// Shared voice data tests: verifies that <c>resources/Shared/voice-lexicon.json</c> loads cleanly,
/// stays identical to <see cref="VoiceLexicon.BuiltIn"/>, rejects unsafe/malformed payloads,
/// activates locale packs only for preferred languages, and matches the Earlybird engine constants.
/// </summary>
[TestFixture]
public sealed class VoiceLexiconTests
{
    [Test]
    public void SharedLexiconFile_MatchesBuiltInData_AndLoadsFromDisk()
    {
        var path = VoiceLexicon.ResolveSharedFile(VoiceLexicon.FileName);
        Assert.That(path, Is.Not.Null, "resources/Shared/voice-lexicon.json must be discoverable from the test runner.");

        var bytes = File.ReadAllBytes(path!);
        var decoded = VoiceLexicon.Decode(bytes);
        Assert.That(decoded, Is.Not.Null, "voice-lexicon.json must decode with every field present.");
        Assert.That(
            decoded,
            Is.EqualTo(VoiceLexicon.BuiltIn),
            "resources/Shared/voice-lexicon.json and VoiceLexicon.BuiltIn drifted.");

        var fromDisk = VoiceLexicon.LoadFromDisk();
        Assert.That(fromDisk, Is.EqualTo(VoiceLexicon.BuiltIn), "LoadFromDisk must find and decode the shared file.");

        var roundTrip = VoiceLexicon.Decode(VoiceLexicon.EncodeUtf8(VoiceLexicon.BuiltIn));
        Assert.That(roundTrip, Is.EqualTo(VoiceLexicon.BuiltIn));
    }

    [Test]
    public void MalformedOrUnsafeLexicon_IsRejected()
    {
        Assert.That(VoiceLexicon.Decode("not json"), Is.Null);
        Assert.That(VoiceLexicon.Decode("{}"), Is.Null, "Missing fields must be rejected, not defaulted.");
        Assert.That(VoiceLexicon.Decode(string.Empty), Is.Null);

        // A file with no stop words would silently disable the voice kill switch.
        var noStop = VoiceLexicon.BuiltIn with
        {
            English = VoiceLexicon.BuiltIn.English with { Stop = [] }
        };
        Assert.That(noStop.IsUsable, Is.False);
        Assert.That(VoiceLexicon.Decode(VoiceLexicon.EncodeUtf8(noStop)), Is.Null);

        var noDeny = VoiceLexicon.BuiltIn with
        {
            English = VoiceLexicon.BuiltIn.English with { Deny = [] }
        };
        Assert.That(noDeny.IsUsable, Is.False);
        Assert.That(VoiceLexicon.Decode(VoiceLexicon.EncodeUtf8(noDeny)), Is.Null);

        var futureSchema = VoiceLexicon.BuiltIn with { SchemaVersion = 99 };
        Assert.That(VoiceLexicon.Decode(VoiceLexicon.EncodeUtf8(futureSchema)), Is.Null);
    }

    [Test]
    public void SentenceFinalContinuationList_DropsPronounsAndVerbs()
    {
        var english = new VoiceLexicon.Resolved(VoiceLexicon.BuiltIn, ["en-US"]);
        var words = english.ContinuationWords;

        foreach (var kept in new[] { "and", "or", "to", "of", "the", "my", "best", "um", "uh" })
        {
            Assert.That(words.Contains(kept), Is.True, $"{kept} still means the speaker is mid-thought.");
        }

        foreach (var removed in new[]
        {
            "this", "that", "these", "those", "open", "play", "check", "show", "tell",
            "go", "find", "click", "type", "send", "search"
        })
        {
            Assert.That(words.Contains(removed), Is.False, $"{removed} can end a complete command.");
        }

        Assert.That(VoiceEndpointPolicy.HasTrailingContinuationWord("what is this", english), Is.False);
        Assert.That(VoiceEndpointPolicy.HasTrailingContinuationWord("explain that", english), Is.False);
        Assert.That(VoiceEndpointPolicy.HasTrailingContinuationWord("press play", english), Is.False);
        Assert.That(VoiceEndpointPolicy.HasTrailingContinuationWord("open youtube and", english), Is.True);
        Assert.That(VoiceEndpointPolicy.HasTrailingContinuationWord("find the best", english), Is.True);
    }

    [Test]
    public void LocalePacks_ActivateForPreferredLanguagesOnly()
    {
        var english = new VoiceLexicon.Resolved(VoiceLexicon.BuiltIn, ["en-US"]);
        Assert.That(english.ActiveLanguages, Is.Empty);
        Assert.That(english.StopWords.Contains("stop"), Is.True);
        Assert.That(english.StopWords.Contains("detente"), Is.False);

        var spanish = new VoiceLexicon.Resolved(VoiceLexicon.BuiltIn, ["es-MX", "en-US"]);
        Assert.That(spanish.ActiveLanguages, Is.EqualTo(new[] { "es" }));
        Assert.That(spanish.StopWords.Contains("stop"), Is.True, "English stays active alongside the locale pack.");
        Assert.That(spanish.StopWords.Contains("detente"), Is.True);
        Assert.That(spanish.ConfirmWords.Contains("confirmar"), Is.True);
        Assert.That(spanish.DenyWords.Contains("cancelar"), Is.True);

        var multi = new VoiceLexicon.Resolved(VoiceLexicon.BuiltIn, ["de-DE", "fr-FR", "xx-ZZ"]);
        Assert.That(multi.ActiveLanguages, Is.EqualTo(new[] { "de", "fr" }));
        Assert.That(multi.StopWords.Contains("stopp"), Is.True);
        Assert.That(multi.StopWords.Contains("arr\u00eate"), Is.True);

        foreach (var (code, pack) in VoiceLexicon.BuiltIn.Locales)
        {
            Assert.That(pack.Stop, Is.Not.Empty, $"{code} needs stop words.");
            Assert.That(pack.Confirm, Is.Not.Empty, $"{code} needs confirm words.");
            Assert.That(pack.Deny, Is.Not.Empty, $"{code} needs deny words.");
            Assert.That(pack.Stop.All(w => !w.Contains(' ')), Is.True, $"{code} stop words must be single words.");
        }
    }

    [Test]
    public void LocalizedControlWords_DriveStopAndConfirm()
    {
        try
        {
            VoiceLexicon.OverrideActiveForTesting(new VoiceLexicon.Resolved(VoiceLexicon.BuiltIn, ["fr-FR"]));

            Assert.That(VoiceTurnPolicy.IsExplicitStopIntent("arr\u00eate", "benson"), Is.True);
            Assert.That(VoiceTurnPolicy.IsExplicitStopIntent("stop", "benson"), Is.True);
            Assert.That(
                VoiceIntentClassifier.Classify("vas-y", VoiceIntentClassifier.Context.Confirming, "benson").Intent,
                Is.EqualTo(VoiceIntentClassifier.Intent.Confirm));
            Assert.That(
                VoiceIntentClassifier.Classify("annule", VoiceIntentClassifier.Context.Confirming, "benson").Intent,
                Is.EqualTo(VoiceIntentClassifier.Intent.Deny));

            VoiceLexicon.OverrideActiveForTesting(new VoiceLexicon.Resolved(VoiceLexicon.BuiltIn, ["en-US"]));
            Assert.That(VoiceTurnPolicy.IsExplicitStopIntent("arr\u00eate", "benson"), Is.False, "Inactive packs must not match.");
            Assert.That(
                VoiceIntentClassifier.Classify("vas-y", VoiceIntentClassifier.Context.Confirming, "benson").Intent,
                Is.EqualTo(VoiceIntentClassifier.Intent.None));
        }
        finally
        {
            VoiceLexicon.OverrideActiveForTesting(null);
        }
    }

    [Test]
    public void WakeConstants_MatchEarlybirdEngine()
    {
        Assert.That(
            (float)VoiceLexicon.BuiltIn.Wake.DormantLogitBias,
            Is.EqualTo(EarlybirdStream.DormantWakeLogitBias).Within(0.0001f));
        Assert.That(VoiceLexicon.BuiltIn.Wake.DefaultWakeWord, Is.EqualTo("benson"));
        Assert.That(VoiceLexicon.BuiltIn.Wake.SelectablePhrases, Does.Contain("hey benson"));
    }
}
