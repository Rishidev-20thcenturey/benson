using Benson.Core.Abstractions;
using Benson.Core.Audio;
using Benson.Core.Models;
using Benson.Core.Security;
using Benson.Core.State;
using NUnit.Framework;

namespace Benson.Tests;

/// <summary>
/// Pure turn-taking decisions and controller wiring: dormant wake direct address, endpointing,
/// short answers (including URL query-string hardening), local addressee filter, streaming sentence
/// chunking, input-device resolution, power policy, and <see cref="WakeAndSttController"/> integration.
/// </summary>
[TestFixture]
public sealed class VoiceTurnPolicyTests
{
    private readonly VoiceLexicon.Resolved _english = new(VoiceLexicon.BuiltIn, ["en-US"]);

    [Test]
    public void DormantWake_IgnoresNounMentions()
    {
        string[] mentions =
        [
            "the Benson team",
            "the Benson",
            "I told Benson yesterday",
            "this is Benson",
            "a guy called Benson",
            "Detective Benson, open up",
            "Captain Benson said so",
            "we should ask Benson about that later",
            "my friend Benson"
        ];

        foreach (var text in mentions)
        {
            Assert.That(
                VoiceTurnPolicy.ClassifyDormantWake(text, "benson", _english),
                Is.EqualTo(DormantWakeDecision.None),
                $"\"{text}\" is a mention, not a direct address.");
        }
    }

    [Test]
    public void DormantWake_AcceptsDirectAddress()
    {
        (string Text, string Command)[] cases =
        [
            ("Benson", ""),
            ("Benson open YouTube", "open YouTube"),
            ("Benson, what time is it", "what time is it"),
            ("hey Benson, scroll down", "scroll down"),
            ("okay Benson open my mail", "open my mail"),
            ("um Benson", ""),
            ("Thanks. Benson, close the tab", "close the tab"),
            ("see you at five Benson open YouTube", "open YouTube"),
            ("alright so Benson could you pause that", "could you pause that")
        ];

        foreach (var (text, command) in cases)
        {
            Assert.That(
                VoiceTurnPolicy.ClassifyDormantWake(text, "benson", _english),
                Is.EqualTo(DormantWakeDecision.Direct(command)),
                $"\"{text}\"");
        }
    }

    [Test]
    public void AmbiguousBareWake_IsDeferredNotFired()
    {
        // "hey" misheard as "a": wake only if nothing follows.
        Assert.That(
            VoiceTurnPolicy.ClassifyDormantWake("a Benson", "benson", _english),
            Is.EqualTo(DormantWakeDecision.AmbiguousBare));

        // Once more words arrive, it resolves either to mention or direct command.
        Assert.That(
            VoiceTurnPolicy.ClassifyDormantWake("a Benson burner", "benson", _english),
            Is.EqualTo(DormantWakeDecision.None));
        Assert.That(
            VoiceTurnPolicy.ClassifyDormantWake("a Benson open Safari", "benson", _english),
            Is.EqualTo(DormantWakeDecision.Direct("open Safari")));

        // One stray word before a bare wake is deferred; a title never is.
        Assert.That(
            VoiceTurnPolicy.ClassifyDormantWake("it Benson", "benson", _english),
            Is.EqualTo(DormantWakeDecision.AmbiguousBare));
        Assert.That(
            VoiceTurnPolicy.ClassifyDormantWake("Detective Benson", "benson", _english),
            Is.EqualTo(DormantWakeDecision.None));
    }

    [Test]
    public void HeyBensonWakePhrase_MatchesVariantsAndStripsCleanly()
    {
        Assert.That(
            VoiceTurnPolicy.ClassifyDormantWake("hey Benson open Notes", "hey benson", _english),
            Is.EqualTo(DormantWakeDecision.Direct("open Notes")));
        Assert.That(
            VoiceTurnPolicy.ClassifyDormantWake("Hay Bensen, open Notes", "hey benson", _english),
            Is.EqualTo(DormantWakeDecision.Direct("open Notes")),
            "Common spellings of both words still match.");

        // With the two-word phrase selected, the bare name no longer wakes.
        Assert.That(
            VoiceTurnPolicy.ClassifyDormantWake("Benson open Notes", "hey benson", _english),
            Is.EqualTo(DormantWakeDecision.None));
        Assert.That(
            VoiceTurnPolicy.ClassifyDormantWake("I said hey to Benson", "hey benson", _english),
            Is.EqualTo(DormantWakeDecision.None));

        // Leading wake phrase strips cleanly for stop and sleep parsing.
        Assert.That(
            VoiceTurnPolicy.StripLeadingWakeWord("hey benson stop", "hey benson", _english),
            Is.EqualTo("stop"));
        Assert.That(VoiceTurnPolicy.IsExplicitStopIntent("hey benson stop", "hey benson", _english), Is.True);
        Assert.That(VoiceTurnPolicy.IsDirectSleepCommand("hey benson go to sleep", "hey benson", _english), Is.True);

        // Recognizer is biased toward the name only, not the greeting.
        Assert.That(VoiceTurnPolicy.WakeBiasPhrase("hey benson", _english), Is.EqualTo("benson"));
        Assert.That(VoiceTurnPolicy.WakeBiasPhrase("Benson", _english), Is.EqualTo("Benson"));
    }

