# LiteMonitor · Capsule

[中文说明和完整测试命令](README.md) · Windows x64 · .NET 8 · [Download 1.5.0-island](https://github.com/shiknevus/LiteMonitor/releases/tag/v1.5.0-island)

The capsule slides into the top edge when idle. Hover over the thin line to see two readings, move down to expand the full panel, or click the line to open it immediately. Click a metric to inspect the last minute of readings. The interface is in Simplified Chinese.

![Compact, expanded and two-row views with sample readings](resources/screenshots/island.png)

## Run

Exit older copies from the tray. Install the self-contained MSI and open LiteMonitor from Start, or extract the portable ZIP to a writable directory and run `LiteMonitor.exe` with .NET Desktop Runtime 8 x64 installed. Both downloads are unsigned. Compare the SHA-256 hashes with the release page. The app requests administrator privileges to access hardware.

- Right-click the capsule or tray icon to open settings. Double-click the tray icon to reveal the island.
- Choose a single line or a labeled two-row layout, adjust zoom from 80% to 180%, or choose a minimal resting capsule.
- Set expanded text to 12–32 px in settings or hold Ctrl and scroll over the expanded capsule. The default is 16 px. The compact font stays the same. Larger text uses additional pages where needed.
- Disable edge hiding to keep the compact capsule visible. Launching the same copy again reveals the existing window.
- Pin the expanded view, drag across displays, and use the page indicator or mouse wheel when metrics exceed the available width.
- Select from 27 metrics. Use Ctrl + Up / Down to reorder them. Missing values display as `—` with a reason.
- RAM used and RAM percentage share one Windows sample and can be displayed together. VRAM format has a separate control.
- The power reading uses a Windows power meter, battery discharge, or a platform sensor when available. A leading ≈ marks the estimated CPU package plus discrete GPU draw. It excludes other components such as the screen and fans. The detail view identifies the source.
- The 100 ms default is the refresh target. Windows counters and supported NVIDIA readings run separately from slower CPU, battery, fan, board and storage sensors. Readings depend on hardware and driver support.
- Some CPU sensors require [PawnIO](https://github.com/namazso/PawnIO.Setup/releases/tag/2.2.0). The app does not install drivers.

Settings and daily traffic remain in `settings.json` and `TrafficHistory.json` next to the executable. The previous readable files are saved as `.bak`. To migrate, copy both files to a fresh directory while both applications are closed. The saved refresh rate takes precedence over the new default.

Separate directories use separate instances. Enabling startup explicitly in settings redirects the shared `LiteMonitor_AutoStart` scheduled task. Before removing a copy, turn off its startup option and exit the app. The MSI keeps personal data during uninstallation.

## Build

Run from the project root on Windows with the .NET 8 SDK.

```powershell
dotnet build LiteMonitor.sln -c Release -warnaserror
dotnet run --project tests/LiteMonitor.Tests.csproj -c Release --no-build
dotnet publish LiteMonitor.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o artifacts/win-x64
dotnet publish LiteMonitor.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o artifacts/standalone
dotnet build packaging/Installer.wixproj -c Release
```

Additional checks include `--render <folder>` for deterministic images, `--ui <folder>` for local interaction tests and real readings, `--switch` for device changes, `--hardware 60` for cadence, `--soak` for 90 seconds of live UI testing and `--package <exe>` for a temporary launch of the bundled executable.

Based on [shiknevus/LiteMonitor](https://github.com/shiknevus/LiteMonitor/tree/b6ab0d46ced9a3265c4fbcf0d2c291f3c83f963e) and [Diorser/LiteMonitor](https://github.com/Diorser/LiteMonitor) under the upstream MIT notice. [LibreHardwareMonitorLib 0.9.6](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor/tree/3d331e3370efb858411f19511373eff65a218701) uses MPL-2.0.
