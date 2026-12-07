#!/usr/bin/env bash
set -euo pipefail

VERSION="${1:-1.0.0}"
BINARY_PATH="${2:-./publish/linux-x64/XdpUdpSender}"
OUT_DIR="${3:-./dist}"
PKG_NAME="xdp-udp-sender"
ARCH="amd64"

if [[ ! -f "$BINARY_PATH" ]]; then
    echo "Error: Linux binary not found at $BINARY_PATH" >&2
    exit 1
fi

STAGE_DIR="$(mktemp -d)"
trap 'rm -rf "$STAGE_DIR"' EXIT

mkdir -p "$STAGE_DIR/DEBIAN" "$STAGE_DIR/usr/bin" "$OUT_DIR"

cp "$BINARY_PATH" "$STAGE_DIR/usr/bin/$PKG_NAME"
chmod 0755 "$STAGE_DIR/usr/bin/$PKG_NAME"

INSTALLED_KB="$(du -sk "$STAGE_DIR/usr" | awk '{print $1}')"

cat > "$STAGE_DIR/DEBIAN/control" <<EOF
Package: $PKG_NAME
Version: $VERSION
Section: net
Priority: optional
Architecture: $ARCH
Installed-Size: $INSTALLED_KB
Maintainer: Local Builder <dev@localhost>
Description: High-speed AF_XDP UDP packet generator
 Cross-platform AF_XDP UDP packet generator written in C# (.NET) using
 direct Linux AF_XDP syscalls with multi-queue TX and live per-queue stats.
EOF

chmod 0644 "$STAGE_DIR/DEBIAN/control"

DEB_FILE="$OUT_DIR/${PKG_NAME}_${VERSION}_${ARCH}.deb"
dpkg-deb --root-owner-group --build "$STAGE_DIR" "$DEB_FILE"

echo "Built package: $DEB_FILE"
dpkg-deb --info "$DEB_FILE"
