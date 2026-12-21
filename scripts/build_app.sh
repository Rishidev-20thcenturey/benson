#!/bin/zsh
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "$0")/.." && pwd)"
APP_NAME="Benson"
SWIFT_EXEC_NAME="Jarvis"
APP_DIR="${ROOT_DIR}/build/${APP_NAME}.app"
CONTENTS_DIR="${APP_DIR}/Contents"
MACOS_DIR="${CONTENTS_DIR}/MacOS"
ENTITLEMENTS_PATH="${ROOT_DIR}/Resources/Jarvis.entitlements"

RAW_VERSION="${1:-${BENSON_VERSION:-}}"
if [[ -z "${RAW_VERSION}" && "${GITHUB_REF_NAME:-}" == v[0-9]* ]]; then
  RAW_VERSION="${GITHUB_REF_NAME#v}"
fi
BUNDLE_SHORT_VERSION="${RAW_VERSION#v}"
BUNDLE_SHORT_VERSION="${BUNDLE_SHORT_VERSION:-0.5.11}"
BUNDLE_VERSION="${2:-${BENSON_BUILD_NUMBER:-${GITHUB_RUN_NUMBER:-15}}}"

echo "Building ${APP_NAME} ${BUNDLE_SHORT_VERSION} (${BUNDLE_VERSION}) (release, Apple Silicon)..."
cd "${ROOT_DIR}"
BUILD_SCRATCH="${BENSON_BUILD_PATH:-${JARVIS_BUILD_PATH:-${ROOT_DIR}/.build}}"
SWIFT_EXTRA_ARGS=()
if [[ "${JARVIS_DISABLE_SPM_SANDBOX:-0}" == "1" ]]; then
  SPM_CACHE="${BUILD_SCRATCH}/spm-cache"
  mkdir -p "${SPM_CACHE}"
  chmod 700 "${SPM_CACHE}"
  SWIFT_EXTRA_ARGS+=(--disable-sandbox --cache-path "${SPM_CACHE}")
fi
swift build -c release --scratch-path "${BUILD_SCRATCH}" "${SWIFT_EXTRA_ARGS[@]}"

BIN_PATH="${BUILD_SCRATCH}/release/${SWIFT_EXEC_NAME}"
if [[ ! -f "${BIN_PATH}" ]]; then
  echo "Release binary not found at ${BIN_PATH}" >&2
  exit 1
fi

rm -rf "${APP_DIR}"
mkdir -p "${MACOS_DIR}" "${CONTENTS_DIR}/Resources"
cp "${BIN_PATH}" "${MACOS_DIR}/${APP_NAME}"
chmod +x "${MACOS_DIR}/${APP_NAME}"

# Copy macOS AppIcon.icns so Jarvis has a crisp native icon in Accessibility, Dock & Finder
if [[ -f "${ROOT_DIR}/Resources/AppIcon.icns" ]]; then
  cp "${ROOT_DIR}/Resources/AppIcon.icns" "${CONTENTS_DIR}/Resources/AppIcon.icns"
fi

# Bundle third-party license notices (MIT, Apache 2.0, BSD-2-Clause)
if [[ -d "${ROOT_DIR}/Resources/LICENSES" ]]; then
  mkdir -p "${CONTENTS_DIR}/Resources/LICENSES"
  cp -R "${ROOT_DIR}/Resources/LICENSES/." "${CONTENTS_DIR}/Resources/LICENSES/"
fi

# Bundle zero-Python native Earlybird-29M weights & tokenizer (~17.6 MB, MIT) if staged
if [[ -f "${ROOT_DIR}/Resources/Earlybird/earlybird.safetensors" ]]; then
  mkdir -p "${CONTENTS_DIR}/Resources/Earlybird"
  cp "${ROOT_DIR}/Resources/Earlybird/earlybird.safetensors" "${CONTENTS_DIR}/Resources/Earlybird/"
  cp "${ROOT_DIR}/Resources/Earlybird/config.json" "${CONTENTS_DIR}/Resources/Earlybird/"
  cp "${ROOT_DIR}/Resources/Earlybird/tokenizer.json" "${CONTENTS_DIR}/Resources/Earlybird/"
