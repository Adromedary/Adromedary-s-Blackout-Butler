<p align="center">
  <img src="docs/icon.png" width="96" alt="Blackout Butler icon">
</p>

<h1 align="center">Blackout Butler</h1>

<p align="center"><b>Tidies up and turns the lights off before the battery does.</b><br>
A UPS monitor for Windows that closes your apps properly and shuts the PC down safely when the power fails.</p>

<p align="center">
  <a href="../../releases/latest">Download</a> ·
  <a href="#supported-upses">Supported UPSes</a> ·
  <a href="#how-it-works">How it works</a> ·
  <a href="#faq">FAQ</a> ·
  <a href="#building">Building</a>
</p>

<p align="center"><img src="docs/screenshots/dashboard.png" alt="Dashboard" width="860"></p>

---

## Why

The software that comes with most UPSes is clunky. When the power fails, a good shutdown needs more than a timer:

- **Downloads and games need to stop cleanly.** Steam, download managers and games should be asked to save and quit first, not killed mid-write.
- **Nothing should be able to block the shutdown.** That includes Windows' *"these apps are preventing shutdown"* screen when nobody is there to click it.
- **Short blips should be ignored.** Switching between the grid and a generator shouldn't shut your PC down.
- **You should know afterwards what happened.**

Blackout Butler handles all four.

## Features

- **Reads your UPS over USB or serial.** It shows input/output voltage, load, battery, temperature and runtime (whatever your UPS reports), with a live 15-minute chart.
- **A visual timeline** of what happens when the power fails: *wait → countdown → your steps → close other apps → power off*. It shows the total time and checks it against your battery.
- **Before-shutdown steps:**
  - exit Steam cleanly;
  - close XDM, IDM, FDM, qBittorrent or Epic Games Launcher;
  - press keys in a window (`Ctrl+S`, `Alt+F4`…);
  - click a button you recorded;
  - run any program or script.

  Installed apps are detected and offered as one-click suggestions.
- **Closes every other app politely.** After your steps, each open app gets the same "save and quit" message Windows sends at shutdown, then the stragglers are ended. Windows' own processes are never touched.
- **A forced shutdown that can't be blocked**, with a kernel-level power-off as a last resort.
- **Low-battery safety:** it shuts down at once below a charge you choose. It also trusts the UPS's own low-battery alarm.
- **Ignores blips:** short power cuts (generator switch-overs) are ignored silently.
- **A countdown window** that doesn't steal focus from your game, with *Cancel* and *Shut down now*.
- **A report at your next sign-in.** It shows what happened and confirms from the Windows event log that the shutdown finished cleanly.
- **Learn mode for unknown UPSes.** You unplug and replug the UPS's USB cable, then cut the power for 15 seconds. It works out how your UPS reports a power cut and remembers it.
- **Test outages:** rehearse the whole thing (countdown and your steps for real) without shutting down.
- **UPS controls:** mute the beeper (with quiet hours), run a battery self-test, and optionally switch the UPS itself off after the PC is down.
- **History:** every power event, kept as a CSV you can open in Excel.

<table>
<tr><td><img src="docs/screenshots/protection.png" alt="Protection settings with the timeline"></td><td><img src="docs/screenshots/before-shutdown.png" alt="Before-shutdown steps"></td></tr>
<tr><td><img src="docs/screenshots/countdown.png" alt="A test outage counting down"></td><td><img src="docs/screenshots/my-ups.png" alt="UPS page"></td></tr>
<tr><td><img src="docs/screenshots/welcome.png" alt="Welcome tour"></td><td><img src="docs/screenshots/learn.png" alt="Learn mode result"></td></tr>
</table>

## Install

1. Download **`BlackoutButler-1.0.0-Setup.exe`** from the [latest release](../../releases/latest) and run it.
2. Setup installs to `C:\Program Files\Blackout Butler` and registers a startup task, so it starts with Windows with admin rights and no UAC prompt. It also adds it to *Settings → Apps*.
3. On first start, a short welcome tour finds your UPS, asks how long to wait, and suggests which apps to close.

> **Already running your UPS maker's software?** Only one program can talk to a UPS at a time. Blackout Butler finds that software's service and offers to stop it (*My UPS → Other UPS software*).

Requirements:
- Windows 10 or 11, 64-bit.
- For the window (dashboard and settings): the Microsoft Edge WebView2 Runtime. It's built into Windows 11, and Setup links to it if it's missing. **Protection itself works without it**, from the tray icon.

A portable `BlackoutButler.exe` is attached to each release too. Put it in a folder only admins can write to: it runs with admin rights at sign-in.

## Supported UPSes

