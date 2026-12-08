#!/usr/bin/env bash
set -euo pipefail

# Kittex Remote Control installer for Ubuntu VM (authorized peer: 44.64.0.24)
# Installs the zero-dependency Python 3 client to ~/.local/bin/kittex-remote
# and prepares ~/.config/kittex-remote with 0700 permissions.

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SOURCE_SCRIPT="${SCRIPT_DIR}/kittex_remote.py"

BIN_DIR="${KITTEX_REMOTE_BIN_DIR:-${HOME}/.local/bin}"
CONFIG_DIR="${KITTEX_REMOTE_CONFIG_DIR:-${HOME}/.config/kittex-remote}"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --bin-dir)
      BIN_DIR="$2"
      shift 2
      ;;
    --config-dir)
      CONFIG_DIR="$2"
      shift 2
      ;;
    -h|--help)
      cat <<'EOF'
Usage: ./install-ubuntu.sh [--bin-dir <dir>] [--config-dir <dir>]

Installs kittex-remote (zero-dependency Python 3.10+ client) for Ubuntu VM 44.64.0.24:
  - Binary path: ~/.local/bin/kittex-remote (chmod 0755)
  - Config dir:  ~/.config/kittex-remote   (chmod 0700)
EOF
      exit 0
      ;;
    *)
      echo "Unknown option: $1" >&2
      exit 2
      ;;
  esac
done

if [[ ! -f "${SOURCE_SCRIPT}" ]]; then
  echo "Error: Could not find '${SOURCE_SCRIPT}'." >&2
  exit 1
fi

if ! command -v python3 >/dev/null 2>&1; then
  echo "Error: python3 is not installed or not on PATH. Install Python 3.10+ (e.g. 'sudo apt update && sudo apt install -y python3')." >&2
  exit 1
fi

PYTHON_VERSION="$(python3 -c 'import sys; print(f"{sys.version_info.major}.{sys.version_info.minor}")')"
if ! python3 -c 'import sys; sys.exit(0 if sys.version_info >= (3, 10) else 1)'; then
  echo "Error: Python >= 3.10 is required (found Python ${PYTHON_VERSION})." >&2
  exit 1
fi

mkdir -p "${BIN_DIR}"
mkdir -p "${CONFIG_DIR}"
chmod 0700 "${CONFIG_DIR}"

TARGET_BIN="${BIN_DIR}/kittex-remote"
cp "${SOURCE_SCRIPT}" "${TARGET_BIN}"
chmod 0755 "${TARGET_BIN}"

# Verify installed script compiles and executes --help cleanly
python3 "${TARGET_BIN}" --help >/dev/null

echo "Installed kittex-remote to ${TARGET_BIN} (Python ${PYTHON_VERSION})"
echo "Prepared config directory ${CONFIG_DIR} (mode 0700)"

case ":${PATH}:" in
  *":${BIN_DIR}:"*)
    echo "PATH check: ${BIN_DIR} is already on PATH."
    ;;
  *)
    echo ""
    echo "Note: ${BIN_DIR} is not currently on your PATH."
    echo "Add this line to ~/.bashrc or ~/.profile, then reload your shell:"
    echo "  export PATH=\"${BIN_DIR}:\$PATH\""
    ;;
esac

cat <<'EOF'

Next steps on Ubuntu VM (44.64.0.24):
  1. On your Windows PC, open Kittex -> "Remote sessions..." -> "Pairing & Access"
     and click "Copy Ubuntu pairing command" (or run: Kittex.exe --cli remote pair-info).
  2. Paste and run the pairing command on this Ubuntu VM (44.64.0.24):
       kittex-remote pair \
         --host <windows-host-ip> \
         --port 47831 \
         --fingerprint sha256:<64-hex-cert-fingerprint> \
         --token ktx_rc_<token>
  3. Verify the encrypted TLS 1.3 connection and start an interactive session:
       kittex-remote status
       kittex-remote repl
EOF
