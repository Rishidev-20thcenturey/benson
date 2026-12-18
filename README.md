<p align="center">
  <img src="docs/icon.png" width="96" height="96" alt="Benson app icon" />
</p>

<h1 align="center">Benson for Windows</h1>

<p align="center">
  A native Windows 10/11 (x64 &amp; ARM64) voice and vision desktop agent built in C# / .NET 9 (WPF + Win32 + WinRT).<br/>
  Watches your screen when needed, listens 100% locally ($0 voice API fees), and controls your PC with your own API keys (BYOK).
</p>

<p align="center">
  <img src="docs/hud-states.png" width="560" alt="Benson Listening, Thinking, and Working status pills" />
</p>

> Ported directly from [kenveroworks/benson](https://github.com/kenveroworks/benson) (`v0.3`) as a standalone Windows-native repository. Bug reports and PRs are welcome.

## Features

- **Fast & low cost (BYOK):** Tuned for **Anthropic Claude Haiku 5.5** *(strongly recommended for accurate clicking; also works via OpenRouter as `anthropic/claude-haiku-5-5`)*. **Experimental** support for OpenAI Responses API (`gpt-6-luna`) and optional OpenAI-compatible endpoints (**Vercel DeepSeek 1k/s**, **Ollama**, **LM Studio**, **OpenRouter**). Non-Haiku models (especially Gemini via custom OpenAI-compatible endpoints) currently miss clicks more often; optional **Gemini Decision 2** (with multimodal WAV audio triage) and **TypeSafe Jev** are helpers only, not supported main brains yet. Includes SSE streaming tool-call execution, live-streaming replies, Turn-1 and 1h-TTL prompt caching with deterministic JSON key ordering, adaptive screenshot resolution (`1024px` routine, `1280px` for annotations, detail cues, crops, and dense IDE/terminal apps), and reasoning effort controls.
- **Hands-free local voice ($0) + persisted Voice Engine picker:**
  - **Earlybird-29M** bundled directly (`resources/Earlybird/`, ~17 MB, MIT) with a native C# SIMD Group-128 Q4/Q8 streaming decoder (zero Python required).
  - **Optional Parakeet TDT & Silero VAD** powered by **sherpa-onnx** (1-click opt-in downloads in Settings and Onboarding to `%LOCALAPPDATA%\Benson\Models`; nothing downloaded silently). Includes a picker for **English (v2)** (`~460 MB`, default for new English installs, strictly English-only for higher accuracy) and **Multilingual (v3)** (`~640 MB`, 25 languages, default for non-English installs). Downloading Parakeet also fetches Silero VAD when enabled and uncached.
  - **Improved STT accuracy:** Persisted Voice Engine picker in Settings, full-transcript Parakeet/cloud refinement (with >35% clipping guard), 99.5th-percentile AGC with `tanh` soft clipping (ignoring single-sample clicks/pops), Silero VAD chunk normalization and lowered `0.40` threshold, ring-buffer commit cursor clamping (preventing prior commands from bleeding into the next clip), continuous Earlybird gating during active commands, 140 ms push-to-talk key-up grace window, tuned silence holds (`460 ms` Earlybird / `480 ms` fallback for 4+ words), and expanded `"benson"` wake variants.
  - **Windows Speech** fallback when Earlybird assets are absent, plus opt-in **OpenAI** (`gpt-4o-mini-transcribe`) and **Groq** (`whisper-large-v3-turbo`) cloud refine with compact, privacy-safe context prompts (omitting blocked/system apps).
  - **Local voice replies:** Supports bundled native `darian-{pico,nano,clear}.exe` helpers (via `scripts/build_darian.ps1`) with automatic fallback to Windows OneCore / SAPI TTS.
- **Instant local commands ($0):** Open and close apps or websites (reusing exact-host browser tabs via CDP / UI Automation without hijacking subdomains), live voice scrolling (with taskbar/titlebar fallback to the active window), live dictation, push-to-talk smart dictation, YouTube seeking, in-page find, window tiling (left/right/maximize with DWM border compensation), dark mode toggle, media/volume/brightness keys, zero-token local screen watchers, screen recording (`.mp4` via `ffmpeg` if available, `.avi` MJPEG fallback), personal memory (`memory.md`), and multi-step undo (refocusing the original window before undoing typed text).
- **Native Windows UI:**
  - Floating top-center non-activating status pill with animated orb, fixed 1-word transcription-free status label (matching macOS), Guide Mode controls, 4s Undo chip, Background CDP Mini-PiP preview, confirmation popover, and temporary click-dodge.
  - Per-monitor click-through transparent HUD overlay with hand-drawn, OCR-snapped annotations, interactive step-by-step Guide Mode, Pre-Flight amber spotlight, custom lockstep cursor, and interactive adaptive light/dark streaming reply cards (placed outside annotations, hover to pause, scrollable body, Copy, and dismiss).
  - Pure-black Dynamic Island Command Bar (`Alt + Space`, always hidden from screen shares via `WDA_EXCLUDEFROMCAPTURE`) with mid-task steering mode and 30-entry `↑`/`↓` history.
  - System tray icon + docked dark Settings popover (`444×600`) with **Launch at Login** toggle and keyless offline **Try Demo** preview.
- **Private & secure by default:**
  - **Local Privacy Shield** hides Benson overlays (`WDA_EXCLUDEFROMCAPTURE` toggle) and masks password managers (`1Password`, `Bitwarden`, `KeePass`, `KeePassXC`, `Dashlane`, `LastPass`, `Proton Pass`, `Signal`, `Windows Security`) and custom blocked apps, plus password fields and OCR-detected API keys, JWTs, PEM keys, SSNs, and Luhn credit cards locally before upload.
  - API keys are stored only in **Windows Credential Manager** (`CRED_TYPE_GENERIC` under `com.kenveroworks.benson.byok/*`).
  - OS-layer **SafetyGate** hard-blocks credential/DPAPI/SAM/SSH/AWS/self-tampering commands and UAC dialogs, confirms destructive actions (voice or button, 15s timeout, session allowlist), and includes instant kill-switches (`"STOP"`, `Alt + Esc`, `Esc × 2`, or moving your mouse).
- **Built-in MCP server (`Benson.exe --mcp`):** Drive Windows safely over JSON-RPC 2.0 stdio (`2024-11-05`, `benson-windows`) from Claude Code, Cursor, or Codex using `benson_*` tools (legacy `jarvis_*` aliases remain accepted).
- **Reliability & release packaging (`v0.3`):** Decoupled screen recording cancellation token, `CancellationTokenSource` and usage-tracking concurrency hardening, `IAsyncDisposable` Silero VAD shutdown, `SeekExactTens` boundary fix, tightened `.gitignore`, and automated self-contained `win-x64` / `win-arm64` GitHub Release zip builds (with `SHA256SUMS.txt` and MCP stdio smoke test).

## Keyboard Shortcuts (Windows)

| Action | Default | Configurable in Settings |
|---|---|---|
| Command Bar (type / steer) | `Alt + Space` | `Alt + Space`, `Ctrl + Shift + Space`, `Ctrl + Space`, `Alt + J` |
| Emergency Stop / Abort | `Alt + Esc` or `Esc × 2` | `Alt + Esc`, `Ctrl + Esc`, `Esc × 2 only` |
| Push-to-Talk | `Off` | `Right Ctrl + Alt`, `Right Alt`, `F13 / Copilot Key` |

## Build & Run (Windows 10/11)

Requires [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0) on Windows 10 (19041+) or Windows 11 to build from source. Prebuilt self-contained `win-x64` and `win-arm64` release zips (with `SHA256SUMS.txt`) are also attached on [GitHub Releases](https://github.com/kenveroworks/benson-windows/releases).

```powershell
# Run core unit tests (also runs on macOS/Linux)
dotnet test src/Benson.Tests/Benson.Tests.csproj

# Optional: compile native Darian TTS helpers at a pinned 40-char commit SHA (requires C++17 toolchain or CMake)
./scripts/build_darian.ps1 -CommitSha <40-char-commit-sha>

# Build single-file self-contained Benson.exe (win-x64 or win-arm64)
./scripts/build.ps1 -Runtime win-x64

# Run
.\dist\Benson-win-x64\Benson.exe
```

## Architecture

- `src/Benson.Core` (`net9.0`): Cross-platform core: Earlybird-29M SIMD streaming decoder, Wake/STT controller, Privacy Shield, SafetyGate, Anthropic/OpenAI/Custom/Jev/Gemini Decision clients, SSE streaming action scanner, SSRF-hardened web search, 30-turn orchestrator, Tier-0 local commands, ActionJournal, memory store, watcher, Guide Mode, and MCP server.
- `src/Benson.Windows` (`net9.0-windows10.0.19041.0`): Native Windows backend & programmatic WPF UI: Win32 P/Invoke, Credential Manager, UI Automation, `SendInput` + `WH_KEYBOARD_LL`/`WH_MOUSE_LL` hooks, dynamic-FPS screen capture + `Windows.Media.Ocr` + WASAPI loopback audio ear, screen recorder, PowerShell/CDP/UIA browser tools, WASAPI capture, `sherpa-onnx` Parakeet + Silero VAD, Darian/OneCore/SAPI TTS, and all floating overlays.
- `src/Benson.Tests` (`net9.0`): NUnit test suite covering security, privacy redaction, LLM clients, streaming scanners, Earlybird-29M real-weight smoke test, STT accuracy helpers, wake word & voice parsers, vision math, browser helpers, orchestrator logic, and MCP protocol.

## License

- **Benson:** [MIT License](LICENSE)
- **Earlybird-29M / Moonshine:** MIT License (`resources/LICENSES/EARLYBIRD-LICENSE.txt`)
- **Darian Voice / CMU Dict:** MIT + BSD-2-Clause (`resources/LICENSES/DARIAN-LICENSE.txt`)
- **sherpa-onnx:** Apache License 2.0 (`resources/LICENSES/SHERPA-ONNX-LICENSE.txt`)
- **NAudio:** MIT License (`resources/LICENSES/NAUDIO-LICENSE.txt`)
