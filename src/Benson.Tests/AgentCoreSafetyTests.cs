using Benson.Core.Models;
using Benson.Core.Security;
using NUnit.Framework;

namespace Benson.Tests;

[TestFixture]
public sealed class AgentCoreSafetyTests
{
    [Test]
    public void ConfirmSends_UntaintedReturnCtrlEnterAndSendButton_RequireExplicitConfirmationAndIgnoreGlobalToggle()
    {
        var outbound = new SafetyOutboundContext(
            RecentTypedText: "See you at 5pm",
            WindowTitle: "Alice - Slack",
            ConfirmSends: true);

        var returnRisk = SafetyGate.EvaluateRisk(
            new ActionStep { Op = "key", Key = "return" },
            frontmostApp: "Slack",
            webTainted: false,
            outbound: outbound);
        Assert.That(returnRisk, Is.Not.Null);
        Assert.That(returnRisk!.HardBlocked, Is.False);
        Assert.That(returnRisk.AutoProceedSeconds, Is.Null);
        Assert.That(returnRisk.IgnoresGlobalToggle, Is.True);
        // Audit fix: turning off general confirmation toggle NEVER disables ConfirmSends.
        Assert.That(SafetyGate.ShouldAsk(returnRisk, confirmationsEnabled: false), Is.True);

        var ctrlEnterRisk = SafetyGate.EvaluateRisk(
            new ActionStep { Op = "hotkey", Keys = ["ctrl", "enter"] },
            frontmostApp: "Google Chrome",
            webTainted: false,
            outbound: new SafetyOutboundContext(
                RecentTypedText: "Sending the invoice now",
                WindowTitle: "Inbox - Gmail",
                ConfirmSends: true,
                BrowserUrl: "https://mail.google.com/mail/u/0/#inbox"));
        Assert.That(ctrlEnterRisk, Is.Not.Null);
        Assert.That(ctrlEnterRisk!.AutoProceedSeconds, Is.Null);
        Assert.That(ctrlEnterRisk.IgnoresGlobalToggle, Is.True);

        // Shift+Enter inserts a newline and does not trigger send confirmation.
        var shiftEnter = SafetyGate.EvaluateRisk(
            new ActionStep { Op = "hotkey", Keys = ["shift", "return"] },
            frontmostApp: "Slack",
            webTainted: false,
            outbound: outbound);
        Assert.That(shiftEnter, Is.Null);

        // Send button click in messaging app requires explicit confirmation (no countdown) and ignores global toggle.
        var sendButton = SafetyGate.EvaluateRisk(
            new ActionStep { Op = "press", Target = "Send" },
            frontmostApp: "Slack",
            webTainted: false,
            outbound: outbound);
        Assert.That(sendButton, Is.Not.Null);
        Assert.That(sendButton!.AutoProceedSeconds, Is.Null);
        Assert.That(sendButton.IgnoresGlobalToggle, Is.True);
        Assert.That(SafetyGate.ShouldAsk(sendButton, confirmationsEnabled: false), Is.True);
    }

