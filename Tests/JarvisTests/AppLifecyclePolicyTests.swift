import Carbon
import Foundation
import XCTest
@testable import JarvisCore
import FluidAudio

final class AppLifecyclePolicyTests: XCTestCase {

    func testCommandHintFollowsEverySelectedShortcut() {
        for hotkey in NotchBarHotkey.allCases {
            let shortcut = CommandBarShortcut(selected: hotkey, failed: nil)
            XCTAssertEqual(shortcut.name, hotkey.displayName)
            XCTAssertTrue(shortcut.placeholder.contains(hotkey.displayName))
            XCTAssertNil(shortcut.warning)
        }
    }

    func testFailedCommandShortcutShowsFallbackUntilReselectedOrRecovered() {
        let failed = CommandBarShortcut(selected: .ctrlSpace, failed: .ctrlSpace)
        XCTAssertNil(failed.name)
        XCTAssertFalse(failed.placeholder.contains("Space"))
        XCTAssertTrue(failed.warning?.contains(NotchBarHotkey.ctrlSpace.displayName) == true)
        XCTAssertTrue(failed.warning?.contains("menu") == true)

        let changed = CommandBarShortcut(selected: .optionJ, failed: .ctrlSpace)
        XCTAssertEqual(changed.name, NotchBarHotkey.optionJ.displayName)
        XCTAssertNil(changed.warning)

        let recovered = CommandBarShortcut(selected: .ctrlSpace, failed: nil)
        XCTAssertEqual(recovered.name, NotchBarHotkey.ctrlSpace.displayName)
        XCTAssertNil(recovered.warning)
    }

    // MARK: - Esc twice only acts when Benson is doing something

    func testKeyboardAbortIsIgnoredWhileIdle() {
        XCTAssertFalse(KeyboardAbortPolicy.shouldAct(.init(phase: .sleeping)))
        XCTAssertFalse(KeyboardAbortPolicy.shouldAct(.init(phase: .error)), "An old error is not activity")

        XCTAssertTrue(KeyboardAbortPolicy.shouldAct(.init(phase: .listening)))
        XCTAssertTrue(KeyboardAbortPolicy.shouldAct(.init(phase: .thinking)))
        XCTAssertTrue(KeyboardAbortPolicy.shouldAct(.init(phase: .acting)))
        XCTAssertTrue(KeyboardAbortPolicy.shouldAct(.init(phase: .confirming)))
        XCTAssertTrue(KeyboardAbortPolicy.shouldAct(.init(phase: .sleeping, hasRunningTask: true)))
        XCTAssertTrue(KeyboardAbortPolicy.shouldAct(.init(phase: .sleeping, hasPendingConfirmation: true)))
        XCTAssertTrue(KeyboardAbortPolicy.shouldAct(.init(phase: .sleeping, isSpeaking: true)))
        XCTAssertTrue(KeyboardAbortPolicy.shouldAct(.init(phase: .sleeping, isCommandBarVisible: true)))
        XCTAssertTrue(KeyboardAbortPolicy.shouldAct(.init(phase: .sleeping, isGuideActive: true)))
        XCTAssertTrue(KeyboardAbortPolicy.shouldAct(.init(phase: .sleeping, isRecording: true)))
        XCTAssertTrue(KeyboardAbortPolicy.shouldAct(.init(phase: .sleeping, isReplyStreaming: true)))
    }

    // MARK: - Carbon kill switch and keyboard confirm

