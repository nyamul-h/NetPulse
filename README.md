# NetPulse

Network speed meter and per-application usage monitor for Windows 10 and 11 (64-bit).
C# / .NET 8 / WPF. No third-party packages.

## Status

- The core logic (accounting, history, alerts, CSV, settings, event decoding) has automated tests.
- The Windows parts (interface, event tracing, connection tables, tray, installer behaviour) were
  written without a Windows machine and **have not been compiled or run**. Expect to fix some build
  errors on the first build. Work through the checklist below before relying on it.

## Build

**On GitHub (nothing to install):** create a repository, upload the contents of this folder
including the hidden `.github` folder, open the Actions tab, and run "Build NetPulse".
Download the `NetPulse` artifact: it holds the installer and the portable zip.

**On your PC:** install the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) and
[NSIS](https://nsis.sourceforge.io), then in PowerShell:

    powershell -ExecutionPolicy Bypass -File build.ps1

Output goes to `dist/`. The program is self-contained, so users do not need .NET installed.
It is not code-signed, so Windows SmartScreen will warn about it.

## Use

- Adapter speed, ping, history and the connection list work as a normal user.
- Click **Enable per-app monitoring** for per-application bytes. Windows only lets administrators
  read kernel network events.
- Turn on the speed overlay in Settings or from the tray menu (Floating or On taskbar). Drag to move it.
  It hides during full-screen apps. The taskbar version is a window placed over the taskbar, so with
  centred or crowded taskbar icons you may need to drag it to a free spot.
- Windows 11 may hide the tray icon under the `^` arrow. Drag it onto the taskbar to keep it visible.
  Windows does not allow apps to put a text meter directly on the taskbar, so the speed is drawn
  into the tray icon.

## Extra features

- **Data plan:** set a monthly limit and renewal day in Settings. Warnings come at 80% and 100%.
  Only traffic seen while NetPulse runs is counted, so it can be lower than your provider's figure.
- **Block an app:** select it under Applications. This adds Windows Firewall rules, so it needs
  administrator rights and the firewall turned on. Programs inside the Windows folder cannot be blocked.
  Some apps move to a new folder when they update, and then need blocking again.
- **New app alert:** quiet for the first 24 hours while it learns your usual apps.
- **Speed test:** uses speed.cloudflare.com and can use up to about 300 MB per test.

## Architecture

    NetPulse.Core  (platform-neutral, tested)
      Accountant      per-PID bytes -> rates and totals
      CounterTracker  adapter counters -> deltas
      HistoryStore    hourly buckets in SQLite (winsqlite3.dll, part of Windows)
      KernelPayload   decodes kernel network events
      AlertEvaluator, Settings, Format, Log
    NetPulse.App   (Windows)
      Native/         ETW session, IP Helper tables, process and window information
      Services/       MonitorService (sampling thread), tray icons, startup
      MainWindow      dashboard, applications, history, settings

## What is measured

| Figure | Source |
|---|---|
| Overall speed and totals | Adapter byte counters (includes protocol headers) |
| Per-app speed and totals | Kernel TCP/UDP events with the owning PID (payload bytes) |

Nothing is divided or estimated between applications. The per-app sum is normally lower than the
adapter figure, because of headers, other protocols and any dropped events. Traffic to 127.0.0.1
and ::1 is ignored. Contents are never captured or decrypted.

The specification mentioned WFP. Event tracing is used instead because it gives per-process byte
counts without installing a driver.

## Known limits

- With a VPN, Automatic adapter mode may count traffic twice. Pick one adapter in Settings.
  A local proxy or VPN program may also appear as the app using the data.
- Windows does not list remote addresses for UDP sockets. UDP peers appear only with per-app
  monitoring on.
- History buckets are whole UTC hours. In time zones with a half-hour offset, day boundaries are
  approximate by up to 30 minutes.
- At most the last minute of history is lost if the program is killed.
- Data is stored in `%LOCALAPPDATA%\NetPulse` (or `.\data` in the portable version).

## Test checklist on Windows

1. Start normally: speeds move during a download and roughly match Task Manager > Performance.
2. Enable per-app monitoring: a browser download shows against the browser, and other apps do not rise.
3. Play a YouTube video (usually UDP): the browser shows traffic and UDP peers.
4. Close an app mid-download: it shows as Closed, then disappears after a minute.
5. Switch Wi-Fi off and on: no spike, and the status follows.
6. Pause, download something, resume: the paused data is not counted.
7. History, Export CSV, Reset, both themes, both tray modes.
8. Install, enable Start with Windows while elevated, sign out and in, then uninstall.
9. Overlay: both modes, drag, lock, opacity, full-screen video, auto-hidden taskbar, display scaling.
10. Data plan warnings, block and unblock a browser (and uninstall while blocked), speed test and cancel.
11. Leave it running for an hour and check CPU, memory and GDI objects in Task Manager.

If something fails, the log is in the data folder under `logs`.
