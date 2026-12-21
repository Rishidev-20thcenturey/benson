#!/bin/zsh
# Builds llama-server for the optional local click model from a pinned llama.cpp release.
#
# Source: https://github.com/ggml-org/llama.cpp only, the source archive of the tag below (the
# same commit Homebrew ships as llama.cpp 1.2.0). The archive is refused unless its SHA-256 is
# exactly the pinned one. The result is one self-contained arm64 binary (static ggml and llama,
# Metal shaders embedded, no curl) that depends only on system frameworks. It is cached in
# Vendor/llama.cpp/<tag>/ (gitignored), so later app builds reuse it.
#
# To move to a newer release, change all three values together: the tag, its commit (for the
# record) and the SHA-256 of https://github.com/ggml-org/llama.cpp/archive/refs/tags/<tag>.tar.gz.
#
# Usage: scripts/build_llama_server.sh            builds if the cache is missing or stale
#        scripts/build_llama_server.sh --print    prints the cached binary path (empty if none)
set -euo pipefail

LLAMA_CPP_REPO="https://github.com/ggml-org/llama.cpp"
LLAMA_CPP_TAG="b13368"
LLAMA_CPP_COMMIT="7b923e60af99239b876f33c192b736623ab573cf"
LLAMA_CPP_ARCHIVE_SHA256="81e1232e7d10e175aeb1fcde4457c8f560475883c227639f18e7a7d995039f19"

ROOT_DIR="$(cd "$(dirname "$0")/.." && pwd)"
OUT_DIR="${ROOT_DIR}/Vendor/llama.cpp/${LLAMA_CPP_TAG}"
OUT_BIN="${OUT_DIR}/llama-server"
STAMP="${OUT_DIR}/COMMIT"

is_cached() {
  [[ -x "${OUT_BIN}" && -f "${STAMP}" && "$(cat "${STAMP}")" == "${LLAMA_CPP_COMMIT}" ]]
}

if [[ "${1:-}" == "--print" ]]; then
  if is_cached; then echo "${OUT_BIN}"; fi
  exit 0
fi

if is_cached; then
  echo "llama-server ${LLAMA_CPP_TAG} already built: ${OUT_BIN}"
  exit 0
fi

for tool in curl cmake shasum tar; do
  if ! command -v "${tool}" > /dev/null 2>&1; then
    echo "error: ${tool} is needed to build llama-server (brew install ${tool})." >&2
    exit 1
  fi
done

WORK_DIR="${ROOT_DIR}/Vendor/llama.cpp/.work-${LLAMA_CPP_TAG}"
ARCHIVE="${WORK_DIR}/llama.cpp-${LLAMA_CPP_TAG}.tar.gz"
SRC_DIR="${WORK_DIR}/llama.cpp-${LLAMA_CPP_TAG}"
BUILD_DIR="${WORK_DIR}/build"
rm -rf "${WORK_DIR}"
mkdir -p "${WORK_DIR}"

echo "Fetching llama.cpp ${LLAMA_CPP_TAG} (${LLAMA_CPP_COMMIT}) from ${LLAMA_CPP_REPO}..."
curl -fsSL --retry 3 --proto '=https' -o "${ARCHIVE}" "${LLAMA_CPP_REPO}/archive/refs/tags/${LLAMA_CPP_TAG}.tar.gz"
GOT_SHA="$(shasum -a 256 "${ARCHIVE}" | awk '{print $1}')"
if [[ "${GOT_SHA}" != "${LLAMA_CPP_ARCHIVE_SHA256}" ]]; then
  echo "error: llama.cpp ${LLAMA_CPP_TAG} archive SHA-256 is ${GOT_SHA}, expected ${LLAMA_CPP_ARCHIVE_SHA256}. Refusing to build." >&2
  exit 1
fi
# Git metadata files are not needed to build (and some sandboxes refuse to write them).
tar -xzf "${ARCHIVE}" -C "${WORK_DIR}" --exclude "*/.gitmodules" --exclude "*/.gitignore" --exclude "*/.gitattributes" --exclude "*/.github"
if [[ ! -f "${SRC_DIR}/CMakeLists.txt" ]]; then
  echo "error: unexpected archive layout (no ${SRC_DIR}/CMakeLists.txt)." >&2
  exit 1