    func testAbortHotkeyRegistersThroughCarbonExceptDoubleEscOnly() {
        let optionEsc = InputInjector.carbonAbortHotKeySpec(for: .optionEsc)
        XCTAssertEqual(optionEsc?.keyCode, UInt32(kVK_Escape))
        XCTAssertEqual(optionEsc?.modifiers, UInt32(optionKey))
        let ctrlEsc = InputInjector.carbonAbortHotKeySpec(for: .ctrlEsc)
        XCTAssertEqual(ctrlEsc?.keyCode, UInt32(kVK_Escape))
        XCTAssertEqual(ctrlEsc?.modifiers, UInt32(controlKey))
        // A bare Escape can never be registered globally.
        XCTAssertNil(InputInjector.carbonAbortHotKeySpec(for: .doubleEscOnly))

        // Confirm and cancel use a chord no abort setting uses.
        XCTAssertEqual(InputInjector.confirmHotKeySpec.keyCode, UInt32(kVK_Return))
        XCTAssertEqual(InputInjector.confirmHotKeySpec.modifiers, UInt32(controlKey | optionKey))
        XCTAssertEqual(InputInjector.cancelConfirmHotKeySpec.keyCode, UInt32(kVK_Escape))
        for hotkey in AbortHotkey.allCases {
            if let spec = InputInjector.carbonAbortHotKeySpec(for: hotkey) {
                XCTAssertNotEqual(spec.modifiers, InputInjector.cancelConfirmHotKeySpec.modifiers)
            }
        }
    }

    func testKeyboardConfirmNeedsReadingTimeAndIgnoresSyntheticKeys() {
        // The card has to be up for 300 ms, like the Confirm button.
        XCTAssertFalse(InputInjector.shouldAcceptConfirmHotkey(now: 100, lastSyntheticKeyAt: 0, secondsSinceCardAppeared: 0.1))
        XCTAssertFalse(InputInjector.shouldAcceptConfirmHotkey(now: 100, lastSyntheticKeyAt: 0, secondsSinceCardAppeared: nil))
        XCTAssertTrue(InputInjector.shouldAcceptConfirmHotkey(now: 100, lastSyntheticKeyAt: 0, secondsSinceCardAppeared: 0.5))
        // A press right after one of Benson's own key events can never approve.
        XCTAssertFalse(InputInjector.shouldAcceptConfirmHotkey(now: 100, lastSyntheticKeyAt: 99.8, secondsSinceCardAppeared: 2.0))
        XCTAssertTrue(InputInjector.shouldAcceptConfirmHotkey(now: 100, lastSyntheticKeyAt: 98.0, secondsSinceCardAppeared: 2.0))
    }

    func testTapShortcutStatus() {
        XCTAssertTrue(InputInjector.tapShortcutsWork(health: .running, hasListenAccess: true, hasAccessibility: false))
        XCTAssertTrue(InputInjector.tapShortcutsWork(health: .running, hasListenAccess: false, hasAccessibility: true))
        XCTAssertFalse(InputInjector.tapShortcutsWork(health: .failed, hasListenAccess: false, hasAccessibility: false))
        XCTAssertFalse(InputInjector.tapShortcutsWork(health: .disabled, hasListenAccess: true, hasAccessibility: true))
        XCTAssertFalse(InputInjector.tapShortcutsWork(health: .notStarted, hasListenAccess: true, hasAccessibility: true))
        XCTAssertFalse(InputInjector.tapShortcutsWork(health: .running, hasListenAccess: false, hasAccessibility: false))
    }

    // MARK: - Speech model residency

    func testParakeetLingersAfterSleepUnlessPowerIsConstrained() {
        let normal = VoicePowerPolicy(lowPowerMode: false, thermalPressure: false)
        let lowPower = VoicePowerPolicy(lowPowerMode: true, thermalPressure: false)
        XCTAssertEqual(ParakeetResidency.decide(isSessionAwake: true, modeUsesParakeet: true, power: normal), .load)
        XCTAssertEqual(
            ParakeetResidency.decide(isSessionAwake: false, modeUsesParakeet: true, power: normal),
            .unloadAfter(seconds: VoicePowerPolicy.defaultParakeetLingerSeconds)
        )
        XCTAssertEqual(ParakeetResidency.decide(isSessionAwake: false, modeUsesParakeet: true, power: lowPower), .unloadNow)
        XCTAssertEqual(ParakeetResidency.decide(isSessionAwake: true, modeUsesParakeet: true, power: lowPower), .load)
        XCTAssertEqual(ParakeetResidency.decide(isSessionAwake: true, modeUsesParakeet: false, power: normal), .unloadNow)
    }