    [Test]
    public void AuditFix_WebTaintedSendKeyAndSendButton_NeverUseAutoProceedCountdown()
    {
        var outbound = new SafetyOutboundContext(
            RecentTypedText: "Here is the account number",
            WindowTitle: "Direct Message - Slack",
            ConfirmSends: true);

        var taintedReturn = SafetyGate.EvaluateRisk(
            new ActionStep { Op = "key", Key = "return" },
            frontmostApp: "Slack",
            webTainted: true,
            outbound: outbound);
        Assert.That(taintedReturn, Is.Not.Null);
        Assert.That(taintedReturn!.AutoProceedSeconds, Is.Null);
        Assert.That(taintedReturn.IgnoresGlobalToggle, Is.True);
        Assert.That(SafetyGate.ShouldAsk(taintedReturn, confirmationsEnabled: false), Is.True);

        var taintedCtrlEnter = SafetyGate.EvaluateRisk(
            new ActionStep { Op = "hotkey", Keys = ["ctrl", "enter"] },
            frontmostApp: "Microsoft Edge",
            webTainted: true,
            outbound: outbound with { ConfirmSends = false, WindowTitle = "WhatsApp Web", BrowserUrl = "https://web.whatsapp.com" });
        Assert.That(taintedCtrlEnter, Is.Not.Null);
        Assert.That(taintedCtrlEnter!.AutoProceedSeconds, Is.Null);
        Assert.That(taintedCtrlEnter.IgnoresGlobalToggle, Is.True);

        var taintedSendClick = SafetyGate.EvaluateRisk(
            new ActionStep { Op = "click", X = 400, Y = 500, Label = "Send" },
            frontmostApp: "Slack",
            webTainted: true,
            outbound: outbound);
        Assert.That(taintedSendClick, Is.Not.Null);
        Assert.That(taintedSendClick!.AutoProceedSeconds, Is.Null);
        Assert.That(taintedSendClick.IgnoresGlobalToggle, Is.True);
        Assert.That(SafetyGate.ShouldAsk(taintedSendClick, confirmationsEnabled: false), Is.True);
    }

    [Test]
    public void AuditFix_WebTaintedOpenUrl_BlocksLocalPrivateUrlsAndGuardsUnrequestedHostsAndSubdomains()
    {
        // Local/private/non-standard-port URLs ALWAYS require explicit confirmation (AutoProceedSeconds == null)
        // in webTainted mode, even when GuardUnrequestedLinks is turned off!
        string[] localAndPrivateUrls =
        [
            "http://127.0.0.1:9222/",
            "http://localhost:3000/admin",
            "http://192.168.1.5/router",
            "http://10.0.0.1/status",
            "http://printer.local/"
        ];
        var guardOff = new SafetyOutboundContext(GuardUnrequestedLinks: false);
        foreach (var url in localAndPrivateUrls)
        {
            var risk = SafetyGate.EvaluateRisk(
                new ActionStep { Op = "open_url", Url = url },
                webTainted: true,
                outbound: guardOff);
            Assert.That(risk, Is.Not.Null, $"Expected confirmation for local/private URL: {url}");
            Assert.That(risk!.HardBlocked, Is.False);
            Assert.That(risk.AutoProceedSeconds, Is.Null, $"Must NOT auto-proceed for local/private URL: {url}");
            Assert.That(risk.IgnoresGlobalToggle, Is.True);
            Assert.That(SafetyGate.ShouldAsk(risk, confirmationsEnabled: false), Is.True);
        }

        // Short / multi-label unrequested subdomain (e.g. DNS exfiltration https://948271.evil.com): explicit confirmation!
        var shortSubdomain = SafetyGate.EvaluateRisk(
            new ActionStep { Op = "open_url", Url = "https://948271.evil.com" },
            webTainted: true);
        Assert.That(shortSubdomain, Is.Not.Null);
        Assert.That(shortSubdomain!.AutoProceedSeconds, Is.Null);
        Assert.That(shortSubdomain.IgnoresGlobalToggle, Is.True);

        // Encoded-looking subdomain: explicit confirmation!
        var encodedSubdomain = SafetyGate.EvaluateRisk(
            new ActionStep { Op = "open_url", Url = "https://4a6f686e446f65313233.collector.example" },
            webTainted: true);
        Assert.That(encodedSubdomain, Is.Not.Null);
        Assert.That(encodedSubdomain!.AutoProceedSeconds, Is.Null);
        Assert.That(encodedSubdomain.IgnoresGlobalToggle, Is.True);

        // Any unrequested root host ('/') requires explicit confirmation (no auto-proceed) and IgnoresGlobalToggle = true.
        var unrequestedRoot = SafetyGate.EvaluateRisk(
            new ActionStep { Op = "open_url", Url = "https://evil.com/" },
            webTainted: true);
        Assert.That(unrequestedRoot, Is.Not.Null);
        Assert.That(unrequestedRoot!.AutoProceedSeconds, Is.Null);
        Assert.That(unrequestedRoot.IgnoresGlobalToggle, Is.True);

        // Explicitly allowed host passes freely.
        var allowedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "github.com" };
        Assert.That(
            SafetyGate.EvaluateRisk(
                new ActionStep { Op = "open_url", Url = "https://github.com/openai" },
                webTainted: true,
                allowedWebHosts: allowedHosts),
            Is.Null);

