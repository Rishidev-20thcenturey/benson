#!/usr/bin/env bash
# Builds a self-contained Benson for Linux into linux/dist/Benson-<rid>/.
#   ./scripts/build.sh [linux-x64|linux-arm64] [--skip-tests]
# The version comes from GITHUB_REF_NAME when it is a v* tag (as in the release workflow),
# otherwise from the project file.
set -euo pipefail

RID="${1:-linux-x64}"
SKIP_TESTS="${2:-}"
case "$RID" in
  linux-x64|linux-arm64) ;;
  *) echo "Unknown runtime: $RID (use linux-x64 or linux-arm64)" >&2; exit 2 ;;
esac

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

if [ "$SKIP_TESTS" != "--skip-tests" ]; then
  dotnet test src/Benson.Linux.Tests/Benson.Linux.Tests.csproj -c Release --nologo
fi

VERSION_ARGS=()
if [[ "${GITHUB_REF_NAME:-}" =~ ^v([0-9]+\.[0-9]+(\.[0-9]+)?)$ ]]; then
  VERSION_ARGS+=("-p:Version=${BASH_REMATCH[1]}")
fi

OUT="$ROOT/dist/Benson-$RID"
rm -rf "$OUT"
dotnet publish src/Benson.Linux/Benson.Linux.csproj \
  -c Release \
  -r "$RID" \
  --self-contained true \
  -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=false \
  -p:EnableCompressionInSingleFile=true \
  -p:DebugType=none \
  -p:DebugSymbols=false \
  ${VERSION_ARGS[@]+"${VERSION_ARGS[@]}"} \
  -o "$OUT" \
  --nologo

cp "$ROOT/scripts/install.sh" "$OUT/install.sh"
chmod +x "$OUT/Benson" "$OUT/install.sh"
echo "Built: $OUT/Benson"
du -sh "$OUT"
