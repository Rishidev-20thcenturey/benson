# Benson Mobile for Android

Benson Mobile is an Android port of Benson, not a desktop binary repackaged as an APK. Its observe-plan-act-verify loop now ports the desktop `TurnBudgetPolicy`: a 30-turn task budget with ten-turn extensions only for distinct progress, capped at 60; each model turn is still limited to three Android actions. It uses Android screen sharing and Accessibility to inspect and act on the device. The provider client supports the Anthropic Messages API plus OpenAI-compatible endpoints (including OpenAI, Gemini, OpenRouter, and custom OpenAI-compatible endpoints); Android supports opening apps and HTTPS links, tapping visible controls or normalized coordinates, typing ordinary text into non-password fields, scrolling, Back/Home/Recents, spoken input, and spoken replies. The existing desktop implementation remains the feature specification; Android system APIs require native adapters, and this is still a partial port rather than full feature parity.

Android cannot provide a byte-for-byte port of the desktop product. It does not run AppleScript or shell commands, cannot use macOS/Windows/Linux window or keychain APIs, and cannot keep desktop-style passive listening in the background. Android gates screen capture behind a system consent prompt for each session; Accessibility must be explicitly enabled in Settings. UI elements and protected system surfaces that Android does not expose may be unavailable.

## Install / use

1. Build and install the debug APK from Android Studio, or download the `benson-mobile-debug-apk` artifact from the Android Mobile workflow after it completes.
2. In **Settings**, enter an HTTPS OpenAI-compatible base URL, model ID, and API key. Defaults are `https://api.openai.com/v1` and `gpt-4o-mini`; both are editable. For Gemini's OpenAI-compatible API, use base URL `https://generativelanguage.googleapis.com/v1beta/openai`, your Gemini API key, and a model ID enabled for your account (check Google AI Studio). For Anthropic Messages, use `https://api.anthropic.com/v1`; OpenRouter can use `https://openrouter.ai/api/v1`. Choose a model/endpoint that accepts image input for screen-aware tasks.
3. Tap **Enable control** and enable Benson Mobile under Android Accessibility settings.
4. Tap **Share screen** and approve Android's system capture dialog. Android then displays a persistent screen-sharing notification; tap Stop there or in the app when finished.
5. Ask Benson to help with the screen. Use typing or tap the microphone for dictated input.

The app explains that screen images and visible accessibility text are sent to the configured provider before asking Android to share the screen. Password fields exposed by Android are omitted from the accessibility text and blacked out in screenshots; known password-manager, authenticator and wallet apps are blocked. The API key is encrypted with AES-GCM and an Android Keystore key, and is sent only in the HTTPS Authorization header to the endpoint you chose. Chat history is memory-only. Use **New chat** to clear it sooner. Review each action; high-impact actions and coordinate-only taps ask for approval. Never use an untrusted API endpoint. AI output may be inaccurate, and mobile app actions are inherently more limited than the desktop builds.

## Build

Requirements: JDK 17 and Android SDK Platform 35 / Build Tools installed (Android Studio installs these), or Android SDK installed and `ANDROID_HOME` configured.

```sh
cd android
gradle assembleDebug
# APK: app/build/outputs/apk/debug/app-debug.apk
```

The GitHub Actions workflow `android-ci.yml` builds and uploads this installable debug APK for pushes and pull requests touching the Android project. It is not Play Store signed. A production release needs a maintainer-owned signing key and a separate release-signing setup.