    [Test]
    public void ExistingWakeExtraction_PreservesDirectAndLegacyBehavior()
    {
        Assert.That(
            VoiceTurnPolicy.ExtractAfterWakeWord("Benson, open X", "benson", requireDirectAddress: false, lexicon: _english),
            Is.EqualTo("open X"));
        Assert.That(
            VoiceTurnPolicy.ExtractAfterWakeWord("the Benson team", "benson", requireDirectAddress: true, lexicon: _english),
            Is.Null);
        Assert.That(
            VoiceTurnPolicy.ExtractAfterWakeWord("the Benson team", "benson", requireDirectAddress: false, lexicon: _english),
            Is.Not.Null);
    }

    [Test]
    public void DeicticCommands_NoLongerWaitTwoSeconds()
    {
        var earlybird = new VoiceEndpointPolicy.Context(UsingEarlybird: true);
        Assert.That(VoiceEndpointPolicy.TargetSilenceMs("what is this", earlybird, _english), Is.EqualTo(540));
        Assert.That(VoiceEndpointPolicy.TargetSilenceMs("can you explain that", earlybird, _english), Is.EqualTo(460));
        Assert.That(VoiceEndpointPolicy.TargetSilenceMs("summarize this", earlybird, _english), Is.LessThan(1000));

        // Real mid-thought endings still get the long wait.
        Assert.That(VoiceEndpointPolicy.TargetSilenceMs("send a message to", earlybird, _english), Is.EqualTo(2200));

        // Fallback timers follow the same lexicon continuation list.
        Assert.That(VoiceEndpointPolicy.FallbackSilenceMs("what is this", _english), Is.EqualTo(1100));
        Assert.That(VoiceEndpointPolicy.FallbackSilenceMs("open youtube and", _english), Is.EqualTo(2500));
        Assert.That(VoiceEndpointPolicy.FallbackSilenceMs("open the quarterly report now", _english), Is.EqualTo(850));
    }

    [Test]
    public void CompleteInstantCommands_CommitFast()
    {
        string[] instant =
        [
            "open YouTube", "Open Slack.", "new tab", "next tab", "go to GitHub",
            "switch to Safari", "please open youtube", "volume up", "pause video"
        ];
        foreach (var text in instant)
        {
            Assert.That(VoiceEndpointPolicy.IsCompleteInstantCommand(text, _english), Is.True, text);
        }

        // Destructive, unknown, or unfinished commands never take the fast path.
        string[] notInstant =
        [
            "close Slack", "quit Safari", "delete that", "open", "open the",
            "open reports", "undo", "go back", "copy", "if I say open youtube"
        ];
        foreach (var text in notInstant)
        {
            Assert.That(VoiceEndpointPolicy.IsCompleteInstantCommand(text, _english), Is.False, text);
        }

        var earlybird = new VoiceEndpointPolicy.Context(UsingEarlybird: true);
        Assert.That(VoiceEndpointPolicy.TargetSilenceMs("open YouTube", earlybird, _english), Is.EqualTo(300));
        Assert.That(VoiceEndpointPolicy.TargetSilenceMs("close Slack", earlybird, _english), Is.EqualTo(700));

        // Steering, live scroll, and dictation keep their own timings.
        Assert.That(
            VoiceEndpointPolicy.TargetSilenceMs("open YouTube", new VoiceEndpointPolicy.Context(UsingEarlybird: true, IsSteering: true), _english),
            Is.EqualTo(620));
        Assert.That(
            VoiceEndpointPolicy.TargetSilenceMs("scroll down", new VoiceEndpointPolicy.Context(UsingEarlybird: true, IsPureLiveScroll: true), _english),
            Is.EqualTo(240));
        Assert.That(
            VoiceEndpointPolicy.TargetSilenceMs("type hello there", new VoiceEndpointPolicy.Context(UsingEarlybird: false, IsLiveDictating: true), _english),
            Is.EqualTo(720));
    }