fi

# Bundle the shared voice data (control words, wake and endpoint constants, golden vectors).
# The app falls back to its built-in copy if these are missing, so this never blocks a build.
if [[ -d "${ROOT_DIR}/Resources/Shared" ]]; then
  mkdir -p "${CONTENTS_DIR}/Resources/Shared"
  cp "${ROOT_DIR}/Resources/Shared/"*.json "${CONTENTS_DIR}/Resources/Shared/"
fi

# Bundle standalone zero-Python Darian voice binaries (pico / nano / clear) if staged inside repo Resources/Darian
HELPERS_DIR="${CONTENTS_DIR}/Helpers"
mkdir -p "${HELPERS_DIR}"
for tier in pico nano clear; do
  if [[ -x "${ROOT_DIR}/Resources/Darian/darian-${tier}" ]]; then
    cp "${ROOT_DIR}/Resources/Darian/darian-${tier}" "${HELPERS_DIR}/darian-${tier}"
    chmod +x "${HELPERS_DIR}/darian-${tier}"
  fi
done

# Optional local click model runtime: llama-server built from a pinned llama.cpp release
# (scripts/build_llama_server.sh, cached in Vendor/llama.cpp). Without it the app works as before and
# Settings says the runtime is not included. CI builds (CI=true) and BENSON_REQUIRE_LLAMA_SERVER=1 fail
# instead, so a release never ships without it by accident. BENSON_SKIP_LLAMA_SERVER=1 leaves it out.
REQUIRE_LLAMA_SERVER="${BENSON_REQUIRE_LLAMA_SERVER:-${CI:+1}}"
if [[ "${BENSON_SKIP_LLAMA_SERVER:-0}" != "1" ]]; then
  LLAMA_SERVER_BIN=""
  if zsh "${ROOT_DIR}/scripts/build_llama_server.sh"; then
    LLAMA_SERVER_BIN="$(zsh "${ROOT_DIR}/scripts/build_llama_server.sh" --print)"
  fi
  if [[ -n "${LLAMA_SERVER_BIN}" && -x "${LLAMA_SERVER_BIN}" ]]; then
    cp "${LLAMA_SERVER_BIN}" "${HELPERS_DIR}/llama-server"
    chmod 755 "${HELPERS_DIR}/llama-server"
    if [[ -d "$(dirname "${LLAMA_SERVER_BIN}")/licenses" ]]; then
      mkdir -p "${CONTENTS_DIR}/Resources/LICENSES/llama.cpp"
      cp "$(dirname "${LLAMA_SERVER_BIN}")/licenses/"* "${CONTENTS_DIR}/Resources/LICENSES/llama.cpp/"
    fi
  elif [[ "${REQUIRE_LLAMA_SERVER}" == "1" ]]; then
    echo "error: llama-server could not be built, and this build requires it." >&2
    exit 1
  else
    echo "warning: llama-server could not be built; the local click model is unavailable in this build." >&2
  fi
fi

cat > "${CONTENTS_DIR}/Info.plist" << EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleDevelopmentRegion</key>
  <string>en</string>
  <key>CFBundleExecutable</key>
  <string>Benson</string>
  <key>CFBundleIconFile</key>
  <string>AppIcon</string>
  <key>CFBundleIdentifier</key>
  <string>com.kenveroworks.benson</string>
  <key>CFBundleInfoDictionaryVersion</key>
  <string>6.0</string>
  <key>CFBundleName</key>
  <string>Benson</string>
  <key>CFBundlePackageType</key>
  <string>APPL</string>
  <key>CFBundleShortVersionString</key>
  <string>${BUNDLE_SHORT_VERSION}</string>
  <key>CFBundleVersion</key>
  <string>${BUNDLE_VERSION}</string>
  <key>LSMinimumSystemVersion</key>
  <string>14.0</string>
  <key>LSUIElement</key>
  <true/>
  <key>NSMicrophoneUsageDescription</key>
  <string>Benson listens for your wake word and voice commands.</string>
  <key>NSSpeechRecognitionUsageDescription</key>
  <string>Benson uses on-device speech recognition for wake word and command transcription.</string>
  <key>NSAppleEventsUsageDescription</key>
  <string>Benson uses AppleScript to control macOS apps and reuse browser tabs quickly without clicking.</string>
  <key>NSScreenCaptureUsageDescription</key>
  <string>Benson captures screen frames only when needed to see visual UIs and perform on-device OCR.</string>
  <key>NSAudioCaptureUsageDescription</key>
  <string>Benson optionally listens to laptop speaker output only to cancel media echo from your microphone.</string>
