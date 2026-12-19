# Edgepad

Trackpad edge and corner gestures for your MacBook, in a Liquid Glass menu-bar app.

<p align="center">
  <img src="docs/panel-dark.png" width="340" alt="Edgepad panel in dark mode, showing a live trackpad with volume at 62%">
  <img src="docs/panel-light.png" width="340" alt="Edgepad panel in light mode">
</p>
<p align="center">
  <img src="docs/hud.png" width="420" alt="Volume pop-up shown while sliding the right edge">
</p>

- **Slide the left edge** for brightness, **right edge** for volume, **top edge** for keyboard light.
- **Drag along the bottom edge** to skip through what's playing; double-tap its left, middle or right for previous, play/pause, next.
- **Double-tap a corner** (or the left, top or right edge) to take a screenshot, mute, lock, sleep the display, open Mission Control, Spotlight, any app, and more.
- Ignores touches right after you type, and pauses itself while the Mac is locked or asleep.

Requires macOS 26 or later and a Force Touch trackpad.

## Install

Download `Edgepad.dmg` from [Releases](../../releases), open it, and drag **Edgepad** onto the **Applications** folder.
The app isn't notarized by Apple, so the first time, open it with **right-click → Open**, or allow it under **System Settings → Privacy & Security → Open Anyway**.

Then allow it under **System Settings → Privacy & Security → Accessibility** (needed for media keys and Spotlight).

## Build from source

Needs the Xcode command line tools (`xcode-select --install`).

```bash
./build.sh install
```

Run the self-tests with `build/Edgepad.app/Contents/MacOS/Edgepad --check`.

## Note

Edgepad reads the trackpad and controls brightness, keyboard light and media through private macOS frameworks, so a future macOS update may break parts of it.
