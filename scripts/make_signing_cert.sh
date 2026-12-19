#!/bin/zsh
# Creates a self-signed code-signing certificate for Benson release builds.
#
# Why: ad-hoc signed builds get a new code identity on every release, so macOS forgets the
# Accessibility, Screen Recording and Keychain grants after each update. Signing every release
# with the SAME certificate keeps the app's designated requirement stable, so those grants
# survive updates.
#
# What this is NOT: it is not an Apple Developer ID and not notarization. Gatekeeper still warns
# on first launch ("Open Anyway"). It only stops permissions from breaking on every update.
#
# Run this once, on your own Mac, and keep the output private:
#
#   ./scripts/make_signing_cert.sh "Benson Release Signing" [output-directory]
#
# The output directory defaults to ~/benson-signing and must be outside any git repository.
# Never commit these files, and never create a second certificate for the same app: a new
# certificate is a new identity, and every user would have to grant permissions again.
set -euo pipefail

usage() {
  cat >&2 << 'USAGE'
Usage: scripts/make_signing_cert.sh "<certificate name>" [output-directory]

  <certificate name>   Shown by codesign as the signing identity, for example
                       "Benson Release Signing". Letters, digits, spaces, dots,
                       dashes and underscores only.
  [output-directory]   Where to write the files (default: ~/benson-signing).
                       Must be outside any git repository.

Environment:
  BENSON_SIGN_CERT_DAYS       Validity in days (default 7300, about 20 years).
  BENSON_SIGN_P12_PASSWORD    Password for the .p12 (default: a random one is generated).
USAGE
  exit 2
}

NAME="${1:-}"
if [[ -z "${NAME}" || "${NAME}" == "-h" || "${NAME}" == "--help" ]]; then
  usage
fi
OUT_DIR="${2:-${HOME}/benson-signing}"
DAYS="${BENSON_SIGN_CERT_DAYS:-7300}"

if [[ ! "${NAME}" =~ '^[A-Za-z0-9][A-Za-z0-9 ._-]{2,63}$' ]]; then
  echo "error: the certificate name must be 3 to 64 characters: letters, digits, spaces, dots, dashes, underscores." >&2
  exit 2
fi
case "${NAME}" in
  "Developer ID"*|"Apple "*|"Mac Developer"*|"3rd Party Mac"*)
    echo "error: pick a name that cannot be mistaken for an Apple-issued identity." >&2
    exit 2
    ;;
esac
if [[ ! "${DAYS}" =~ '^[0-9]+$' ]] || (( DAYS < 365 || DAYS > 9125 )); then
  echo "error: BENSON_SIGN_CERT_DAYS must be between 365 and 9125." >&2
  exit 2
fi

OPENSSL="/usr/bin/openssl"
if [[ ! -x "${OPENSSL}" ]]; then
  echo "error: ${OPENSSL} not found. This script uses the openssl that ships with macOS." >&2
  exit 1
fi

# Refuse to write key material anywhere git could pick it up.
CHECK_DIR="${OUT_DIR}"
while [[ ! -d "${CHECK_DIR}" ]]; do
  NEXT_DIR="$(dirname "${CHECK_DIR}")"
  if [[ "${NEXT_DIR}" == "${CHECK_DIR}" ]]; then
    break
  fi
  CHECK_DIR="${NEXT_DIR}"
done
if [[ -d "${CHECK_DIR}" ]] && git -C "${CHECK_DIR}" rev-parse --git-dir > /dev/null 2>&1; then
  echo "error: ${OUT_DIR} is inside a git repository. Choose a directory outside any repository." >&2
  exit 1
fi

umask 077
mkdir -p "${OUT_DIR}"
chmod 700 "${OUT_DIR}"

P12_PATH="${OUT_DIR}/benson-signing.p12"
B64_PATH="${OUT_DIR}/benson-signing.p12.base64"
PASS_PATH="${OUT_DIR}/benson-signing.p12.password"
CERT_PATH="${OUT_DIR}/benson-signing-cert.pem"

# Replacing the certificate changes the app's identity for every user. Make that a deliberate act.
for existing in "${P12_PATH}" "${B64_PATH}" "${PASS_PATH}" "${CERT_PATH}"; do
  if [[ -e "${existing}" ]]; then
    echo "error: ${existing} already exists." >&2
    echo "       A new certificate is a new identity: every user would have to grant permissions again." >&2
    echo "       If that is really what you want, move the old files away first." >&2
    exit 1
  fi
done

