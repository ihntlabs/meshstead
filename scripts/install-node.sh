#!/bin/sh
# Standalone installer for meshstead-node (NativeAOT single binary).
# Usage:
#   curl -fsSL https://raw.githubusercontent.com/jeffcj/meshstead-releases/main/scripts/install-node.sh | sh
#   curl -fsSL https://raw.githubusercontent.com/jeffcj/meshstead-releases/main/scripts/install-node.sh | sh -s -- --version node-v0.4.0
# Environment overrides:
#   MESHSTEAD_NODE_VERSION      Specific GitHub release tag (default: latest)
#   MESHSTEAD_NODE_INSTALL_DIR  Destination directory (default: "$HOME/.local/bin")
#   MESHSTEAD_NODE_REPO         GitHub owner/repo (default: jeffcj/meshstead-releases)

set -eu

REPO="${MESHSTEAD_NODE_REPO:-jeffcj/meshstead-releases}"
VERSION="${MESHSTEAD_NODE_VERSION:-}"
INSTALL_DIR="${MESHSTEAD_NODE_INSTALL_DIR:-$HOME/.local/bin}"

usage() {
  cat <<'EOF'
Install meshstead-node (NativeAOT companion CLI for Meshstead).

Options:
  --version <tag>   Install a specific GitHub release tag (e.g. node-v0.4.0 or v0.4.0)
  --dir <path>      Install directory (default: ~/.local/bin)
  -h, --help        Show this help and exit
EOF
}

while [ $# -gt 0 ]; do
  case "$1" in
    --version)
      if [ $# -lt 2 ]; then
        echo "Error: --version requires a value." >&2
        exit 2
      fi
      VERSION="$2"
      shift 2
      ;;
    --dir)
      if [ $# -lt 2 ]; then
        echo "Error: --dir requires a value." >&2
        exit 2
      fi
      INSTALL_DIR="$2"
      shift 2
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      echo "Error: unknown argument '$1'." >&2
      usage >&2
      exit 2
      ;;
  esac
done

detect_rid() {
  os="$(uname -s)"
  arch="$(uname -m)"

  case "$os" in
    Linux)
      os_id="linux"
      ;;
    Darwin)
      os_id="osx"
      ;;
    MINGW*|MSYS*|CYGWIN*)
      os_id="win"
      ;;
    *)
      echo "Error: unsupported OS '$os'. See https://github.com/${REPO}/releases for available binaries." >&2
      exit 1
      ;;
  esac

  case "$arch" in
    x86_64|amd64)
      arch_id="x64"
      ;;
    aarch64|arm64)
      arch_id="arm64"
      ;;
    *)
      echo "Error: unsupported architecture '$arch'. See https://github.com/${REPO}/releases for available binaries." >&2
      exit 1
      ;;
  esac

  rid="${os_id}-${arch_id}"
  case "$rid" in
    linux-x64|linux-arm64|osx-arm64|win-x64|win-arm64)
      printf '%s\n' "$rid"
      ;;
    *)
      echo "Error: no prebuilt release binary for '${rid}' (supported: linux-x64, linux-arm64, osx-arm64, win-x64, win-arm64)." >&2
      echo "Visit https://github.com/${REPO}/releases or build from source with ./scripts/build-node.sh." >&2
      exit 1
      ;;
  esac
}

http_get() {
  url="$1"
  if command -v curl >/dev/null 2>&1; then
    curl -fsSL -H "Accept: application/vnd.github+json" -H "User-Agent: meshstead-node-installer" "$url"
  elif command -v wget >/dev/null 2>&1; then
    wget -qO- --header="Accept: application/vnd.github+json" --header="User-Agent: meshstead-node-installer" "$url"
  else
    echo "Error: neither curl nor wget is installed." >&2
    exit 1
  fi
}

http_download() {
  url="$1"
  dest="$2"
  if command -v curl >/dev/null 2>&1; then
    curl -fsSL -H "User-Agent: meshstead-node-installer" -o "$dest" "$url"
  elif command -v wget >/dev/null 2>&1; then
    wget -q --header="User-Agent: meshstead-node-installer" -O "$dest" "$url"
  else
    echo "Error: neither curl nor wget is installed." >&2
    exit 1
  fi
}

sha256_file() {
  file="$1"
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum "$file" | awk '{print $1}'
  elif command -v shasum >/dev/null 2>&1; then
    shasum -a 256 "$file" | awk '{print $1}'
  elif command -v openssl >/dev/null 2>&1; then
    openssl dgst -sha256 "$file" | awk '{print $NF}'
  else
    echo "Error: no SHA-256 verification tool found (expected sha256sum, shasum, or openssl)." >&2
    exit 1
  fi
}

RID="$(detect_rid)"
case "$RID" in
  win-*)
    EXT="zip"
    BIN_NAME="meshstead-node.exe"
    ;;
  *)
    EXT="tar.gz"
    BIN_NAME="meshstead-node"
    ;;
esac