| Connection | Protocol | Typical brands | Status |
|---|---|---|---|
| USB-serial cable (CH340, PL2303…) or RS-232 | **Megatec Q1** | SVC, Mustek, Powercom, Kstar, many unbranded and OEM units | ✅ Verified on real hardware (SVC online UPS, firmware R1.00.48) |
| USB-serial / RS-232 | **Voltronic "PI" (QPI/QMOD/QGS)** | Voltronic Power and its OEMs (many online UPSes) | 🟡 From published protocol docs, simulator-tested |
| RS-232 (APC 940-0024 cable) | **APC Smart** | Older APC Smart-UPS | 🟡 From published protocol docs, simulator-tested |
| USB | **Standard HID Power Device** (via Windows' own UPS driver) | APC Back-UPS, CyberPower, Eaton, most branded USB UPSes | 🟡 Uses Windows' power status; simulator-tested |
| USB | **Megatec over HID** (Cypress-style, VID 0665 and relatives) | Budget USB UPSes | 🟡 From the NUT project's driver notes, simulator-tested |
| USB | **Learned profile** | Anything that reports power loss over USB | 🟡 Learn mode, simulator-tested |

🟡 means the code follows the protocol documentation and passes tests against simulated devices, but hasn't been confirmed on that hardware yet. **If you have one, please [report how it went](../../issues)** with your UPS model and the file from `BlackoutButler.exe --selftest`.

## How it works

```
Power fails
   │
   ├─ wait (grace)       ignore blips, e.g. generator switch-over        default 5 s, silent
   ├─ countdown          window with Cancel / Shut down now               default 30 s
   ├─ your steps         Steam -shutdown, close XDM, keys, clicks…        each with a timeout
   ├─ close other apps   WM_QUERYENDSESSION/WM_ENDSESSION → wait → end    default ≤10 s
   └─ power off          ExitWindowsEx(POWEROFF|FORCE) → NtShutdownSystem if Windows hangs
Power returns at any point before the power-off → everything stops, your PC keeps running.
Battery low at any point → straight to "close other apps → power off".
```

Under the hood:

- **The decision-making** is a small state machine (`PowerEngine`) that never touches Windows. It's driven by UPS readings and a clock, and every path through it is unit-tested.
- **The UPS connection** runs on its own thread (`UpsMonitor`). It tries each known protocol on each port, remembers where it found the UPS, reconnects after failures, and steps aside for Learn mode.
- **The window** is HTML hosted in WebView2, talking to the app over a small JSON bridge. The countdown window and the shutdown itself are native code, so protection never depends on the browser component.
- **Files:**
  - Settings live in `%LOCALAPPDATA%\BlackoutButler\settings.json`.
  - Logs go to `…\logs\`, kept for 30 days.
  - Outage history goes to `…\outages.csv`.

## FAQ

**Will it kill my download?**
Your steps come first. Steam is asked to exit (`steam.exe -shutdown`), and download managers are asked to close and given time to save. Only then does every other app get Windows' standard "the session is ending, save now" message. Apps that are still running after that are ended.

**Why does it need admin rights?**
It needs them to stop the UPS maker's service, to send keys to apps that run as admin, and to register the startup task. Programs you add as steps still run *as you*, not as admin.

**What if Blackout Butler crashes or isn't running?**
Then nothing protects the PC, as with any UPS software. The sign-in report warns you about any shutdown that wasn't clean.

**My UPS isn't found.**
1. Check the data cable: many UPSes ship with a USB cable separate from the power cord.
2. Stop the maker's software: *My UPS → Other UPS software*.
3. Try *Find my UPS step by step*.
4. Still stuck? Open an issue with the output of `BlackoutButler.exe --selftest`.

**Can it turn the PC back on when power returns?**
That's a BIOS setting ("Restore on AC power loss"). Blackout Butler can tell the UPS to switch itself off after the PC shuts down (*My UPS → Tests & maintenance*). When mains returns, the UPS turns back on, and a PC with that BIOS setting boots.

## Command line

| Option | What it does |
|---|---|
| `--tray` | Start hidden in the tray (used by the startup task) |
| `--selftest [file]` | Read-only diagnostics: ports, USB devices, services, last-shutdown verdict, UPS detection. Writes a report |
| `--install-task` | Register the start-with-Windows task (admin) |
| `--uninstall-cleanup` | Remove the task and undo Windows tweaks (used by the uninstaller) |
| `--exit` | Ask a running copy to exit |
| `--devtools` | Enable the WebView2 developer tools in the window |

## Building

You need the .NET 8 SDK. The installer additionally needs NSIS 3.

```powershell
dotnet test tests/BlackoutButler.Tests
dotnet publish src/BlackoutButler -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish
makensis -DVERSION=1.0.0 -DSRCDIR=..\publish -DOUTDIR=..\dist installer\BlackoutButler.nsi
```

The interface is a single file, `src/BlackoutButler/Web/index.html`. Open it in a browser and it runs against a built-in mock UPS, so you can work on the UI without Windows or a UPS. Some useful URL fragments:
- `#page=protect`
- `#sim=12` (a test outage, 12 s in)
- `#welcome=2`
- `#learn=1`

Releases are built by [GitHub Actions](.github/workflows/build.yml) on every `v*` tag.

```
src/BlackoutButler.Core/   protocols, drivers, the decision engine, Learn-mode analysis (platform-neutral)
src/BlackoutButler/        Windows app: USB HID, serial catalog, tray, WebView2 window, steps, shutdown
tests/                     xUnit tests (run on any OS)
installer/                 NSIS script
tools/ups_probe.ps1        stand-alone PowerShell probe for serial UPSes
```

## Credits

Made by **Adromedary**. Protocol details for the Voltronic, APC Smart and Megatec-over-USB drivers follow the public documentation collected by the [Network UPS Tools](https://networkupstools.org/) project. Blackout Butler shares no code with it.

Licensed under the [MIT licence](LICENSE).