    [Test]
    public void ShortAnswers_PassOnlyWhileQuestionIsShowing()
    {
        string[] answers = ["yes", "no", "okay", "ok", "yeah", "nope", "sure", "the second one", "yes please"];
        foreach (var answer in answers)
        {
            Assert.That(ShortAnswerWindow.IsShortAnswer(answer, _english), Is.True, answer);
            Assert.That(
                VoiceTurnPolicy.IsTrivialOpenSessionNoise(answer, "benson", allowShortAnswers: true, lexicon: _english),
                Is.False,
                $"{answer} answers a question.");
        }

        foreach (var noise in new[] { "yes", "no", "okay", "um", "uh" })
        {
            Assert.That(
                VoiceTurnPolicy.IsTrivialOpenSessionNoise(noise, "benson", allowShortAnswers: false, lexicon: _english),
                Is.True,
                noise);
        }

        // Fillers stay noise even while a question is showing.
        Assert.That(
            VoiceTurnPolicy.IsTrivialOpenSessionNoise("um", "benson", allowShortAnswers: true, lexicon: _english),
            Is.True);
        Assert.That(ShortAnswerWindow.IsShortAnswer("um", _english), Is.False);
        Assert.That(ShortAnswerWindow.IsShortAnswer("yes I think we should leave now", _english), Is.False);
    }

    [Test]
    public void ShortAnswerWindow_OpensExpiresAndIgnoresUrlQueryStrings()
    {
        try
        {
            ShortAnswerWindow.Close();
            Assert.That(ShortAnswerWindow.IsOpen(nowSeconds: 100), Is.False);

            // Real questions invite answers, including questions that end with a URL + '?'.
            Assert.That(ShortAnswerWindow.ReplyInvitesAnswer("Which one, the first or the second?"), Is.True);
            Assert.That(ShortAnswerWindow.ReplyInvitesAnswer("Should I open https://youtube.com/watch?v=123?"), Is.True);
            Assert.That(ShortAnswerWindow.ReplyInvitesAnswer("Do you want http://example.com/search?q=1&p=2?"), Is.True);

            // Non-questions and URLs with query strings must NOT false-trigger ReplyInvitesAnswer.
            Assert.That(ShortAnswerWindow.ReplyInvitesAnswer("Opened YouTube."), Is.False);
            Assert.That(ShortAnswerWindow.ReplyInvitesAnswer(string.Empty), Is.False);
            Assert.That(ShortAnswerWindow.ReplyInvitesAnswer(null), Is.False);
            Assert.That(
                ShortAnswerWindow.ReplyInvitesAnswer("Opened https://www.youtube.com/watch?v=123 for you."),
                Is.False,
                "URL ?v=123 query string must not trigger ShortAnswerWindow.");
            Assert.That(
                ShortAnswerWindow.ReplyInvitesAnswer("See http://example.com/search?q=benson&page=2"),
                Is.False,
                "Bare http URL query string must not trigger ShortAnswerWindow.");
            Assert.That(
                ShortAnswerWindow.ReplyInvitesAnswer("Link: [video](https://youtu.be/abc?t=42&v=123)."),
                Is.False,
                "Markdown link URL query string must not trigger ShortAnswerWindow.");
            Assert.That(
                ShortAnswerWindow.ReplyInvitesAnswer("Checked https://a.com/?x=1 and http://b.com/?y=2 now."),
                Is.False,
                "Multiple URL query strings must not trigger ShortAnswerWindow.");

            ShortAnswerWindow.Open(20, nowSeconds: 100);
            Assert.That(ShortAnswerWindow.IsOpen(nowSeconds: 110), Is.True);
            Assert.That(ShortAnswerWindow.IsOpen(nowSeconds: 121), Is.False);

            ShortAnswerWindow.Open(20, nowSeconds: 100);
            ShortAnswerWindow.Close();
            Assert.That(ShortAnswerWindow.IsOpen(nowSeconds: 101), Is.False);
        }
        finally
        {
            ShortAnswerWindow.Close();
        }
    }

