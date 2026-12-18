# Blackout Butler 1.0.0

**Tidies up and turns the lights off before the battery does.**

Blackout Butler watches your UPS. When the power fails, it ignores short blips, counts down, closes Steam, download managers and games properly, asks every other app to save, then shuts Windows down. Nothing can hold the shutdown up. At your next sign-in it tells you how it went.

### Download
- **BlackoutButler-1.0.0-Setup.exe** — recommended. Installs to Program Files and starts with Windows.
- **BlackoutButler-1.0.0-portable.zip** — the same app as a single exe. Keep it in an admin-only folder.

Windows 10/11, 64-bit. The window uses the WebView2 Runtime (built into Windows 11). Protection works without it.

### Highlights
- Works with Megatec, Voltronic, APC Smart, standard USB HID UPSes and Megatec-over-USB. **Learn mode** teaches it unknown USB UPSes in about a minute.
- A visual timeline of exactly what happens when the power fails, and how long it takes.
- One-click shutdown steps for Steam, XDM, IDM, FDM, qBittorrent and Epic.
- Low-battery safety, a countdown that doesn't steal focus from your game, test outages, and a sign-in report.

Only the Megatec serial protocol is verified on real hardware so far (SVC online UPS). The others are built from protocol documentation and tested against simulators. Please [open an issue](../../issues) with your UPS model and `BlackoutButler.exe --selftest` output if yours doesn't work, or if it does!

Made by Adromedary · MIT licence
