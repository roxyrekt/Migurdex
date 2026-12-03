#!/usr/bin/env bash

set -euo pipefail

DIST_DIR="${1:-dist}"
OUT_DIR="${2:-.}"
VERSION="${VERSION:-0.0.0-dev}"
NFPM_ARCH="${NFPM_ARCH:-amd64}"
NFPM_BIN="${NFPM_BIN:-nfpm}"

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
NFPM_CONFIG="$ROOT/assets/packaging/nfpm.yaml"

if ! command -v "$NFPM_BIN" >/dev/null 2>&1 && [ ! -x "$NFPM_BIN" ]; then
    echo "Hata: nfpm bulunamadı ($NFPM_BIN)." >&2
    exit 1
fi

if [ ! -d "$DIST_DIR/cli" ] || [ ! -d "$DIST_DIR/api" ]; then
    echo "Hata: '$DIST_DIR/cli' veya '$DIST_DIR/api' bulunamadı. Önce ./build.sh --publish çalıştırın." >&2
    exit 1
fi

STAGE_DIR="$(mktemp -d)"
cleanup() {
    rm -rf "$STAGE_DIR"
}
trap cleanup EXIT

cp -a "$DIST_DIR/cli" "$DIST_DIR/api" "$STAGE_DIR/"
chmod +x "$STAGE_DIR/cli/migurdex" "$STAGE_DIR/api/Migurdex.Api"

python3 - "$STAGE_DIR/cli" "$STAGE_DIR/api" <<'EOF'
import hashlib
import os
import sys

cli_dir, api_dir = sys.argv[1], sys.argv[2]
linked = 0
saved = 0

for root, _, files in os.walk(cli_dir):
    for name in files:
        if root == cli_dir and name == "migurdex":
            continue
        src = os.path.join(root, name)
        if os.path.islink(src):
            continue
        rel = os.path.relpath(src, cli_dir)
        dst = os.path.join(api_dir, rel)
        if not os.path.isfile(dst) or os.path.islink(dst):
            continue
        size = os.path.getsize(src)
        if size != os.path.getsize(dst):
            continue
        with open(src, "rb") as f1, open(dst, "rb") as f2:
            if hashlib.sha256(f1.read()).digest() != hashlib.sha256(f2.read()).digest():
                continue
        target = os.path.relpath(dst, os.path.dirname(src))
        os.unlink(src)
        os.symlink(target, src)
        linked += 1
        saved += size

print(f"nFPM staging: {linked} shared runtime files symlinked ({saved // (1024 * 1024)} MB saved)")
EOF

mkdir -p "$OUT_DIR"

export NFPM_STAGE_DIR="$STAGE_DIR"
export NFPM_ARCH
export VERSION

"$NFPM_BIN" package -f "$NFPM_CONFIG" -p deb -t "$OUT_DIR"
"$NFPM_BIN" package -f "$NFPM_CONFIG" -p rpm -t "$OUT_DIR"