    // MARK: - Stale permissions after an update

    func testStalePermissionDetectionAndReset() {
        // Before setup finishes, a missing permission is simply not granted yet.
        XCTAssertEqual(PermissionRepair.staleKinds(hasCompletedOnboarding: false, accessibility: false, screenRecording: false), [])
        XCTAssertEqual(PermissionRepair.staleKinds(hasCompletedOnboarding: true, accessibility: true, screenRecording: true), [])
        XCTAssertEqual(PermissionRepair.staleKinds(hasCompletedOnboarding: true, accessibility: false, screenRecording: true), [.accessibility])
        XCTAssertEqual(
            PermissionRepair.staleKinds(hasCompletedOnboarding: true, accessibility: false, screenRecording: false),
            [.accessibility, .screenRecording]
        )

        XCTAssertEqual(
            PermissionRepair.tccutilArguments(kind: .accessibility, bundleID: "com.kenveroworks.benson") ?? [],
            ["reset", "Accessibility", "com.kenveroworks.benson"]
        )
        XCTAssertEqual(
            PermissionRepair.tccutilArguments(kind: .screenRecording, bundleID: "com.kenveroworks.benson") ?? [],
            ["reset", "ScreenCapture", "com.kenveroworks.benson"]
        )
        // Only this app's own, well-formed bundle identifier is ever passed along.
        XCTAssertNil(PermissionRepair.tccutilArguments(kind: .accessibility, bundleID: ""))
        XCTAssertNil(PermissionRepair.tccutilArguments(kind: .accessibility, bundleID: "benson"))
        XCTAssertNil(PermissionRepair.tccutilArguments(kind: .accessibility, bundleID: "com.x; rm -rf"))
        XCTAssertTrue(PermissionRepair.explanation.contains("minus"))
    }

    // MARK: - Updates

    func testUpdateCheckRunsDailyNotOncePerLaunch() {
        let now = Date(timeIntervalSince1970: 1_800_000_000)
        XCTAssertTrue(UpdateChecker.shouldCheck(now: now, lastCheckedAt: nil))
        XCTAssertFalse(UpdateChecker.shouldCheck(now: now, lastCheckedAt: now.addingTimeInterval(-3_600)))
        XCTAssertFalse(UpdateChecker.shouldCheck(now: now, lastCheckedAt: now.addingTimeInterval(-23 * 3_600)))
        XCTAssertTrue(UpdateChecker.shouldCheck(now: now, lastCheckedAt: now.addingTimeInterval(-24 * 3_600)))
        XCTAssertTrue(UpdateChecker.shouldCheck(now: now, lastCheckedAt: now.addingTimeInterval(-72 * 3_600)))
        // A timestamp from the future (clock change) must not suppress checks.
        XCTAssertTrue(UpdateChecker.shouldCheck(now: now, lastCheckedAt: now.addingTimeInterval(3_600)))
        XCTAssertEqual(UpdateChecker.checkInterval, 86_400)
    }

