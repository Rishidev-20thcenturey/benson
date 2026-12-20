<p align="center">
  <img src="docs/icon.png" width="96" height="96" alt="Benson app icon" />
</p>

<h1 align="center">Benson</h1>

<p align="center">
  <strong>The fastest open-source Skydive alternative for macOS and Windows.</strong><br/>
  100% local voice, streaming actions that start before you finish speaking, BYOK, zero subscription.
</p>

<p align="center">
  <img src="docs/hud-states.png" width="560" alt="Benson Listening, Thinking, and Working status pills" />
</p>

https://github.com/user-attachments/assets/a097c641-787c-4eeb-92fe-eb5b4cdb278a

<sub>The video and the picture above were recorded on an earlier version. The status pill looks different now: it shows what Benson is doing ("Opening YouTube") and never shows your words.</sub>

## Install

Every [release](https://github.com/kenveroworks/benson/releases/latest) has both apps: one zip for the Mac and one for each kind of Windows PC.

### Mac

Needs an Apple Silicon Mac on macOS 14 or later.

1. **Download** the latest `Benson-…-macos-arm64.zip` from [Releases](https://github.com/kenveroworks/benson/releases/latest) and unzip it.
2. **Drag `Benson.app` into Applications.**
3. **Open it once.** macOS says it cannot verify the app, because Benson is not notarized by Apple yet. Close that message.
4. Go to **System Settings > Privacy & Security**, scroll down, and click **Open Anyway**. The button only appears after step 3.

   Or skip steps 3 and 4 with one Terminal line:
   ```zsh
   xattr -dr com.apple.quarantine /Applications/Benson.app
   ```
5. Benson appears in the menu bar and walks you through setup: an API key, three permissions (Microphone, Accessibility, Screen Recording), and your voice.

Setup finishes right away. A more accurate voice pack (about 632 MB) downloads in the background while you start using Benson, and you can skip it.

### Windows

Needs Windows 10 (version 2004 or later) or Windows 11.

1. **Download** `Benson-…-win-x64.zip` from [Releases](https://github.com/kenveroworks/benson/releases/latest). On an ARM PC (Snapdragon), take `Benson-…-win-arm64.zip` instead.
2. **Unzip it** and run `Benson.exe`. If Windows SmartScreen says it protected your PC, click **More info**, then **Run anyway**.
3. Benson appears in the system tray and walks you through setup. `Alt + Space` opens the command bar.

The Windows app is a native .NET port that lives in [`windows/`](windows/). Its own [README](windows/README.md) covers its features, shortcuts and how to build it.

### The API key and what it costs

Benson uses your own key, so you pay the model provider directly for what you use and nothing to Benson.

- Get an Anthropic key at [console.anthropic.com/settings/keys](https://console.anthropic.com/settings/keys). Claude Haiku 5.5 is the recommended model.
- Rough cost: about a tenth of a cent per step on Haiku 5.5, so most tasks cost less than a cent. That is an estimate from Anthropic's published prices; Benson's menu shows the real running cost.
- Opening apps and sites, scrolling, tab and window commands, dictation and your own shortcuts run on your Mac and cost nothing.
- **OpenAI** (`GPT-6 Luna`) and **OpenRouter** also work. For OpenRouter, save your [OpenRouter API key](https://openrouter.ai/settings/keys) and search the live model picker (filtered to models with image input and tool calling; defaults to `anthropic/claude-haiku-5.5`). OpenRouter stores its key and model separately from Custom. Local and custom models are experimental.

## Five things to try

Say the wake word once, then keep talking naturally. You can choose "Benson" or "Hey Benson" in Settings.

1. **"Benson, open YouTube"** (instant, handled on your Mac)
2. **"What is this?"** while pointing at something (explains what is under your cursor)
3. **"Summarize this page"** (reads the screen and answers in a card)
4. **"Reply to the last email and say thanks"** (a multi-step task across apps)
5. **"When I say good morning, open Mail then open Calendar"** (creates a voice shortcut)

Prefer typing? Press **Option + Space** for a silent command bar at the top of the screen.

After each command Benson keeps listening for follow-ups for about a minute, so you do not have to repeat the wake word. A small microphone indicator at the top of the screen shows when that is on. Click it to end it early.

## How to stop it

| To do this | Do this |
|---|---|
| Stop Benson right now | Press **Esc twice**, press **Option + Esc**, say **"stop"**, or click the square on the status pill |
| Pause and take over yourself | Move your mouse (pauses Benson with a Resume button; click Resume or say "continue" to carry on) |
| Approve or refuse a risky action | Click the card, say "confirm" or "cancel", or press **Control + Option + Return** / **Control + Option + Esc** |
| Undo what it just did | Say **"undo that"** or click the Undo chip |
| End open mic early | Say **"sleep"** (or click the small microphone indicator at the top of the screen) |
| Stop listening | Turn off **Listening** in the Benson menu |

Benson asks before destructive actions such as deleting files, and it refuses to tamper with credentials and system security settings.

## Privacy in one line

Your speech is recognized on your Mac and never leaves it; screenshots go only to the model provider whose key you entered, only when a task needs them, with passwords, keys and card numbers masked first.

API keys are stored only in the macOS Keychain. Password managers and any apps you block are never captured.

## How it differs from OpenAI's Skydive

Skydive is the closest product, so here is an honest comparison as of this writing.

- **No plan and no weekly cap.** Benson runs on your own API key and you pay per use. Skydive needs a ChatGPT Pro or Business plan and draws on a weekly allowance.
- **Works wherever your API key works**, including the EU, the UK and Switzerland, where Skydive is not offered.
- **Speech stays on your Mac.** Skydive processes a live video stream of your desktop and your microphone audio in the cloud. Benson recognizes speech locally and sends still screenshots only when needed.
- **Runs on macOS 14 and later.** Skydive needs macOS 26.
- **Where Skydive is better:** its live video loop handles fast-moving, highly visual work such as games and 3D tools far better. Benson looks at the screen one step at a time, which suits everyday tasks: browsing, email, documents, settings. Dedicated local GUI models and real-time modes are on the roadmap.

## Updates

Benson checks for a new version once a day and shows **Update Available** in its menu. Download the new zip and replace the app.

After an update macOS may forget Benson's permissions, because release builds are not signed with an Apple Developer ID yet. If Benson stops responding to commands after an update, open its Settings: it explains what happened and has a **Reset Benson's Entry** button that clears the stale entry so you can grant it again.

## Troubleshooting

- **Nothing happens when I talk.** Check that Listening is on in the Benson menu. Then hover the Benson menu-bar item: its tooltip says what is wrong (microphone in use, key rejected, offline).
- **Option + Space does nothing.** Another app may own that shortcut (ChatGPT uses it too). Pick a different one in Settings.
- **It wakes when people only mention its name.** Switch the wake phrase to "Hey Benson" in Settings.
- **Reporting a problem.** Settings > Advanced > **Copy Diagnostics** puts a summary on the clipboard. It contains no keys, and what you said is reduced to word counts.

## Build from source

This repo holds both apps. The Mac app (Swift) is at the root; the Windows app (C# / .NET 9) is in [`windows/`](windows/), with its build steps in [its README](windows/README.md). Each has its own CI, and one tag releases both.

The Mac app requires Xcode with Swift 6.2.

```zsh
git clone https://github.com/kenveroworks/benson.git
cd benson
swift test
./scripts/build_app.sh
open build/Benson.app
```

> Tip: Create a self-signed code-signing certificate named `Benson Local Dev` in Keychain Access so `./scripts/build_app.sh` preserves macOS Accessibility, Screen Recording, and Keychain permissions across rebuilds. Without it, ad-hoc signing asks you to re-grant permissions after updates.

**Release signing (maintainers).** `./scripts/make_signing_cert.sh "Benson Release Signing"` creates a long-lived self-signed code-signing certificate on your own Mac and prints the three GitHub secrets to set (`BENSON_SIGN_P12_BASE64`, `BENSON_SIGN_P12_PASSWORD`, `BENSON_SIGN_IDENTITY`). With those set, the release workflow signs every build with that one certificate, so the app keeps the same identity and macOS keeps its Accessibility, Screen Recording and Keychain grants across updates. It is not Apple Developer ID signing or notarization: Gatekeeper still shows the "Open Anyway" step on first launch. Without the secrets, releases are ad-hoc signed as before.

**Voice regression.** `swift test` replays a shared corpus through the wake, endpoint and addressee logic and fails if wake recall, false wakes, early cut-offs or endpoint delay get worse. To hear how the bundled recognizer does on spoken phrases (system voice, no microphone, no network):

```zsh
swift build -c release
.build/release/Jarvis --voice-regression --audio
```

## Under the hood

- **Models (bring your own key):** Tuned for **Anthropic Claude Haiku 5.5** *(strongly recommended for accurate clicking)*. Also supports **OpenAI GPT-6 Luna** (stateless `store: false`) and **OpenRouter** (dedicated Keychain key and live searchable vision + tools model picker, defaulting to `anthropic/claude-haiku-5.5`), plus **experimental** custom/local endpoints (**Ollama**, **LM Studio**, **MLX**, **vLLM**, plus a 1-click **Vercel DeepSeek 1k/s** preset) under Advanced. Non-Haiku models (especially Gemini via custom OpenAI-compatible endpoints) currently miss clicks more often; Gemini Decision 2 is an optional helper only, not a supported main brain yet. Includes automatic transient retry and overload failover, opt-in **Deep Model Escalation** (Sonnet 5.5 / Sol on hard or stuck turns), **OpenAI Fast Mode** (`service_tier: fast`, ~2x token cost), **OpenAI WebSocket Mode (Beta)** (persistent connection with automatic REST fallback), **Speculative Open-Mic Overlap**, a faster static-screen and Turn-1 pipeline, adaptive screenshot resolution (`1024px` routine, `1280px` detail/annotations), and deterministic prompt caching.
- **Local voice ($0):** **Earlybird-29M** streaming recognition is bundled and works with no download. The optional **Parakeet** voice pack runs on the Apple Neural Engine (about 2.5x more accurate on casual speech, with automatic custom vocabulary boosting) and is kept loaded between commands. Built-in **Apple Speech** and optional cloud refine (**OpenAI** `gpt-4o-mini-transcribe` or **Groq** `whisper-large-v3-turbo`) are also available. Includes **Silero VAD** speech detection, opt-in **Smart Turn v3.2** (Beta, ~16 MB CoreML download), opt-in **Voice ID** (`wespeaker_v2`, Beta, macOS 15+, ~8 MB, stores only a ~1 KB local fingerprint and zero raw audio), and opt-in **Speaker Echo Cancellation** (`LocalVQE`, Beta, macOS 14.2+, ~19 MB, cancels loud laptop-speaker media via Core Audio Process Tap).
- **Who it listens to:** While dormant, only direct address wakes Benson ("Benson, open ...", "Hey Benson"); a mention such as "the Benson team" does not. During the open-mic window a local check drops speech that reads as conversation with someone else. With Voice ID enrolled, open-mic commands, mid-task steering and spoken approvals must match your voice.
- **Spoken replies (optional, off by default):** The macOS system voice works with no download and speaks sentence by sentence as the reply streams. The standalone [Darian Voice](https://github.com/AustinAWay/Darian-Voice) binaries are an alternative for source builds (not bundled in git; place them in `Resources/Darian/` before running `./scripts/build_app.sh`).
- **Instant local commands and routines ($0):** Open and close apps or websites (reusing exact-host browser tabs), custom **`shortcuts.md`** voice routines, live voice scrolling, live dictation, YouTube seeking, window tiling, screen recording, and multi-step undo.
- **Native macOS UI and grounding:** A floating status pill (hidden from Benson's own screenshots) that names the action and a known app or site but never your words or screen text, with a voice-reactive orb, an error state, an open-mic indicator, and a position you can drag to the left, center or right. Warm glass chimes, a silent `Option + Space` Notch Command Bar, active watcher indicator, draining countdown bars on Undo and Confirm, live-streaming adaptive light/dark reply cards (safe inline Markdown, 1-click actions, recall/copy last reply from the menu bar, hover to pause, scroll long replies), stronger grounding (AX BFS + 2x Retina zoom), OCR-snapped semantic on-screen drawings, interactive step-by-step guides, optional **Launch at Login**, VoiceOver labels, and a keyless **Try Demo** preview.
- **Private and secure by default:**
  - Hardened **Local Privacy Shield** excludes password managers and custom blocked apps from ScreenCaptureKit, Accessibility, and OCR, and masks password fields, API keys, JWTs, PEM keys, SSNs, and credit cards locally before upload.
  - API keys are stored only in macOS Keychain.
  - Hardened OS-level **SafetyGate** blocks credential/system tampering, confirms destructive actions, pauses with a **Resume** button when you move your mouse, and includes instant hard-stop kill-switches (`"STOP"`, `Option + Esc`, or `Esc × 2`).
  - Listening pauses while the Mac is locked or the display is asleep.
- **Shared voice data:** Control words, wake and endpoint timings, localized stop/confirm/cancel words (Spanish, French, German, Italian, Portuguese, Dutch) and golden test vectors live in `Resources/Shared/*.json`, so the macOS and Windows apps can load the same data.
- **Hardened MCP server (`Benson --mcp`):** Drive macOS safely from Claude Code, Cursor, or Codex with `benson_*` tools (legacy `jarvis_*` aliases still accepted), covered by macOS PR CI.

## License

- **Benson:** [MIT License](LICENSE)
- **FluidAudio:** Apache License 2.0 (`Resources/LICENSES/FLUIDAUDIO-LICENSE.txt`)
- **Earlybird-29M / Moonshine:** MIT License (`Resources/LICENSES/EARLYBIRD-LICENSE.txt`)
- **Darian Voice / CMU Dict:** MIT + BSD-2-Clause (`Resources/LICENSES/DARIAN-LICENSE.txt`)
- Optional runtime-downloaded models (**Parakeet Ultra** CC-BY-4.0, **Silero VAD**, **Smart Turn v3.2** BSD-2-Clause, **wespeaker_v2** CC BY 4.0, **LocalVQE** Apache License 2.0) are fetched on demand to local Application Support storage and are not bundled in this repository.
