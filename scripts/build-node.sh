#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT_DIR"

OUT_DIR="$ROOT_DIR/artifacts/node"
VERSION="0.3.0"
NO_RESTORE=0
RIDS=()

usage() {
  cat <<'EOF'
Usage: ./scripts/build-node.sh [options]

Publishes single-binary NativeAOT releases of meshstead-node into artifacts/node/
along with compressed archives and SHA256SUMS.txt.

Note: .NET NativeAOT requires building on the matching target OS (Linux -> linux-*,
macOS -> osx-arm64, Windows -> win-*). Use .github/workflows/release-node.yml for
cross-OS release builds across all five targets.

Options:
  --rid <rid>        Target RID (repeatable; e.g. linux-x64, linux-arm64, osx-arm64, win-x64, win-arm64)
  --all              Build all 5 release RIDs (requires cross-compilation toolchain)
  --version <ver>    Release version label (default: 0.3.0)
  --out <dir>        Output directory (default: artifacts/node)
  --no-restore       Pass --no-restore to dotnet publish (useful offline)
  -h, --help         Show this help and exit
EOF
}

detect_host_rid() {
  local os arch
  os="$(uname -s)"
  arch="$(uname -m)"
  case "$os" in
    Linux)   os="linux" ;;
    Darwin)  os="osx" ;;
    MINGW*|MSYS*|CYGWIN*) os="win" ;;
    *) echo "Unsupported host OS: $os" >&2; exit 1 ;;
  esac
  case "$arch" in
    x86_64|amd64) arch="x64" ;;
    aarch64|arm64) arch="arm64" ;;
    *) echo "Unsupported host architecture: $arch" >&2; exit 1 ;;
  esac
  echo "${os}-${arch}"
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --rid)
      RIDS+=("$2")
      shift 2
      ;;
    --all)
      RIDS=(linux-x64 linux-arm64 osx-arm64 win-x64 win-arm64)
      shift
      ;;
    --version)
      VERSION="$2"
      shift 2
      ;;
    --out)
      OUT_DIR="$2"
      shift 2
      ;;
    --no-restore)
      NO_RESTORE=1
      shift
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      echo "Unknown option: $1" >&2
      usage >&2
      exit 2
      ;;
  esac
done

if [[ ${#RIDS[@]} -eq 0 ]]; then
  RIDS=("$(detect_host_rid)")
fi

DOTNET_BIN=""
if [[ -x "$HOME/.dotnet/dotnet" ]]; then
  DOTNET_BIN="$HOME/.dotnet/dotnet"
elif command -v dotnet >/dev/null 2>&1; then
  DOTNET_BIN="$(command -v dotnet)"
else
  echo "Error: dotnet CLI not found on PATH or at \$HOME/.dotnet/dotnet" >&2
  exit 1
fi

mkdir -p "$OUT_DIR"

NO_RESTORE_ARGS=()
if [[ "$NO_RESTORE" -eq 1 ]]; then
  NO_RESTORE_ARGS+=(--no-restore)
fi

for rid in "${RIDS[@]}"; do
  echo "==> Publishing meshstead-node ($VERSION) for $rid (NativeAOT)"
  stage_dir="$OUT_DIR/stage-$rid"
  rm -rf "$stage_dir"
  mkdir -p "$stage_dir"

  "$DOTNET_BIN" publish src/Meshstead.Node/Meshstead.Node.csproj \
    --configuration Release \
    --runtime "$rid" \
    --self-contained true \
    -p:PublishAot=true \
    -p:StripSymbols=true \
    -p:InformationalVersion="$VERSION" \
    -o "$stage_dir" \
    ${NO_RESTORE_ARGS[@]+"${NO_RESTORE_ARGS[@]}"}

  pkg_dir="$OUT_DIR/pkg-$rid"
  rm -rf "$pkg_dir"
  mkdir -p "$pkg_dir"

  if [[ "$rid" == win-* ]]; then
    cp "$stage_dir/Meshstead.Node.exe" "$pkg_dir/meshstead-node.exe"
    archive="$OUT_DIR/meshstead-node-${VERSION}-${rid}.zip"
    rm -f "$archive"
    (cd "$pkg_dir" && zip -q -r "$archive" meshstead-node.exe)
  else
    cp "$stage_dir/Meshstead.Node" "$pkg_dir/meshstead-node"
    chmod 0755 "$pkg_dir/meshstead-node"
    archive="$OUT_DIR/meshstead-node-${VERSION}-${rid}.tar.gz"
    rm -f "$archive"
    tar -czf "$archive" -C "$pkg_dir" meshstead-node
  fi

  rm -rf "$stage_dir" "$pkg_dir"
  echo "    Created $archive"
done

echo "==> Writing SHA256SUMS.txt"
(
  cd "$OUT_DIR"
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum meshstead-node-"${VERSION}"-*.tar.gz meshstead-node-"${VERSION}"-*.zip 2>/dev/null > SHA256SUMS.txt || true
  elif command -v shasum >/dev/null 2>&1; then
    shasum -a 256 meshstead-node-"${VERSION}"-*.tar.gz meshstead-node-"${VERSION}"-*.zip 2>/dev/null > SHA256SUMS.txt || true
  fi
)

echo "==> Done. Artifacts in $OUT_DIR"
