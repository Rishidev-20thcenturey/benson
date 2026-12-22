# Benson Mobile for Android

This is a small, touch-friendly Android chat companion for Benson. It is a separate mobile client, not a port of the desktop screen-control agent: Android Mobile has **no screen capture, accessibility service, device-control, or background microphone access**. It sends typed messages (or dictated text) to an OpenAI-compatible chat-completions endpoint and displays the answer. Voice input uses the speech-recognition service available on the device; voice replies use Android text-to-speech.

## Install / use

1. Build and install the debug APK from Android Studio, or download the `benson-mobile-debug-apk` artifact from the Android Mobile workflow after it completes.
2. Open **Settings** in the app. Enter an HTTPS OpenAI-compatible base URL, model ID, and API key. The default URL is `https://api.openai.com/v1` and the default model is `gpt-4o-mini`; both are editable.
3. Chat by typing or tapping the microphone. The first voice-input use asks for microphone permission.

The key is encrypted with AES-GCM and an Android Keystore key. It is not included in chat data or logs and is sent only in the HTTPS Authorization header to the configured endpoint. Do not point it at an endpoint you do not trust. The app keeps the current conversation in memory only; it is not stored to disk. Use **New chat** to clear it sooner. Provider requests contain the system message and conversation turns needed to answer. AI output may be inaccurate.

## Build

Requirements: JDK 17 and Android SDK Platform 35 / Build Tools installed (Android Studio installs these), or Android SDK installed and `ANDROID_HOME` configured.

```sh
cd android
gradle assembleDebug
# APK: app/build/outputs/apk/debug/app-debug.apk
```

The GitHub Actions workflow `android-ci.yml` builds and uploads this installable debug APK for pushes and pull requests touching the Android project. It is not Play Store signed. A production release needs a maintainer-owned signing key and a separate release-signing setup.