    func testMenuBarTooltipSurfacesWhatUsedToBeInvisible() {
        let now = Date(timeIntervalSince1970: 1_800_000_000)
        XCTAssertNil(JarvisAppDelegate.menuBarTooltip(
            watcher: nil, micFailure: nil, lastError: nil, lastErrorAt: nil,
            updateTag: nil, pausedForLock: false, openMicActive: false, now: now
        ))
        let full = JarvisAppDelegate.menuBarTooltip(
            watcher: "Watching for build to finish",
            micFailure: "The microphone could not start.",
            lastError: "Your Anthropic API key was rejected.",
            lastErrorAt: now.addingTimeInterval(-300),
            updateTag: "v0.6",
            pausedForLock: false,
            openMicActive: true,
            now: now
        )
        let lines = (full ?? "").components(separatedBy: "\n")
        XCTAssertEqual(lines.first, "Microphone: The microphone could not start.", "The most urgent line comes first")
        XCTAssertTrue(lines.contains("Listening for follow-ups without the wake word"))
        XCTAssertTrue(lines.contains("Last problem (5 min ago): Your Anthropic API key was rejected."))
        XCTAssertEqual(lines.last, "Update available: v0.6")

        // An error from hours ago is history, not status.
        let stale = JarvisAppDelegate.menuBarTooltip(
            watcher: nil, micFailure: nil, lastError: "Old problem", lastErrorAt: now.addingTimeInterval(-7_200),
            updateTag: nil, pausedForLock: false, openMicActive: false, now: now
        )
        XCTAssertNil(stale)
        let paused = JarvisAppDelegate.menuBarTooltip(
            watcher: nil, micFailure: nil, lastError: nil, lastErrorAt: nil,
            updateTag: nil, pausedForLock: true, openMicActive: true, now: now
        )
        XCTAssertEqual(paused, "Listening is paused while the Mac is locked or asleep")
        let downloading = JarvisAppDelegate.menuBarTooltip(
            watcher: nil, micFailure: nil, lastError: nil, lastErrorAt: nil,
            updateTag: nil, pausedForLock: false, openMicActive: false,
            voicePackProgress: "Downloading Parakeet v2: 42% (3 of 8 files)", now: now
        )
        XCTAssertEqual(downloading, "Downloading Parakeet v2: 42% (3 of 8 files)")
        XCTAssertEqual(JarvisAppDelegate.menuBarAccessibilityLabel(phase: .sleeping, listening: false), "Benson, listening off")
        XCTAssertEqual(JarvisAppDelegate.menuBarAccessibilityLabel(phase: .acting, listening: true), "Benson, working")
    }

    // MARK: - Voice pack download progress

    func testVoicePackProgressLabelsAndThrottle() {
        XCTAssertEqual(
            ParakeetLocalSTT.progressLabel(for: .downloading(completedFiles: 3, totalFiles: 8), fraction: 0.424, name: "Parakeet v2"),
            "Downloading Parakeet v2: 42% (3 of 8 files)"
        )
        XCTAssertEqual(
            ParakeetLocalSTT.progressLabel(for: .downloading(completedFiles: 0, totalFiles: 0), fraction: 1.4, name: "Parakeet v2"),
            "Downloading Parakeet v2: 100%"
        )
        XCTAssertTrue(ParakeetLocalSTT.progressLabel(for: .listing, fraction: 0, name: "Parakeet v2").hasPrefix("Preparing"))
        XCTAssertTrue(ParakeetLocalSTT.progressLabel(for: .compiling(modelName: "Encoder"), fraction: 0.9, name: "Parakeet v2").contains("Neural Engine"))

        let throttle = DownloadProgressThrottle()
        XCTAssertTrue(throttle.shouldEmit(fraction: 0.0, label: "Downloading Parakeet v2: 0%", now: 10.0))
        // Tiny steps and rapid callbacks are dropped.
        XCTAssertFalse(throttle.shouldEmit(fraction: 0.002, label: "Downloading Parakeet v2: 0%", now: 10.01))
        XCTAssertFalse(throttle.shouldEmit(fraction: 0.05, label: "Downloading Parakeet v2: 5%", now: 10.05))
        XCTAssertTrue(throttle.shouldEmit(fraction: 0.05, label: "Downloading Parakeet v2: 5%", now: 10.30))
        // A new phase and completion always get through.
        XCTAssertTrue(throttle.shouldEmit(fraction: 0.05, label: "Preparing Parakeet v2 for the Neural Engine: 5%", now: 10.31))
        XCTAssertTrue(throttle.shouldEmit(fraction: 1.0, label: "Preparing Parakeet v2 for the Neural Engine: 100%", now: 10.32))
    }