fi

echo "Configuring..."
# The source sits inside the Benson checkout: keep llama.cpp's build-info step from reading
# Benson's git history, and record the real release number and commit instead.
export GIT_CEILING_DIRECTORIES="${WORK_DIR}"
cmake -S "${SRC_DIR}" -B "${BUILD_DIR}" \
  -DCMAKE_BUILD_TYPE=Release \
  -DLLAMA_BUILD_IS_DEV=OFF \
  -DLLAMA_BUILD_NUMBER="${LLAMA_CPP_TAG#b}" \
  -DLLAMA_BUILD_COMMIT="${LLAMA_CPP_COMMIT[1,9]}" \
  -DCMAKE_OSX_ARCHITECTURES=arm64 \
  -DCMAKE_OSX_DEPLOYMENT_TARGET=14.0 \
  -DBUILD_SHARED_LIBS=OFF \
  -DGGML_NATIVE=OFF \
  -DGGML_METAL=ON \
  -DGGML_METAL_EMBED_LIBRARY=ON \
  -DGGML_BLAS=OFF \
  -DGGML_OPENMP=OFF \
  -DLLAMA_CURL=OFF \
  -DLLAMA_OPENSSL=OFF \
  -DLLAMA_BUILD_TESTS=OFF \
  -DLLAMA_BUILD_EXAMPLES=OFF \
  -DLLAMA_BUILD_TOOLS=ON \
  -DLLAMA_BUILD_SERVER=ON \
  > "${WORK_DIR}/configure.log" 2>&1 || { cat "${WORK_DIR}/configure.log" >&2; exit 1; }

echo "Building llama-server (this takes a few minutes the first time)..."
JOBS="$(sysctl -n hw.ncpu 2>/dev/null || echo 4)"
cmake --build "${BUILD_DIR}" --config Release --target llama-server -j "${JOBS}" \
  > "${WORK_DIR}/build.log" 2>&1 || { tail -50 "${WORK_DIR}/build.log" >&2; exit 1; }

BUILT="${BUILD_DIR}/bin/llama-server"
if [[ ! -x "${BUILT}" ]]; then
  echo "error: build finished but ${BUILT} is missing." >&2
  exit 1
fi

# Refuse a binary that links anything outside the system (a stray Homebrew dylib would break on
# other Macs).
if otool -L "${BUILT}" | tail -n +2 | grep -v -E '^\s+(/System/Library/|/usr/lib/)' | grep -q .; then
  otool -L "${BUILT}" >&2
  echo "error: llama-server links a library outside /System and /usr/lib." >&2
  exit 1
fi

mkdir -p "${OUT_DIR}"
cp "${BUILT}" "${OUT_BIN}"
chmod 755 "${OUT_BIN}"
strip -x "${OUT_BIN}" 2> /dev/null || true

# Licence texts that must ship with the binary (llama.cpp is MIT; vendored parts carry their own).
rm -rf "${OUT_DIR}/licenses"
mkdir -p "${OUT_DIR}/licenses"
cp "${SRC_DIR}/LICENSE" "${OUT_DIR}/licenses/LLAMA.CPP-LICENSE.txt"
if [[ -d "${SRC_DIR}/licenses" ]]; then
  for f in "${SRC_DIR}/licenses/"*(N); do
    cp "${f}" "${OUT_DIR}/licenses/LLAMA.CPP-$(basename "${f}").txt"
  done
fi
# Vendored libraries compiled into llama-server (cpp-httplib, hashes, wuffs, ...).
for f in "${SRC_DIR}"/vendor/**/(LICENSE|LICENSE.md|LICENSE.txt|COPYING)(N.); do
  rel="${f#${SRC_DIR}/vendor/}"
  cp "${f}" "${OUT_DIR}/licenses/LLAMA.CPP-vendor-${rel//\//-}.txt"
done

echo "${LLAMA_CPP_COMMIT}" > "${STAMP}"
rm -rf "${WORK_DIR}"
echo "Built llama-server ${LLAMA_CPP_TAG}: ${OUT_BIN}"
ls -lh "${OUT_BIN}"