    [Test]
    public void AddresseeCheck_IsConservative()
    {
        string[] addressed =
        [
            "open my calendar", "scroll down", "can you summarize this page", "please close that tab",
            "what is this", "okay so open mail", "yeah so can you open that", "new tab", "what time is it"
        ];
        foreach (var text in addressed)
        {
            Assert.That(OpenMicAddressee.Assess(text, _english), Is.EqualTo(OpenMicAddressee.Verdict.Addressed), text);
        }

        string[] chatter =
        [
            "I think we should leave around six", "did you see the game last night", "she said it moved to Friday",
            "we're going to be late again", "you know what I mean", "he was really annoyed about it",
            "thanks", "how are you doing today", "good morning"
        ];
        foreach (var text in chatter)
        {
            Assert.That(OpenMicAddressee.Assess(text, _english), Is.EqualTo(OpenMicAddressee.Verdict.SideChatter), text);
        }

        // Anything in between stays unclear and is still handed to the agent when idle.
        string[] unclear =
        [
            "the blue one", "no the other one", "how do I export this as a PDF",
            "weather tomorrow", "I want to open the report"
        ];
        foreach (var text in unclear)
        {
            Assert.That(OpenMicAddressee.Assess(text, _english), Is.Not.EqualTo(OpenMicAddressee.Verdict.SideChatter), text);
        }
    }

    [Test]
    public void OpenMicCommandFilter_AndSteeringGate()
    {
        Assert.That(
            VoiceTurnPolicy.ShouldDropOpenMicCommand("I think we should leave", filterEnabled: true, answerWindowOpen: false, lexicon: _english),
            Is.True);
        Assert.That(
            VoiceTurnPolicy.ShouldDropOpenMicCommand("I think we should leave", filterEnabled: false, answerWindowOpen: false, lexicon: _english),
            Is.False);
        Assert.That(
            VoiceTurnPolicy.ShouldDropOpenMicCommand("open mail", filterEnabled: true, answerWindowOpen: false, lexicon: _english),
            Is.False);

        // A short answer is never filtered while a question is showing.
        Assert.That(
            VoiceTurnPolicy.ShouldDropOpenMicCommand("yes", filterEnabled: true, answerWindowOpen: true, lexicon: _english),
            Is.False);
        Assert.That(
            VoiceTurnPolicy.ShouldDropOpenMicCommand("no thanks", filterEnabled: true, answerWindowOpen: true, lexicon: _english),
            Is.False);

        // Steering halts a running job, so it needs a command or a clear correction.
        Assert.That(OpenMicAddressee.AllowsSteering("use Safari instead", _english), Is.True);
        Assert.That(OpenMicAddressee.AllowsSteering("no the other one", _english), Is.True);
        Assert.That(OpenMicAddressee.AllowsSteering("wait", _english), Is.True);
        Assert.That(OpenMicAddressee.AllowsSteering("actually no, click on that video in the top left", _english), Is.True);
        Assert.That(OpenMicAddressee.AllowsSteering("About actually click on that okay, no more thinking tonight video.", _english), Is.True);
        Assert.That(OpenMicAddressee.Assess("No, I meant X quick.", _english), Is.EqualTo(OpenMicAddressee.Verdict.Addressed));
        Assert.That(OpenMicAddressee.AllowsSteering("I think the pizza is here", _english), Is.False);
        Assert.That(OpenMicAddressee.AllowsSteering("the weather looks nice today outside", _english), Is.False);
        Assert.That(OpenMicAddressee.AllowsSteering("did you feed the dog", _english), Is.False);

        // Open-mic visual Listening orb promotes immediately for clear commands, never for side talk.
        Assert.That(OpenMicAddressee.ShouldShowListeningOrb("Click play", shortAnswerWindowOpen: false, lexicon: _english), Is.True);
        Assert.That(OpenMicAddressee.ShouldShowListeningOrb("Great. Can you take me to X?", shortAnswerWindowOpen: false, lexicon: _english), Is.True);
        Assert.That(OpenMicAddressee.ShouldShowListeningOrb("Close that other tab", shortAnswerWindowOpen: false, lexicon: _english), Is.True);
        Assert.That(OpenMicAddressee.ShouldShowListeningOrb("Right click that", shortAnswerWindowOpen: false, lexicon: _english), Is.True);
        Assert.That(OpenMicAddressee.ShouldShowListeningOrb("yes", shortAnswerWindowOpen: true, lexicon: _english), Is.True);
        Assert.That(OpenMicAddressee.ShouldShowListeningOrb("Click", shortAnswerWindowOpen: false, lexicon: _english), Is.False);
        Assert.That(OpenMicAddressee.ShouldShowListeningOrb("Right, so today we are", shortAnswerWindowOpen: false, lexicon: _english), Is.False);
        Assert.That(OpenMicAddressee.ShouldShowListeningOrb("I think we should leave", shortAnswerWindowOpen: false, lexicon: _english), Is.False);
        Assert.That(OpenMicAddressee.ShouldShowListeningOrb("yes", shortAnswerWindowOpen: false, lexicon: _english), Is.False);
    }