if [ -n "$VERSION" ]; then
  API_URL="https://api.github.com/repos/${REPO}/releases/tags/${VERSION}"
else
  API_URL="https://api.github.com/repos/${REPO}/releases/latest"
fi

echo "==> Fetching release metadata from ${API_URL}"
RELEASE_JSON="$(http_get "$API_URL")"

ASSET_URL="$(printf '%s\n' "$RELEASE_JSON" \
  | grep -oE '"browser_download_url"[[:space:]]*:[[:space:]]*"[^"]+"' \
  | sed -E 's/.*"([^"]+)"$/\1/' \
  | grep -E "/meshstead-node-[^/]+-${RID}\.${EXT}$" \
  | head -n 1 || true)"

SUMS_URL="$(printf '%s\n' "$RELEASE_JSON" \
  | grep -oE '"browser_download_url"[[:space:]]*:[[:space:]]*"[^"]+"' \
  | sed -E 's/.*"([^"]+)"$/\1/' \
  | grep -E '/SHA256SUMS\.txt$' \
  | head -n 1 || true)"

if [ -z "$ASSET_URL" ]; then
  echo "Error: could not find a release archive matching '*-${RID}.${EXT}' in ${API_URL}." >&2
  echo "Check https://github.com/${REPO}/releases for available releases." >&2
  exit 1
fi

if [ -z "$SUMS_URL" ]; then
  echo "Error: SHA256SUMS.txt asset is missing from this release; refusing unverified install." >&2
  exit 1
fi

ASSET_NAME="$(basename "$ASSET_URL")"
TMP_DIR="$(mktemp -d "${TMPDIR:-/tmp}/meshstead-node-install.XXXXXX")"
trap 'rm -rf "$TMP_DIR"' EXIT INT TERM

ARCHIVE_PATH="${TMP_DIR}/${ASSET_NAME}"
SUMS_PATH="${TMP_DIR}/SHA256SUMS.txt"

echo "==> Downloading ${ASSET_NAME} (${RID})"
http_download "$ASSET_URL" "$ARCHIVE_PATH"
echo "==> Downloading SHA256SUMS.txt"
http_download "$SUMS_URL" "$SUMS_PATH"

EXPECTED_SUM="$(awk -v target="$ASSET_NAME" '{
  name = $2
  sub(/^\*/, "", name)
  if (name == target) {
    print tolower($1)
    exit
  }
}' "$SUMS_PATH")"

if [ -z "$EXPECTED_SUM" ]; then
  echo "Error: no checksum entry found for '${ASSET_NAME}' in SHA256SUMS.txt." >&2
  exit 1
fi

ACTUAL_SUM="$(sha256_file "$ARCHIVE_PATH" | tr '[:upper:]' '[:lower:]')"
if [ "$ACTUAL_SUM" != "$EXPECTED_SUM" ]; then
  echo "Error: SHA-256 verification failed for ${ASSET_NAME}!" >&2
  echo "  Expected: ${EXPECTED_SUM}" >&2
  echo "  Actual:   ${ACTUAL_SUM}" >&2
  exit 1
fi
echo "==> Verified SHA-256 (${ACTUAL_SUM})"

EXTRACT_DIR="${TMP_DIR}/extract"
mkdir -p "$EXTRACT_DIR"
if [ "$EXT" = "tar.gz" ]; then
  tar -xzf "$ARCHIVE_PATH" -C "$EXTRACT_DIR"
else
  if ! command -v unzip >/dev/null 2>&1; then
    echo "Error: unzip is required to extract ${ASSET_NAME}. On Windows, prefer scripts/install-node.ps1." >&2
    exit 1
  fi
  unzip -q "$ARCHIVE_PATH" -d "$EXTRACT_DIR"
fi

if [ ! -f "${EXTRACT_DIR}/${BIN_NAME}" ]; then
  echo "Error: archive did not contain expected binary '${BIN_NAME}'." >&2
  exit 1
fi

mkdir -p "$INSTALL_DIR"
TARGET_PATH="${INSTALL_DIR}/${BIN_NAME}"
mv "${EXTRACT_DIR}/${BIN_NAME}" "$TARGET_PATH"
chmod 0755 "$TARGET_PATH"

echo ""
echo "Installed ${BIN_NAME} to ${TARGET_PATH}"

case ":${PATH:-}:" in
  *":${INSTALL_DIR}:"*)
    ;;
  *)
    echo ""
    echo "NOTE: ${INSTALL_DIR} is not currently on your PATH."
    echo "Add it to your shell profile (~/.bashrc, ~/.zshrc, etc.):"
    echo "  export PATH=\"${INSTALL_DIR}:\$PATH\""
    ;;
esac

echo ""
echo "Next steps:"
echo "  1. Generate a pairing code in Meshstead (Settings -> Devices)."
echo "  2. Pair this machine:"
echo "       meshstead-node pair <your-meshstead-url> --code <MSN-XXXX-YYYY>"
echo "  3. Start the local bridge:"
echo "       meshstead-node run"
echo "     (Or install as a background service: meshstead-node service install)"
