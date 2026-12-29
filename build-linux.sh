#!/usr/bin/env bash
set -euo pipefail

# DevCtl Cross-Platform Linux Packaging Pipeline (.NET 10, linux-x64)
# Publishes DevCtl.UI.Avalonia + DevCtl.Cli into one shared runtime bundle,
# creates a self-contained tar.gz + installer script, and optionally wraps an AppImage
# when `appimagetool` is available on PATH.

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$REPO_ROOT"

VERSION="$(grep -oP '(?<=<Version>)[^<]+' Directory.Build.props | head -n 1 | tr -d '[:space:]')"
if [[ -z "$VERSION" ]]; then
  echo "ERROR: Could not read <Version> from Directory.Build.props" >&2
  exit 1
fi

SKIP_TESTS="${SKIP_TESTS:-0}"
echo "=== DevCtl Linux Packaging Pipeline v${VERSION} (linux-x64 · .NET 10) ==="

if [[ "$SKIP_TESTS" != "1" ]]; then
  echo ""
  echo "[1/4] Running cross-platform .NET 10 unit tests..."
  dotnet test DevCtl.Tests/DevCtl.Tests.csproj -c Release
else
  echo ""
  echo "[1/4] Skipping tests (SKIP_TESTS=1)."
fi

PUBLISH_DIR="$REPO_ROOT/publish/linux-x64"
DIST_DIR="$REPO_ROOT/dist"
BIN_DIR="$PUBLISH_DIR/bin"

echo ""
echo "[2/4] Cleaning Linux staging directories..."
rm -rf "$PUBLISH_DIR"
mkdir -p "$PUBLISH_DIR" "$DIST_DIR" "$BIN_DIR"

echo ""
echo "[3/4] Publishing DevCtl.UI.Avalonia + DevCtl.Cli sequentially (shared .NET 10 runtime)..."
dotnet publish DevCtl.UI.Avalonia/DevCtl.UI.Avalonia.csproj \
  -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=false -o "$PUBLISH_DIR"

dotnet publish DevCtl.Cli/DevCtl.Cli.csproj \
  -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=false -o "$PUBLISH_DIR"

cat > "$BIN_DIR/devctl" <<'EOF'
#!/usr/bin/env bash
SELF_DIR="$(cd "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")" && pwd)"
exec "$SELF_DIR/../devctl" "$@"
EOF
chmod +x "$BIN_DIR/devctl"

cat > "$BIN_DIR/devctl-gui" <<'EOF'
#!/usr/bin/env bash
SELF_DIR="$(cd "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")" && pwd)"
exec "$SELF_DIR/../DevCtl.UI.Avalonia" "$@"
EOF
chmod +x "$BIN_DIR/devctl-gui"

cp packaging/linux/devctl.desktop "$PUBLISH_DIR/devctl.desktop"

cat > "$PUBLISH_DIR/install-linux.sh" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
SRC_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
INSTALL_DIR="${XDG_DATA_HOME:-$HOME/.local/share}/devctl-app"
LOCAL_BIN="$HOME/.local/bin"
APPS_DIR="${XDG_DATA_HOME:-$HOME/.local/share}/applications"

mkdir -p "$INSTALL_DIR" "$LOCAL_BIN" "$APPS_DIR"
cp -a "$SRC_DIR/." "$INSTALL_DIR/"
ln -sf "$INSTALL_DIR/bin/devctl" "$LOCAL_BIN/devctl"
ln -sf "$INSTALL_DIR/bin/devctl-gui" "$LOCAL_BIN/devctl-gui"
cp "$INSTALL_DIR/devctl.desktop" "$APPS_DIR/devctl.desktop"

echo "Installed DevCtl to $INSTALL_DIR"
echo "CLI shim : $LOCAL_BIN/devctl"
echo "GUI shim : $LOCAL_BIN/devctl-gui"
echo "Desktop  : $APPS_DIR/devctl.desktop"
echo "Ensure ~/.local/bin is in your PATH."
EOF
chmod +x "$PUBLISH_DIR/install-linux.sh"

echo ""
echo "[4/4] Packaging tar.gz (and AppImage if appimagetool is installed)..."
TAR_OUT="$DIST_DIR/DevCtl-v${VERSION}-linux-x64.tar.gz"
tar -C "$REPO_ROOT/publish" -czf "$TAR_OUT" linux-x64

if command -v appimagetool >/dev/null 2>&1; then
  APPDIR="$REPO_ROOT/publish/DevCtl.AppDir"
  rm -rf "$APPDIR"
  mkdir -p "$APPDIR/usr/bin"
  cp -a "$PUBLISH_DIR/." "$APPDIR/usr/bin/"
  cp packaging/linux/devctl.desktop "$APPDIR/devctl.desktop"
  cat > "$APPDIR/AppRun" <<'EOF'
#!/usr/bin/env bash
HERE="$(dirname "$(readlink -f "${0}")")"
exec "$HERE/usr/bin/DevCtl.UI.Avalonia" "$@"
EOF
  chmod +x "$APPDIR/AppRun"
  APPIMAGE_OUT="$DIST_DIR/DevCtl-v${VERSION}-x86_64.AppImage"
  ARCH=x86_64 appimagetool "$APPDIR" "$APPIMAGE_OUT"
  echo "  AppImage : $APPIMAGE_OUT"
else
  echo "  appimagetool not found — skipped optional AppImage wrap (tar.gz ready)."
fi

(cd "$DIST_DIR" && sha256sum DevCtl-v"${VERSION}"-linux-x64.tar.gz > SHA256SUMS-linux.txt)
echo ""
echo "=== Linux Build Complete ==="
echo "  Archive  : $TAR_OUT"
echo "  Checksums: $DIST_DIR/SHA256SUMS-linux.txt"