    [Test]
    public void SentenceChunker_StreamsCompleteSentencesOnly_AndBoundsSpeakableReplies()
    {
        var chunker = new StreamingSentenceChunker();
        Assert.That(
            chunker.Feed("The total is 3."),
            Is.Empty,
            "A terminator at the very end may still continue (3.5).");
        Assert.That(
            chunker.Feed("The total is 3.5 dollars. It"),
            Is.EqualTo(new[] { "The total is 3.5 dollars." }));
        Assert.That(
            chunker.Feed("The total is 3.5 dollars. It was charged on Friday! Anything"),
            Is.EqualTo(new[] { "It was charged on Friday!" }));
        Assert.That(
            chunker.Finish("The total is 3.5 dollars. It was charged on Friday! Anything else?"),
            Is.EqualTo(new[] { "Anything else?" }));

        // Very short sentences are merged into the next one rather than spoken alone.
        var shortChunker = new StreamingSentenceChunker();
        Assert.That(shortChunker.Feed("OK. "), Is.Empty);
        Assert.That(
            shortChunker.Feed("OK. Opening the report now. "),
            Is.EqualTo(new[] { "OK. Opening the report now." }));

        // A reply that never streamed is spoken whole.
        var whole = new StreamingSentenceChunker();
        Assert.That(whole.Finish("Done."), Is.EqualTo(new[] { "Done." }));

        // If the final text no longer starts with what was spoken, nothing is repeated.
        var rewritten = new StreamingSentenceChunker();
        Assert.That(rewritten.Feed("First sentence here. Second"), Is.EqualTo(new[] { "First sentence here." }));
        Assert.That(rewritten.Finish("Completely different final text."), Is.Empty);

        Assert.That(
            StreamingSentenceChunker.SplitSentences("One is here. Two is here.\nThree is here"),
            Is.EqualTo(new[] { "One is here.", "Two is here.", "Three is here" }));

        var cleaned = StreamingSentenceChunker.SpeakableSentences(
            "**Done.** I opened the report at https://example.com/x for you. Anything else?");
        Assert.That(cleaned.Count, Is.EqualTo(2));
        Assert.That(string.Join(' ', cleaned), Does.Not.Contain("http"));
        Assert.That(string.Join(' ', cleaned), Does.Not.Contain("*"));

        var longReply = string.Join(' ', Enumerable.Repeat("This sentence is exactly forty characters.", 40));
        var bounded = StreamingSentenceChunker.SpeakableSentences(longReply);
        int totalChars = bounded.Sum(s => s.Length);
        Assert.That(totalChars, Is.GreaterThan(360));
        Assert.That(totalChars, Is.LessThan(StreamingSentenceChunker.MaxSpokenCharsPerReply + 60));
        Assert.That(bounded.All(s => s.EndsWith('.')), Is.True, "The budget stops at a sentence boundary.");
        Assert.That(StreamingSentenceChunker.SpeakableSentences("   "), Is.Empty);
    }