</dict>
</plist>
EOF

SIGN_IDENTITY="${BENSON_SIGN_IDENTITY:-${JARVIS_SIGN_IDENTITY:-}}"
if [[ -z "${SIGN_IDENTITY}" ]]; then
  DEV_ID="$(security find-identity -v -p codesigning 2>/dev/null | grep -m1 "Developer ID Application:" | sed -E 's/.*"([^"]+)".*/\1/' || true)"
  if [[ -n "${DEV_ID}" ]]; then
    SIGN_IDENTITY="${DEV_ID}"
  elif security find-identity -v -p codesigning 2>/dev/null | grep -q "Benson Local Dev"; then
    SIGN_IDENTITY="Benson Local Dev"
  elif security find-identity -v -p codesigning 2>/dev/null | grep -q "Jarvis Local Dev"; then
    SIGN_IDENTITY="Jarvis Local Dev"
  else
    SIGN_IDENTITY="-"
  fi
fi

if [[ "${SIGN_IDENTITY}" == "-" ]]; then
  echo "Signing with identity: - (ad-hoc, Hardened Runtime)"
  SIGN_ARGS=(--force --options runtime --sign "-")
  HELPER_SIGN_ARGS=(--force --options runtime --sign "-")
else
  echo "Signing with identity: ${SIGN_IDENTITY} (Hardened Runtime)"
  SIGN_ARGS=(--force --options runtime --sign "${SIGN_IDENTITY}")
  HELPER_SIGN_ARGS=(--force --options runtime --sign "${SIGN_IDENTITY}")
  if [[ "${SIGN_IDENTITY}" == "Developer ID Application:"* ]]; then
    SIGN_ARGS+=(--timestamp)
    HELPER_SIGN_ARGS+=(--timestamp)
  fi
fi
if [[ -f "${ENTITLEMENTS_PATH}" ]]; then
  SIGN_ARGS+=(--entitlements "${ENTITLEMENTS_PATH}")
fi

# Sign nested helper binaries FIRST (required for Hardened Runtime & Gatekeeper verification), with the
# same identity as the app. llama-server needs no entitlements.
for helper in "${HELPERS_DIR}"/darian-*(N) "${HELPERS_DIR}"/llama-server(N); do
  codesign "${HELPER_SIGN_ARGS[@]}" "${helper}"
done

codesign "${SIGN_ARGS[@]}" "${APP_DIR}"

# Verify the seal. A self-signed release certificate (scripts/make_signing_cert.sh) can be reported
# as "not trusted" on a machine that has never seen it, even though the signature is intact and the
# designated requirement is stable. Only that one finding is tolerated, and only when the caller
# asks for it (the release workflow does, after probing the certificate).
VERIFY_LOG="$(mktemp "${TMPDIR:-/tmp}/benson-verify.XXXXXX")"
if ! codesign --verify --strict --deep "${APP_DIR}" > "${VERIFY_LOG}" 2>&1; then
  if [[ "${BENSON_ALLOW_UNTRUSTED_SIGNER:-0}" == "1" && "${SIGN_IDENTITY}" != "-" ]] \
     && grep -q "CSSMERR_TP_NOT_TRUSTED" "${VERIFY_LOG}"; then
    echo "warning: signature is intact, but the signing certificate is not trusted on this machine."
  else
    cat "${VERIFY_LOG}" >&2
    rm -f "${VERIFY_LOG}"
    echo "Signature verification failed for ${APP_DIR}" >&2
    exit 1
  fi
fi
rm -f "${VERIFY_LOG}"

echo "Built & verified: ${APP_DIR}"
ls -lh "${MACOS_DIR}/${APP_NAME}"