    // MARK: - Settings support

    func testSimpleEffortLevelsMapOntoExactLevels() {
        XCTAssertEqual(SimpleEffortLevel.fast.effort, .lowest)
        XCTAssertEqual(SimpleEffortLevel.balanced.effort, .medium)
        XCTAssertEqual(SimpleEffortLevel.thorough.effort, .high)
        // Every exact level (including ones only set under Advanced) shows as one of the three.
        XCTAssertEqual(SimpleEffortLevel(effort: .lowest), .fast)
        XCTAssertEqual(SimpleEffortLevel(effort: .low), .fast)
        XCTAssertEqual(SimpleEffortLevel(effort: .medium), .balanced)
        XCTAssertEqual(SimpleEffortLevel(effort: .high), .thorough)
        XCTAssertEqual(SimpleEffortLevel(effort: .max), .thorough)
        for level in SimpleEffortLevel.allCases {
            XCTAssertEqual(SimpleEffortLevel(effort: level.effort), level, "Picking a level must show that level selected")
        }
    }

    func testWakePhraseChoice() {
        let presets = ["benson", "hey benson"]
        XCTAssertEqual(WakePhraseChoice.from(wakeWord: "Benson", presets: presets), .preset("benson"))
        XCTAssertEqual(WakePhraseChoice.from(wakeWord: " hey   Benson ", presets: presets), .preset("hey benson"))
        XCTAssertEqual(WakePhraseChoice.from(wakeWord: "Athena", presets: presets), .custom)
        XCTAssertEqual(WakePhraseChoice.displayName(forPreset: "hey benson"), "Hey Benson")
    }

    func testThingsToTryAndPlaceholders() {
        XCTAssertGreaterThanOrEqual(ThingsToTry.examples.count, 5)
        XCTAssertTrue(ThingsToTry.howToStop.contains("Esc twice"))
        XCTAssertTrue(ThingsToTry.howToStop.contains("stop"))
        XCTAssertEqual(ThingsToTry.placeholder(forIndex: 0), "Ask Benson anything…")
        XCTAssertEqual(
            ThingsToTry.placeholder(forIndex: ThingsToTry.commandBarPlaceholders.count),
            ThingsToTry.placeholder(forIndex: 0),
            "Placeholders rotate"
        )
        XCTAssertFalse(ThingsToTry.placeholder(forIndex: -1).isEmpty)
    }