    [Test]
    public void InputDeviceResolution_FollowsPreferencesAndBluetoothRule()
    {
        var builtIn = new AudioInputDeviceInfo("BuiltInMic", "Internal Microphone Array", IsDefault: false, IsBluetooth: false, IsBuiltIn: true);
        var airpods = new AudioInputDeviceInfo("AirPods-In", "AirPods Pro Hands-Free", IsDefault: true, IsBluetooth: true, IsBuiltIn: false);
        var usb = new AudioInputDeviceInfo("USB-Mic", "Studio USB Mic", IsDefault: false, IsBluetooth: false, IsBuiltIn: false);
        AudioInputDeviceInfo[] all = [builtIn, airpods, usb];

        // Nothing configured: follow system default.
        Assert.That(
            AudioInputDeviceResolver.Resolve(all, null, preferBuiltInOverBluetooth: false, outputIsBluetooth: true, defaultInputDeviceId: "AirPods-In"),
            Is.Null);

        // Explicit picked device wins.
        Assert.That(
            AudioInputDeviceResolver.Resolve(all, "USB-Mic", preferBuiltInOverBluetooth: true, outputIsBluetooth: true, defaultInputDeviceId: "AirPods-In"),
            Is.EqualTo(usb));

        // Bluetooth output or input with preference enabled: built-in microphone.
        Assert.That(
            AudioInputDeviceResolver.Resolve(all, "", preferBuiltInOverBluetooth: true, outputIsBluetooth: true, defaultInputDeviceId: "BuiltInMic"),
            Is.EqualTo(builtIn));
        Assert.That(
            AudioInputDeviceResolver.Resolve(all, "", preferBuiltInOverBluetooth: true, outputIsBluetooth: false, defaultInputDeviceId: "AirPods-In"),
            Is.EqualTo(builtIn));

        // No Bluetooth involved: follow system default.
        Assert.That(
            AudioInputDeviceResolver.Resolve(all, "", preferBuiltInOverBluetooth: true, outputIsBluetooth: false, defaultInputDeviceId: "USB-Mic"),
            Is.Null);

        // Unplugged picked device or missing built-in mic falls back cleanly instead of failing.
        Assert.That(
            AudioInputDeviceResolver.Resolve([builtIn], "USB-Mic", preferBuiltInOverBluetooth: false, outputIsBluetooth: false, defaultInputDeviceId: "BuiltInMic"),
            Is.Null);
        Assert.That(
            AudioInputDeviceResolver.Resolve([airpods], "", preferBuiltInOverBluetooth: true, outputIsBluetooth: true, defaultInputDeviceId: "AirPods-In"),
            Is.Null);
    }

    [Test]
    public void PowerPolicy_EasesOffUnderConstraint()
    {
        var normal = new VoicePowerPolicy(LowPowerMode: false, ThermalPressure: false);
        Assert.That(normal.IsConstrained, Is.False);
        Assert.That(normal.ParakeetLingerSeconds, Is.EqualTo(VoicePowerPolicy.DefaultParakeetLingerSeconds));
        Assert.That(normal.OpenSessionIdleSeconds(60), Is.EqualTo(60));
        Assert.That(normal.WakeIntervalMs(250), Is.EqualTo(250));
        Assert.That(normal.Summary, Is.EqualTo("normal"));

        var lowPower = new VoicePowerPolicy(LowPowerMode: true, ThermalPressure: false);
        Assert.That(lowPower.IsConstrained, Is.True);
        Assert.That(lowPower.ParakeetLingerSeconds, Is.EqualTo(0.0));
        Assert.That(lowPower.OpenSessionIdleSeconds(60), Is.EqualTo(30));
        Assert.That(lowPower.OpenSessionIdleSeconds(30), Is.EqualTo(20));
        Assert.That(lowPower.WakeIntervalMs(250), Is.EqualTo(500));
        Assert.That(lowPower.Summary, Does.Contain("Low Power Mode"));

        var hot = new VoicePowerPolicy(LowPowerMode: false, ThermalPressure: true);
        Assert.That(hot.IsConstrained, Is.True);
        Assert.That(hot.Summary, Does.Contain("thermal"));

        // Windows SYSTEM_POWER_STATUS classification
        Assert.That(VoicePowerPolicy.FromPowerStatus(acLineStatus: 1, batteryFlag: 1, batteryLifePercent: 95, systemStatusFlag: 0).IsConstrained, Is.False);
        Assert.That(VoicePowerPolicy.FromPowerStatus(acLineStatus: 1, batteryFlag: 128, batteryLifePercent: 255, systemStatusFlag: 0).IsConstrained, Is.False);
        Assert.That(VoicePowerPolicy.FromPowerStatus(acLineStatus: 0, batteryFlag: 1, batteryLifePercent: 60, systemStatusFlag: 1).LowPowerMode, Is.True);
        Assert.That(VoicePowerPolicy.FromPowerStatus(acLineStatus: 0, batteryFlag: 2, batteryLifePercent: 18, systemStatusFlag: 0).LowPowerMode, Is.True);

        try
        {
            VoicePowerPolicy.OverrideCurrentForTesting(lowPower);
            Assert.That(VoicePowerPolicy.Current, Is.EqualTo(lowPower));
        }
        finally
        {
            VoicePowerPolicy.OverrideCurrentForTesting(null);
        }
    }

