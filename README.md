# Edgepad

Trackpad edge and corner gestures for **macOS** and **Windows**. Slide along the edges of your trackpad to change brightness and volume, and double-tap corners to run shortcuts.

<p align="center">
  <img src="docs/panel-dark.png" width="340" alt="Edgepad panel on macOS in dark mode, showing a live trackpad with volume at 62%">
  <img src="docs/panel-light.png" width="340" alt="Edgepad panel on macOS in light mode">
</p>
<p align="center">
  <img src="docs/hud.png" width="420" alt="Volume pop-up shown while sliding the right edge">
</p>

- **Slide the left edge** for brightness, **right edge** for volume (and on Mac, the **top edge** for keyboard light).
- **Drag along the bottom edge** to skip through what's playing; double-tap its left, middle or right for previous, play/pause, next.
- **Double-tap a corner** (or the left, top or right edge) to take a screenshot, mute, lock, turn off the display, search, open any app, and more.
- A live view of your fingers on the trackpad, and a pop-up that matches your system's own.
- Ignores touches right after you type, and pauses itself while the computer is locked or asleep.
- Follows your system's light/dark mode and accent colour.

## Install

Download from [Releases](../../releases).

### macOS

Requires macOS 26 or later and a Force Touch trackpad.

1. Download `Edgepad.dmg`, open it, and drag **Edgepad** onto the **Applications** folder.
2. The app isn't notarized by Apple, so the first time, open it with **right-click → Open**, or allow it under **System Settings → Privacy & Security → Open Anyway**.
3. Allow it under **System Settings → Privacy & Security → Accessibility** (needed for media keys and Spotlight).

Edgepad lives in the menu bar.

### Windows

Requires Windows 10 or 11 and a **Precision Touchpad** (check **Settings → Bluetooth & devices → Touchpad**). Nothing else to install.

1. Download `Edgepad.exe` and run it.
2. The app isn't code-signed, so Windows may show "Windows protected your PC". Click **More info → Run anyway**.

Edgepad lives in the system tray (click **^** next to the clock if you don't see it). Turn on **Start with Windows** in its panel to keep it running.

## What's different between the two

| | macOS | Windows |
|---|---|---|
| Left / right edge | Brightness / volume | Brightness (built-in screen) / volume |
| Top edge slide | Keyboard light | — (no standard keyboard-light control on Windows) |
| Double-tap actions | Screenshot, mute, mic, media, Mission Control, App Windows, Show Desktop, Spotlight, lock, sleep display, open app | Screenshot, mute, mic, media, Task View, Show Desktop, Search, lock, turn off display, open app |
| Haptic feedback | Yes | No |

## Build from source

**macOS** — needs the Xcode command line tools (`xcode-select --install`):

```bash
./build.sh install
```

Run the self-tests with `build/Edgepad.app/Contents/MacOS/Edgepad --check`.

**Windows** — needs the [.NET SDK](https://dotnet.microsoft.com/download). The `.exe` is also built automatically by GitHub Actions on every push.

```bash
dotnet publish windows/Edgepad.Windows.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeAllContentForSelfExtract=true -o out
```

Run the gesture tests with `dotnet run --project windows/tests`.

## Note

On macOS, Edgepad uses private system frameworks to read the trackpad and control brightness, keyboard light and media, so a future macOS update may break parts of it.

## License

[MIT](LICENSE)