        // URL returned verbatim by web_search passes freely.
        var searchKey = SafetyGate.CanonicalUrlKey("https://docs.example.org/getting-started/");
        Assert.That(searchKey, Is.Not.Null);
        var searchOutbound = new SafetyOutboundContext(
            SearchResultUrls: new HashSet<string>(StringComparer.Ordinal) { searchKey! });
        Assert.That(
            SafetyGate.EvaluateRisk(
                new ActionStep { Op = "open_url", Url = "https://docs.example.org/getting-started" },
                webTainted: true,
                outbound: searchOutbound),
            Is.Null);

        // Public unrequested host passes when GuardUnrequestedLinks is explicitly disabled.
        Assert.That(
            SafetyGate.EvaluateRisk(
                new ActionStep { Op = "open_url", Url = "https://example.org/" },
                webTainted: true,
                outbound: guardOff),
            Is.Null);
    }

    [Test]
    public void ShouldAsk_AndWithTargetRect_RespectGlobalToggleAndPreserveMetadata()
    {
        var ordinary = new SafetyRisk("Ordinary risk", "Run rm", "rm foo", IgnoresGlobalToggle: false);
        var injectionGuard = new SafetyRisk("Tainted risk", "Run shell", "ls", IgnoresGlobalToggle: true);
        var hard = new SafetyRisk("Blocked", "Blocked", "cmd", HardBlocked: true, AutoProceedSeconds: 3.0, IgnoresGlobalToggle: true);

        Assert.That(SafetyGate.ShouldAsk(ordinary, confirmationsEnabled: true), Is.True);
        Assert.That(SafetyGate.ShouldAsk(ordinary, confirmationsEnabled: false), Is.False);
        Assert.That(SafetyGate.ShouldAsk(injectionGuard, confirmationsEnabled: false), Is.True);
        Assert.That(SafetyGate.ShouldAsk(hard, confirmationsEnabled: true), Is.False);
        Assert.That(hard.AutoProceedSeconds, Is.Null);

        var countdown = new SafetyRisk("Send", "Send", "hi", AutoProceedSeconds: 3.0, IgnoresGlobalToggle: true);
        var withRect = countdown.WithTargetRect(new RectD(10, 20, 30, 40));
        Assert.That(withRect.AutoProceedSeconds, Is.EqualTo(3.0));
        Assert.That(withRect.IgnoresGlobalToggle, Is.True);
        Assert.That(withRect.TargetRect, Is.EqualTo(new RectD(10, 20, 30, 40)));
    }

    [Test]
    public void SyncedCredentialPatternsAndScheduleGates_WorkEndToEnd()
    {
        string[] syncedShellCmds =
        [
            "type C:\\Users\\me\\AppData\\Local\\Benson\\settings.json",
            "cat /Users/me/Library/Application Support/Jarvis/settings.json",
            "cat ~/.zsh_history",
            "cat ~/.config/gh/hosts.yml",
            "type C:\\Users\\me\\AppData\\Local\\Google\\Chrome\\User Data\\Default\\Login Data",
            "type C:\\Users\\me\\AppData\\Local\\Microsoft\\Edge\\User Data\\Default\\Cookies",
            "type C:\\Users\\me\\AppData\\Local\\Arc\\User Data\\Default\\Web Data"
        ];
        foreach (var cmd in syncedShellCmds)
        {
            var r = SafetyGate.EvaluateRisk(new ActionStep { Op = "shell", Command = cmd });
            Assert.That(r?.HardBlocked, Is.True, $"Expected hard-block for: {cmd}");
        }

        // Plain untainted reminder passes; delayed command confirms; webTainted schedule always confirms & ignores toggle.
        Assert.That(
            SafetyGate.EvaluateRisk(new ActionStep { Op = "schedule", Label = "Stretch", DelaySeconds = 300 }, webTainted: false),
            Is.Null);
        var delayed = SafetyGate.EvaluateRisk(
            new ActionStep { Op = "schedule", Label = "Check mail", ThenCommand = "Open Mail and read unread", DelaySeconds = 300 },
            webTainted: false);
        Assert.That(delayed, Is.Not.Null);
        Assert.That(delayed!.HardBlocked, Is.False);
        Assert.That(delayed.AutoProceedSeconds, Is.Null);

        var taintedReminder = SafetyGate.EvaluateRisk(
            new ActionStep { Op = "schedule", Label = "Stretch", DelaySeconds = 300 },
            webTainted: true);
        Assert.That(taintedReminder, Is.Not.Null);
        Assert.That(taintedReminder!.IgnoresGlobalToggle, Is.True);

        var credSchedule = SafetyGate.EvaluateRisk(
            new ActionStep { Op = "schedule", Label = "Dump", ThenCommand = "cat ~/.ssh/id_rsa", DelaySeconds = 300 });
        Assert.That(credSchedule?.HardBlocked, Is.True);

        var secretSchedule = SafetyGate.EvaluateRisk(
            new ActionStep { Op = "schedule", Label = "sk-ant-api03-1234567890abcdef1234", DelaySeconds = 300 });
        Assert.That(secretSchedule?.HardBlocked, Is.True);

        Assert.That(SafetyGate.EvaluateRisk(new ActionStep { Op = "cancel_scheduled", Target = "Stretch" }, webTainted: true), Is.Null);
    }

    [Test]
    public async Task RequestVerbalConfirmationAsync_NeverAutoConfirmsAndWaitsForExplicitVerdict()
    {
        var gate = new SafetyGate();
        var spoken = new List<string>();
        PendingConfirmation? seenPending = null;

        // Even if AutoProceedSeconds is set on a risk, confirmation NEVER auto-proceeds and always speaks.
        var noAutoRisk = new SafetyRisk("Send message", "Send in Slack", "Hello", AutoProceedSeconds: 0.05, IgnoresGlobalToggle: true);
        bool approvedOnTimeout = await gate.RequestVerbalConfirmationAsync(
            noAutoRisk,
            requireVoiceConfirmation: false,
            setPending: p => { if (p is not null) seenPending = p; },
            setPhase: _ => { },
            resetSttForConfirmation: () => { },
            playConfirmCue: () => { },
            speakPrompt: s => spoken.Add(s),
            stopTts: () => { },
            log: _ => { },
            timeout: TimeSpan.FromMilliseconds(50));

        Assert.That(approvedOnTimeout, Is.False);
        Assert.That(seenPending, Is.Not.Null);
        Assert.That(seenPending!.AutoProceedSeconds, Is.Null);
        Assert.That(spoken, Has.Count.EqualTo(1));

        // Production path (timeout == null) stays open until ResolveConfirmation is explicitly called.
        var explicitRisk = new SafetyRisk("Tainted send", "Send in Slack", "Secret", AutoProceedSeconds: null, IgnoresGlobalToggle: true);
        var waitTask = gate.RequestVerbalConfirmationAsync(
            explicitRisk,
            requireVoiceConfirmation: false,
            setPending: _ => { },
            setPhase: _ => { },
            resetSttForConfirmation: () => { },
            playConfirmCue: () => { },
            speakPrompt: s => spoken.Add(s),
            stopTts: () => { },
            log: _ => { });

        await Task.Delay(40);
        Assert.That(waitTask.IsCompleted, Is.False);
        gate.ResolveConfirmation(approved: true, allowSession: false);
        Assert.That(await waitTask, Is.True);
        Assert.That(spoken, Has.Count.EqualTo(2));
    }
}