    [Test]
    public void WakeAndSttController_AppliesTurnPolicyAddresseeFilterShortAnswerDeviceSwitchAndMicFailure()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"benson-voice-ctrl-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var settingsPath = Path.Combine(tempDir, "settings.json");
        var logPath = Path.Combine(tempDir, "events.log");

        var state = new AppState(new InMemorySecretStore(), earlybirdAvailable: false, settingsPath: settingsPath, eventsLogPath: logPath)
        {
            SttMode = STTProviderMode.WindowsLocal,
            WakeWord = "benson",
            EnableChimes = false,
            UseSileroVad = false
        };

        var capture = new FakeAudioCaptureService();
        using var earlybird = new EarlybirdLocalStt();
        using var parakeet = new FakeParakeetStt();
        using var silero = new FakeSileroVad();
        using var winSpeech = new FakeWindowsSpeechEngine();
        using var cues = new FakeSoundCuePlayer();
        using var controller = new WakeAndSttController(
            state,
            new InMemorySecretStore(),
            capture,
            earlybird,
            parakeet,
            silero,
            winSpeech,
            cues,
            hasRunningTask: () => false);

        var committed = new List<(string Command, bool FromOpen)>();
        var micFailures = new List<string>();
        int wakeCount = 0;
        int micClears = 0;

        controller.WakeDetected += () => wakeCount++;
        controller.CommandCommitted += (cmd, open) => committed.Add((cmd, open));
        controller.MicFailureReported += msg => micFailures.Add(msg);
        controller.MicFailureCleared += () => micClears++;

