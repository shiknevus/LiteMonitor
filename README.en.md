# LiteMonitor · Capsule

[中文说明和完整测试命令](README.md) · Windows x64 · .NET 10 · [Published versions](https://github.com/shiknevus/LiteMonitor/releases)

Hover over the top edge or click the grip to expand the capsule. Click a metric to view the past minute. Move across the graph or time axis to see the nearest sample's local time and value. Gaps show a dash. Click the graph to close it. Pin the panel to keep it open or drag it to another display. Use Ctrl + wheel to change the font size and the wheel alone to change pages. The interface is in Simplified Chinese.

![Edge grip, single-row and two-row views with sample readings](resources/screenshots/island.png)

## Run

Exit older copies from the tray. For a portable install, extract the ZIP into a writable folder and run `LiteMonitor.exe`. The standalone ZIP and MSI include the runtime. The smaller portable ZIP requires [.NET Desktop Runtime 10 x64](https://dotnet.microsoft.com/download/dotnet/10.0). Check the package source and SHA256SUMS.txt. Local builds are unsigned.

Right-click the panel or tray icon for settings. The desktop app runs with the caller's rights. For restricted sensors, the hardware page can request a separate reader for the current session. It starts only after a deliberate action and Windows approval. Stop it from the same page or quit the app. LiteMonitor does not install drivers. Some sensors require PawnIO or vendor firmware support.

## Measurements

- Windows counters, the hardware library and NVIDIA calls run independently. The default target is 100 ms. A slower sensor keeps its own observation time and expires when stale. Hover for the actual source or a reason for a missing value.
- System power uses the Windows meter, battery discharge or a platform measurement in that order. An ≈ prefix means CPU package plus discrete GPU power. This excludes other components such as the display and fans. Activity time excludes sleep and hibernation.
- Averages are time-weighted. Long gaps break the graph. A change of device, capacity or measurement scope starts a new history. Power and clock colors reflect intensity relative to a resettable peak.
- Automatic disk I/O prefers Windows totals. Single-drive fallback is explicitly identified. Temperature is for one drive. Select a specific device when several names match.
- Daily traffic counts the selected network adapter even when speed readings are hidden. Pausing collection preserves the existing total. Only one Windows session records to a given data path. The optional SMB estimate is off by default and applies only to a single online adapter. It never changes the live rate.
- The app settles the old adapter and starts a fresh baseline on switch. Valid byte increments survive long gaps without producing a rate spike. Short intervals crossing midnight are apportioned by local time. Gaps over 10 seconds are credited to the day of the next reading.

## Data and startup

Both ZIPs store `settings.json` and `TrafficHistory.json` next to the executable. The MSI supplies `installed.mode` and uses `%LocalAppData%\LiteMonitor`. On the first installed launch, import legacy shared files only if they belong to you. Existing personal data is never replaced by the import. For a portable upgrade, exit first and keep the data files.

Only validated data rotates to `.bak`. Failed writes are reported and retried. If both copies are invalid they remain untouched. If the initial read failed or another session changed settings, restart after resolving the conflict to load the current file. Check `LiteMonitor_Error.log` in the data folder or the current user's local app data.

New login entries are per-user and use ordinary rights. Other copies retain their own entries. Turn off the legacy `LiteMonitor_AutoStart` scheduled task from the original installation before switching copies. Removing an older task may require the original permissions. On uninstall, cleanup only targets entries for this path and account. Personal files remain.

## Build and verify

Use Windows x64, .NET 10 SDK and PowerShell 7.2 or later. [Directory.Build.props](Directory.Build.props) defines the release version.

```powershell
dotnet build LiteMonitor.sln -c Release -warnaserror
dotnet run --project tests/LiteMonitor.Tests.csproj -c Release --no-build
./packaging/Build-Release.ps1 -TestBundles
```

The console test suite includes simulated driver stalls and devices, recovery, traffic accounting, history, and layout checks. The release script checks both ZIPs, the MSI payload, installer rules and version metadata. It emits checksums, separate symbols and a build identity under `artifacts/releases`. The optional bundle tests launch only temporary copies. `./tests/InstallerUpgrade.ps1 -PrepareOnly` builds the original 1.5.1 fixture in a temporary directory. The full install, upgrade and uninstall test is restricted to the disposable hosted runner.

Use `--writers` for cross-process traffic and settings writes, `--reader` for same-privilege IPC, `--render <folder>` for synthetic screenshots, `--ui <folder>` for live local tests, `--switch` for device changes, `--hardware 60` for full acquisition, `--profile 120` for the 13-metric profile and `--soak` for 90 seconds of interaction. Keep live screenshots local as they can contain hardware names.

Based on [shiknevus/LiteMonitor](https://github.com/shiknevus/LiteMonitor/tree/b6ab0d46ced9a3265c4fbcf0d2c291f3c83f963e) and [Diorser/LiteMonitor](https://github.com/Diorser/LiteMonitor) under the upstream MIT notice. [LibreHardwareMonitorLib 0.9.6](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor/tree/3d331e3370efb858411f19511373eff65a218701) uses MPL-2.0. See [third-party notices](packaging/third-party.txt).