    func testDiagnosticsNeverIncludeWhatWasSaid() {
        XCTAssertEqual(DiagnosticsReport.redactLogLine("[12:00:01] User: open my bank statement"), "[12:00:01] User: [4 words]")
        XCTAssertEqual(
            DiagnosticsReport.redactLogLine("[12:00:01] STT (Earlybird 97% -> Parakeet 95ms): email Sarah about the offer"),
            "[12:00:01] STT (Earlybird 97% -> Parakeet 95ms): [5 words]"
        )
        XCTAssertEqual(
            DiagnosticsReport.redactLogLine("[12:00:02] STT (kept Earlybird 96% — Parakeet clipped 'secret words'): open the secret file"),
            "[12:00:02] STT (kept Earlybird 96% — Parakeet clipped [text]): [4 words]"
        )
        XCTAssertEqual(DiagnosticsReport.redactLogLine("[12:00:03] Jarvis: Your balance is 4,200 dollars"), "[12:00:03] Jarvis: [5 words]")
        // Lines that are not speech pass through.
        XCTAssertEqual(
            DiagnosticsReport.redactLogLine("[12:00:04] Timing: wake 5w: commit 460 ms, done 2.1 s"),
            "[12:00:04] Timing: wake 5w: commit 460 ms, done 2.1 s"
        )
        XCTAssertEqual(DiagnosticsReport.redactLogLine("Audio route rebuilt (48000Hz, 1ch)"), "Audio route rebuilt (48000Hz, 1ch)")

        let timing = VoiceTurnTiming(
            id: 1, endedSpeakingAt: Date(), source: "wake", wordCount: 4, sttBackend: "Parakeet",
            commitMs: 460, sttDoneMs: 555, dispatchMs: 555, firstTokenMs: 950, firstActionMs: 1_150, doneMs: 2_100
        )
        let report = DiagnosticsReport.render(DiagnosticsReport.Snapshot(
            appVersion: "0.5.7",
            build: "12",
            osVersion: "26.0.0",
            settings: [("provider", "anthropic"), ("voice reply", "system")],
            models: [("parakeet", "v2 installed")],
            permissions: [("microphone", "on")],
            timings: [timing],
            lastError: "Your Anthropic API key was rejected.",
            recentLog: ["[12:00:01] User: transfer money to Alex", "[12:00:02] Audio route rebuilt (48000Hz, 1ch)"]
        ))
        XCTAssertTrue(report.contains("Version: 0.5.7 (12)"))
        XCTAssertTrue(report.contains("provider: anthropic"))
        XCTAssertTrue(report.contains("commit: p50 460, p95 460 (n=1)"))
        XCTAssertTrue(report.contains("wake 4w: commit 460 ms"))
        XCTAssertTrue(report.contains("Last problem: Your Anthropic API key was rejected."))
        XCTAssertTrue(report.contains("User: [4 words]"))
        XCTAssertFalse(report.contains("transfer money"), "Spoken text must never reach a pasted report")
        XCTAssertFalse(report.lowercased().contains("sk-"), "No key material")
    }

    func testReplyInvitesAnswerIgnoresURLQueryStrings() {
        XCTAssertFalse(ShortAnswerWindow.replyInvitesAnswer("Opened https://www.youtube.com/watch?v=dQw4w9WgXcQ"))
        XCTAssertFalse(ShortAnswerWindow.replyInvitesAnswer("Opened http://example.com/search?foo=bar&page=2."))
        XCTAssertFalse(ShortAnswerWindow.replyInvitesAnswer("See [video](https://youtu.be/abc?t=42) for details."))
        XCTAssertFalse(ShortAnswerWindow.replyInvitesAnswer("Compare http://a.example?x=1 and https://b.example?y=2."))
        XCTAssertTrue(ShortAnswerWindow.replyInvitesAnswer("Which one should I open?"))
        XCTAssertTrue(ShortAnswerWindow.replyInvitesAnswer("Did you mean https://example.com/watch?v=1?"))
        XCTAssertTrue(ShortAnswerWindow.replyInvitesAnswer("Found https://example.com/?q=benson. Should I open it?"))
    }

    func testOpenRouterReadinessAndSetupChecks() {
        XCTAssertEqual(
            DiagnosticsReport.providerReadinessSummary(
                providerChoice: .openRouter,
                hasAnthropicKey: true,
                hasOpenAIKey: true,
                hasOpenRouterKey: false,
                hasCustomKey: false,
                openRouterModelID: "anthropic/claude-haiku-5.5",
                customBaseURL: "",
                customModelID: ""
            ),
            "missing key"
        )
        XCTAssertEqual(
            DiagnosticsReport.providerReadinessSummary(
                providerChoice: .openRouter,
                hasAnthropicKey: false,
                hasOpenAIKey: false,
                hasOpenRouterKey: true,
                hasCustomKey: false,
                openRouterModelID: "anthropic/claude-haiku-5.5",
                customBaseURL: "",
                customModelID: ""
            ),
            "ready (anthropic/claude-haiku-5.5)"
        )
        XCTAssertEqual(
            DiagnosticsReport.providerReadinessSummary(
                providerChoice: .openRouter,
                hasAnthropicKey: false,
                hasOpenAIKey: false,
                hasOpenRouterKey: true,
                hasCustomKey: false,
                openRouterModelID: "   ",
                customBaseURL: "",
                customModelID: ""
            ),
            "missing model"
        )
        XCTAssertTrue(JarvisAppDelegate.needsSetup(
            providerChoice: .openRouter,
            hasAnthropicKey: true,
            hasOpenAIKey: true,
            hasCustomKey: true,
            hasOpenRouterKey: false,
            customBaseURL: "",
            customModelID: "",
            hasAccessibility: true,
            hasScreenRecording: true
        ))
        XCTAssertFalse(JarvisAppDelegate.needsSetup(
            providerChoice: .openRouter,
            hasAnthropicKey: false,
            hasOpenAIKey: false,
            hasCustomKey: false,
            hasOpenRouterKey: true,
            customBaseURL: "",
            customModelID: "",
            hasAccessibility: true,
            hasScreenRecording: true
        ))
    }
}