WORK_DIR="$(mktemp -d "${TMPDIR:-/tmp}/benson-signing.XXXXXX")"
cleanup() {
  rm -rf "${WORK_DIR}"
}
trap cleanup EXIT

cat > "${WORK_DIR}/cert.cnf" << EOF
[ req ]
distinguished_name = dn
x509_extensions = codesign_ext
prompt = no

[ dn ]
CN = ${NAME}

[ codesign_ext ]
basicConstraints = critical, CA:false
keyUsage = critical, digitalSignature
extendedKeyUsage = critical, codeSigning
subjectKeyIdentifier = hash
EOF

echo "Creating a self-signed code-signing certificate \"${NAME}\" (valid ${DAYS} days)..."
"${OPENSSL}" req -x509 -newkey rsa:2048 -sha256 -nodes \
  -days "${DAYS}" \
  -config "${WORK_DIR}/cert.cnf" \
  -keyout "${WORK_DIR}/key.pem" \
  -out "${CERT_PATH}" 2> "${WORK_DIR}/req.log" || {
    cat "${WORK_DIR}/req.log" >&2
    echo "error: openssl could not create the certificate." >&2
    exit 1
  }

if [[ -n "${BENSON_SIGN_P12_PASSWORD:-}" ]]; then
  P12_PASSWORD="${BENSON_SIGN_P12_PASSWORD}"
else
  P12_PASSWORD="$("${OPENSSL}" rand -hex 24)"
fi

# macOS `security import` only reads the older PKCS#12 encryption. LibreSSL (what macOS ships)
# writes that by default; OpenSSL 3 needs to be told.
P12_COMPAT_ARGS=()
if "${OPENSSL}" version | grep -q '^OpenSSL 3'; then
  P12_COMPAT_ARGS=(-certpbe PBE-SHA1-3DES -keypbe PBE-SHA1-3DES -macalg sha1)
fi

# The password goes through the environment, never the command line, so it does not show in `ps`.
BENSON_P12_PASS_ENV="${P12_PASSWORD}" "${OPENSSL}" pkcs12 -export \
  -inkey "${WORK_DIR}/key.pem" \
  -in "${CERT_PATH}" \
  -name "${NAME}" \
  -out "${P12_PATH}" \
  -passout env:BENSON_P12_PASS_ENV \
  "${P12_COMPAT_ARGS[@]}"

/usr/bin/base64 < "${P12_PATH}" | tr -d '\n' > "${B64_PATH}"
printf '%s' "${P12_PASSWORD}" > "${PASS_PATH}"
chmod 600 "${P12_PATH}" "${B64_PATH}" "${PASS_PATH}" "${CERT_PATH}"

# The designated requirement of every signed build will name this hash.
LEAF_SHA1="$("${OPENSSL}" x509 -in "${CERT_PATH}" -noout -fingerprint -sha1 | sed -e 's/^.*=//' -e 's/://g' | tr 'A-F' 'a-f')"

cat << EOF

Done. Files (keep them private, never commit them):
  ${P12_PATH}            certificate and private key
  ${B64_PATH}     the same file, base64 on one line
  ${PASS_PATH}   the .p12 password
  ${CERT_PATH}       public certificate only

Add three repository secrets on GitHub (Settings > Secrets and variables > Actions):
  BENSON_SIGN_P12_BASE64     contents of ${B64_PATH}
  BENSON_SIGN_P12_PASSWORD   contents of ${PASS_PATH}
  BENSON_SIGN_IDENTITY       ${NAME}

Copy a value without printing it:
  pbcopy < "${B64_PATH}"
  pbcopy < "${PASS_PATH}"

Every release signed with this certificate should print this designated requirement:
  identifier "com.kenveroworks.benson" and certificate leaf = H"${LEAF_SHA1}"

To sign local builds with the same identity (so local and release builds share permissions):
  security import "${P12_PATH}" -k ~/Library/Keychains/login.keychain-db -P "\$(cat "${PASS_PATH}")" -T /usr/bin/codesign
  security add-trusted-cert -r trustRoot -p codeSign -k ~/Library/Keychains/login.keychain-db "${CERT_PATH}"
  BENSON_SIGN_IDENTITY="${NAME}" ./scripts/build_app.sh
The second line asks for your login password. It is required: codesign answers "no identity found"
for a self-signed certificate until it is trusted for code signing on the Mac doing the signing.

Back these files up somewhere safe. If they are lost, the next release needs a new certificate
and every user has to grant Accessibility and Screen Recording again.
EOF
