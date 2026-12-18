# Changelog

## 1.0.0 — 2026-12-18

First public release.

### Works with (almost) any UPS
- Megatec Q1 over serial / USB-serial (verified on an SVC online UPS).
- Voltronic PI, APC Smart, standard USB HID power devices (through Windows' own UPS driver), and Megatec over USB HID.
- **Learn mode** for UPSes it doesn't recognise. You unplug and replug the data cable, then cut the power for 15 seconds, and it finds the on-battery signal and saves a profile.
- Remembers where the UPS was found and connects there first. It spots the UPS maker's software holding the port and offers to stop it.

### Shutdown that works
- Wait → countdown → your steps → close every other app → forced power-off, shown as one editable timeline.
- Steps: run a program (as you, not as admin), close an app, wait for it to exit, press keys, click a recorded position, pause. A step can be conditional on an app running.
- One-click suggestions for installed apps: Steam, Xtreme Download Manager, IDM, Free Download Manager, qBittorrent, Epic Games Launcher.
- Every other app gets Windows' "session ending, save now" message before anything is ended. The "apps are preventing shutdown" screen can be turned off for all shutdowns.
- Low-battery safety by charge %. It uses the UPS's own figure when it reports one, and estimates from voltage otherwise.
- Forced power-off, with a kernel-level fallback if Windows hangs. Hibernate is optional.
- Sign-in report: what happened, how each step went, and whether Windows confirmed a clean shutdown (Kernel-General 13 / Kernel-Power 41 / EventLog 6008).

### A new interface
- Dashboard with power flow, battery, live readings, a 15-minute chart and recent events.
- Settings rewritten in plain language, with advanced options tucked away.
- Welcome tour on first start; test outages to rehearse safely.

### Installer
- `Setup.exe` installs to Program Files, adds a Start-menu entry and an uninstaller in *Settings → Apps*, and registers the start-with-Windows task.
- Closes a running copy before upgrading and keeps your settings. Settings from the 0.x test builds are migrated automatically.