        try
        {
            ShortAnswerWindow.Close();

            // 1. Capture startup failure fires MicFailureReported once with clear user-facing copy.
            capture.ThrowOnStart = true;
            Assert.Throws<InvalidOperationException>(() => controller.Start());
            Assert.That(micFailures.Count, Is.EqualTo(1));
            Assert.That(micFailures[0], Does.Contain("Benson can't hear you."));
            Assert.That(micFailures[0], Does.Not.Contain("\u2014"));
            Assert.That(micFailures[0], Does.Not.Contain("\u2013"));
            Assert.That(controller.LastMicFailureDetail, Is.Not.Null);

            // 2. RetryMicrophone recovers cleanly and fires MicFailureCleared.
            capture.ThrowOnStart = false;
            controller.RetryMicrophone();
            Assert.That(capture.IsRunning, Is.True);
            Assert.That(micClears, Is.EqualTo(1));
            Assert.That(controller.LastMicFailureDetail, Is.Null);

            // 3. ConfigureInputDevice forwards device selection cleanly.
            controller.ConfigureInputDevice("usb-mic-1", preferBuiltInMicOverBluetooth: false);
            Assert.That(capture.SelectedDeviceId, Is.EqualTo("usb-mic-1"));
            Assert.That(capture.PreferBuiltInMicOverBluetooth, Is.False);

            // 4. Dormant noun mention never wakes or commits.
            state.IsSessionAwake = false;
            controller.HandleTranscriptForTest("the Benson team shipped it", isFinal: true);
            Assert.That(wakeCount, Is.EqualTo(0));
            Assert.That(committed, Is.Empty);

            // 5. Dormant direct address wakes and commits the command.
            controller.HandleTranscriptForTest("Benson, open YouTube", isFinal: true);
            Assert.That(wakeCount, Is.EqualTo(1));
            Assert.That(state.IsSessionAwake, Is.True);
            Assert.That(committed.Count, Is.EqualTo(1));
            Assert.That(committed[0], Is.EqualTo(("open YouTube", false)));

            // 6. Open-session side conversation is dropped by the local addressee filter and keeps Sleeping phase.
            state.Phase = JarvisPhase.Sleeping;
            controller.HandleTranscriptForTest("Right, so today we are", isFinal: false);
            Assert.That(state.Phase, Is.EqualTo(JarvisPhase.Sleeping));
            controller.HandleTranscriptForTest("I think we should leave around six", isFinal: true);
            Assert.That(committed.Count, Is.EqualTo(1));
            Assert.That(state.Phase, Is.EqualTo(JarvisPhase.Sleeping));

            // 6b. Open-session addressed partial promotes immediately to Listening phase.
            controller.HandleTranscriptForTest("Click play", isFinal: false);
            Assert.That(state.Phase, Is.EqualTo(JarvisPhase.Listening));
            controller.HandleTranscriptForTest("Click play", isFinal: true);
            Assert.That(committed.Count, Is.EqualTo(2));
            Assert.That(committed[1], Is.EqualTo(("Click play", true)));
            state.Phase = JarvisPhase.Sleeping;

            // 7. URL-only reply does NOT open ShortAnswerWindow; "yes" stays noise.
            controller.NotifyReplyShown("Opened https://youtube.com/watch?v=123.");
            Assert.That(ShortAnswerWindow.IsOpenNow, Is.False);
            controller.HandleTranscriptForTest("yes", isFinal: true);
            Assert.That(committed.Count, Is.EqualTo(2));

            // 8. Real question opens ShortAnswerWindow and admits "yes" as an open-session answer.
            controller.NotifyReplyShown("Should I send that email?");
            Assert.That(ShortAnswerWindow.IsOpenNow, Is.True);
            controller.HandleTranscriptForTest("yes", isFinal: true);
            Assert.That(committed.Count, Is.EqualTo(3));
            Assert.That(committed[2], Is.EqualTo(("yes", true)));
            Assert.That(ShortAnswerWindow.IsOpenNow, Is.False, "Committing an answer closes ShortAnswerWindow.");
        }
        finally
        {
            ShortAnswerWindow.Close();
            controller.Stop();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class FakeAudioCaptureService : IAudioCaptureService
    {
        public event Action<float[], short[]>? AudioFrameCaptured16k { add { } remove { } }
        public bool IsRunning { get; private set; }
        public bool IsVoiceProcessingEnabled { get; private set; }
        public string? SelectedDeviceId { get; private set; }
        public bool PreferBuiltInMicOverBluetooth { get; private set; } = true;
        public bool ThrowOnStart { get; set; }

        public void Start()
        {
            if (ThrowOnStart) throw new InvalidOperationException("No input device available");
            IsRunning = true;
        }

        public void Stop() => IsRunning = false;

        public bool SetVoiceProcessingEnabled(bool enabled)
        {
            IsVoiceProcessingEnabled = enabled;
            return false;
        }

        public void ConfigureInputDevice(string? selectedDeviceId, bool preferBuiltInMicOverBluetooth)
        {
            SelectedDeviceId = selectedDeviceId;
            PreferBuiltInMicOverBluetooth = preferBuiltInMicOverBluetooth;
        }

        public void Dispose() => Stop();
    }

    private sealed class FakeParakeetStt : IParakeetStt
    {
        public bool IsModelDownloaded => false;
        public bool IsLoadedInRam => false;
        public Task<bool> WarmLoadIfInstalledAsync(CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> DownloadModelAsync(IProgress<string>? status = null, CancellationToken ct = default) => Task.FromResult(false);
        public Task UnloadFromMemoryAsync() => Task.CompletedTask;
        public void RemoveDownloadedModel() { }
        public Task<string> TranscribePcm16Async(short[] pcm16k, string wakeWord = "benson", CancellationToken ct = default) => Task.FromResult(string.Empty);
        public void Dispose() { }
    }

    private sealed class FakeSileroVad : ISileroVad
    {
        public bool IsModelCachedOnDisk => false;
        public bool IsReadyForAudioTap => false;
        public VadSnapshot LatestSnapshot => new(false, false, 0f, 0.0);
        public void SetEnabled(bool enabled) { }
        public void WarmLoadIfCached() { }
        public Task<bool> DownloadAndLoadAsync(IProgress<string>? status = null, CancellationToken ct = default) => Task.FromResult(false);
        public void PushAudioFloat16k(ReadOnlySpan<float> samples) { }
        public void Reset() { }
        public void Dispose() { }
    }

    private sealed class FakeWindowsSpeechEngine : IWindowsSpeechEngine
    {
        public event Action<string, bool>? TranscriptReceived { add { } remove { } }
        public bool IsActive { get; private set; }
        public void Start() => IsActive = true;
        public void Stop() => IsActive = false;
        public void FeedAudio16k(ReadOnlySpan<short> pcm16k) { }
        public void ResetBuffer() { }
        public void Flush() { }
        public void Dispose() => Stop();
    }

    private sealed class FakeSoundCuePlayer : ISoundCuePlayer
    {
        public void Play(SoundCue cue) { }
        public void Dispose() { }
    }
}
