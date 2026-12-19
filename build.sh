#!/bin/bash
# Builds Edgepad.app (menu-bar app, no Dock icon).
#   ./build.sh           build into build/
#   ./build.sh install   build, copy to /Applications and relaunch
set -euo pipefail
cd "$(dirname "$0")"
APP=build/Edgepad.app
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"

swiftc -O -swift-version 5 -target "$(uname -m)-apple-macos26.0" -parse-as-library \
  -import-objc-header Bridge.h Edgepad.swift -o "$APP/Contents/MacOS/Edgepad"
clang -dynamiclib -O2 -framework CoreFoundation NowPlaying.c -o "$APP/Contents/Resources/nowplaying.dylib"

# App icon, rendered from the same logo code the app uses.
ICONSET=build/AppIcon.iconset
rm -rf "$ICONSET" && mkdir -p "$ICONSET"
"$APP/Contents/MacOS/Edgepad" --icon build/icon_1024.png
for s in 16 32 128 256 512; do
  sips -z $s $s build/icon_1024.png --out "$ICONSET/icon_${s}x${s}.png" >/dev/null
  sips -z $((s * 2)) $((s * 2)) build/icon_1024.png --out "$ICONSET/icon_${s}x${s}@2x.png" >/dev/null
done
iconutil -c icns "$ICONSET" -o "$APP/Contents/Resources/AppIcon.icns"

cat > "$APP/Contents/Info.plist" <<'EOF'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleIdentifier</key><string>local.edgepad</string>
  <key>CFBundleName</key><string>Edgepad</string>
  <key>CFBundleExecutable</key><string>Edgepad</string>
  <key>CFBundleIconFile</key><string>AppIcon</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>1.0</string>
  <key>LSMinimumSystemVersion</key><string>26.0</string>
  <key>LSUIElement</key><true/>
</dict></plist>
EOF
# A stable local identity keeps the Accessibility grant across rebuilds; ad-hoc (-) otherwise.
ID="Edgepad Local Signing"
security find-certificate -c "$ID" >/dev/null 2>&1 || ID=-
codesign --force --sign - "$APP/Contents/Resources/nowplaying.dylib" # perl only loads ad-hoc
codesign --force --sign "$ID" "$APP"
echo "Built $APP"

if [[ "${1:-}" == "install" ]]; then
  pkill -x Edgepad || true
  rm -rf /Applications/Edgepad.app
  cp -R "$APP" /Applications/
  open /Applications/Edgepad.app
  echo "Installed /Applications/Edgepad.app"
fi