final class OnboardingVoiceStepTests: XCTestCase {

    /// First-run offline setup requires downloading the missing voice-pack models for the active
    /// STT/VAD configuration before finishing, while Apple Speech and cloud modes exempt Parakeet
    /// and disabling Smart Speech Detection exempts Silero VAD.
    func testVoiceStepRequiresMissingPackBeforeFinishing() {
        XCTAssertEqual(
            OnboardingWindowController.voiceStepPrimaryTitle(
                sttMode: .earlybird,
                isParakeetInstalled: false,
                isSileroVADInstalled: false,
                isDownloading: false
            ),
            "Download Voice Pack"
        )
        XCTAssertEqual(
            OnboardingWindowController.voiceStepPrimaryTitle(
                sttMode: .earlybird,
                isParakeetInstalled: false,
                isSileroVADInstalled: true,
                isDownloading: true
            ),
            "Downloading Voice Pack…"
        )
        XCTAssertEqual(
            OnboardingWindowController.voiceStepPrimaryTitle(
                sttMode: .earlybird,
                isParakeetInstalled: false,
                isSileroVADInstalled: true,
                isDownloading: false,
                hasDownloadError: true
            ),
            "Retry Voice Pack Download"
        )
        XCTAssertEqual(
            OnboardingWindowController.voiceStepPrimaryTitle(
                sttMode: .earlybird,
                isParakeetInstalled: true,
                isSileroVADInstalled: true,
                isDownloading: false
            ),
            "Finish Setup"
        )
        XCTAssertEqual(
            OnboardingWindowController.voiceStepPrimaryTitle(
                sttMode: .earlybird,
                isParakeetInstalled: true,
                isSileroVADInstalled: false,
                useSileroVAD: false,
                isDownloading: false
            ),
            "Finish Setup"
        )
        XCTAssertEqual(
            OnboardingWindowController.voiceStepPrimaryTitle(
                sttMode: .appleLocal,
                isParakeetInstalled: false,
                isSileroVADInstalled: true,
                isDownloading: false
            ),
            "Finish Setup"
        )
        XCTAssertEqual(
            OnboardingWindowController.voiceStepPrimaryTitle(
                sttMode: .openAI,
                isParakeetInstalled: false,
                isSileroVADInstalled: false,
                isDownloading: false
            ),
            "Download Voice Pack"
        )
        XCTAssertEqual(
            OnboardingWindowController.voiceStepPrimaryTitle(
                sttMode: .openAI,
                isParakeetInstalled: false,
                isSileroVADInstalled: true,
                isDownloading: false
            ),
            "Finish Setup"
        )
        XCTAssertEqual(
            OnboardingWindowController.voiceStepPrimaryTitle(
                sttMode: .openAI,
                isParakeetInstalled: false,
                isSileroVADInstalled: false,
                useSileroVAD: false,
                isDownloading: false
            ),
            "Finish Setup"
        )
    }
}
