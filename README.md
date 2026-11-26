# BatteryBar

A tiny Windows 11 taskbar widget that shows the battery level of your Bluetooth keyboard, headset and Logitech mouse — including mice connected through a **Logi Bolt / Unifying receiver**, which Windows itself can't report.

```
🖱 55%    ⌨ 92%    🎧 100%
```

- **Bluetooth (BLE and classic)** devices are read from the battery value Windows already keeps for them.
- **Logitech** devices on a Bolt / Unifying / Lightspeed receiver (e.g. MX Master 3S, G502, G915), or plugged in by cable, are queried directly over HID++ 2.0. Supported battery features, in order of preference:
  - `UNIFIED_BATTERY` (0x1004) and `BATTERY_STATUS` (0x1000) report a percentage.
  - `BATTERY_VOLTAGE` (0x1001), used by many G / Lightspeed devices, reports millivolts; the percentage is estimated from a Li-ion discharge curve, so it can read a little high while charging.
- Works with horizontal and vertical (left/right) taskbars, light and dark theme, and per-monitor DPI.
- Minimal: no installer, no tray icon, no dependencies — a single ~35 KB exe built with the C# compiler that ships with Windows.

## Install

1. Download `BatteryBar.exe` from [Releases](../../releases).
2. Put it in a permanent folder, e.g. `%LOCALAPPDATA%\Programs\BatteryBar\`, and run it.
3. On first run it adds itself to Windows startup.

Windows SmartScreen may warn about an unrecognised app because the exe isn't code-signed. Choose **More info → Run anyway**, or build it yourself (below).

## Usage

| Action | Result |
| --- | --- |
| Hover | Device names, levels, charging state |
| Left-drag | Move the widget along the taskbar (unless locked) |
| Right-click | Refresh · Lock position · Anchor · Reset position · Start with Windows · Exit |

- **Anchor** picks which edge stays fixed when a device connects (Top/Bottom on a vertical taskbar, Left/Right on a horizontal one).
- Levels at or below 20 % turn red; a charging Logitech device shows a green icon or bolt.
- A sleeping Logitech device keeps its last value, dimmed, for up to 30 minutes. As soon as the mouse moves again it is re-read within a couple of seconds.
- The widget hides itself while a full-screen app or game is in front.

## Requirements and notes

- Windows 10 / 11 with .NET Framework 4.x (preinstalled).
- **Classic Bluetooth headsets** report battery through the Hands-Free profile. If the *Bluetooth Audio Gateway Service* (`BTAGService`) is disabled, Windows gets no battery level for them. A common reason people disable it is to stop the headset microphone from taking over; disabling just the headset **microphone** in Sound settings (Recording tab) avoids that while keeping the battery level.
- Logitech devices are read alongside Logi Options+ / G HUB without conflicts.

## Build from source

No SDK needed — the C# compiler that comes with Windows is enough:

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

This produces `BatteryBar.exe` next to the sources.

| File | Purpose |
| --- | --- |
| `Batteries.cs` | Bluetooth (SetupAPI device properties) and Logitech HID++ battery readers |
| `BarForm.cs` | Taskbar overlay window, rendering, menu, autostart, self-update |
| `Native.cs` | Win32 P/Invoke declarations |
| `app.manifest` | Per-monitor DPI awareness |

### Updating a running copy

Rename the running `BatteryBar.exe` (e.g. to `BatteryBar.old.exe`) and copy the new one in its place. Within about 10 seconds the widget starts the new file and exits; delete the `.old` file afterwards.

### Troubleshooting

`%TEMP%\BatteryBar.log` records starts, exit reasons and unexpected errors. Settings live in `HKCU\Software\BatteryBar`.

`BatteryBar.exe --probe out.txt` writes a one-off diagnostic of every device it finds, including which HID++ battery features each Logitech device supports (and the raw voltage for voltage-based devices). If a Logitech device is missing, this output shows why.

## License

[MIT](LICENSE)
