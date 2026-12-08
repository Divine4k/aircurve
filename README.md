# aircurve

A personal fan, lighting and hardware-monitor app for Windows. One app, nothing else to run next to it: fan curves, the AIO pump, the Lian Li hub, lighting that follows temperature, and a full list of every temperature in the PC.

![Overview](docs/overview.png)

## What it does

- **Fan curves on any sensor or mix of sensors.** For example "the hotter of CPU and GPU" for case fans, and coolant temperature for the pump.
- **Every fan in one place.** Motherboard headers, the Kraken pump, and each port of the Lian Li UNI HUB with its own speed.
- **Smooth behaviour.** Hysteresis (fans only slow down after a real drop) and separate speed-up and slow-down rates, so fans don't keep surging.
- **Safety first.**
  - If a sensor stops reporting, every fan that depends on it goes to 100% at once.
  - If CPU or GPU reaches the emergency temperature (90°C by default), every fan goes to 100% until it's 5°C lower.
  - When the service stops, motherboard fans go back to BIOS control and Lian Li ports go to a fixed 70%. Windows restarts the service if it ever crashes.
  - Fans that read 0 RPM while they should be spinning show a warning.
- **Profiles** (Silent, Balanced, Gaming) that switch on automatically when an app you list is running, or by hand from the top bar or the tray.
- **Calibration** measures where each fan stops and starts, and sets a safe minimum.
- **Built-in lighting** for the Lian Li hub (per port), the Kraken ring and logo, and optionally the MSI board: one color, off, or a temperature gradient. Each profile can have its own lighting.
- **Monitor page** with every temperature, fan speed, load, power, voltage and clock the PC reports, each with the lowest and highest value seen.
- **Runs as a Windows service**, so the fans stay controlled with the window closed or before you log in. The tray icon changes color with temperature.

![Monitor](docs/monitor.png)

![Curve editor](docs/curves.png)

## How it's built

| Part | What it is |
| --- | --- |
| `src/Aircurve.Core` | Control loop, curves, safety rules, profiles, calibration, and the USB drivers in `Devices/`. No Windows code, fully unit tested. |
| `src/Aircurve.Service` | Windows service. Serves the dashboard and API on `http://127.0.0.1:47600`, reachable only from this PC. |
| `src/Aircurve.Desktop` | Tray icon and dashboard window (WebView2). |

Where each reading and control comes from:

| Hardware | How |
| --- | --- |
| Motherboard fans, CPU, GPU, drives, voltages | The [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) library, built into the service. It needs the PawnIO driver, which the installer sets up. |
| NZXT Kraken pump and coolant temperature | LibreHardwareMonitor |
| NZXT Kraken ring and logo lighting | Aircurve's own driver (`KrakenX3Lights`) |
| Lian Li UNI HUB speed, RPM and lighting | Aircurve's own driver (`LianLiUniHub`) |
| MSI board LEDs and RGB headers | Aircurve's own driver (`MsiMysticLight`), off until you turn it on in Settings |

None of these vendors publish their USB commands. The drivers here are new code, written from what the [uni-sync](https://github.com/EightB1ts/uni-sync), [liquidctl](https://github.com/liquidctl/liquidctl) and [OpenRGB](https://openrgb.org) projects worked out and documented.

Settings live in `C:\ProgramData\Aircurve\config.json`. On first start Aircurve finds your hardware and writes a starter config. The previous version is kept as `config.json.bak` on every save.

## Installing

The hardware this is set up for: MSI MAG Z690 Tomahawk WiFi, NZXT Kraken X73, Lian Li UNI FAN SL on a UNI HUB.

1. **Close NZXT CAM and L-Connect and stop them starting with Windows** (or uninstall them). Two programs can't control the same pump or hub.
2. Download **AircurveSetup.exe** from the [latest release](../../releases/latest) and run it.
3. Pick where to install it, and whether you want the tray icon at startup and a desktop shortcut.

Setup adds the PawnIO driver if it's missing, installs the background service, and opens the dashboard.

## Updating

Every change pushed to this repository is built into a new release. When one is available, an **Update** button appears in the top bar and under *Settings → Updates*. One click downloads the new setup and installs it silently; Aircurve restarts by itself in under a minute and keeps your settings.

While this repository is private, GitHub only lets signed-in people download releases. Either make the repository public, or create a [fine-grained token](https://github.com/settings/personal-access-tokens/new) with read-only "Contents" access to this repository and paste it under *Settings → Updates*.

## Uninstalling

Use *Windows Settings → Apps → Installed apps → Aircurve → Uninstall*. It removes everything: the service, the program folder, your settings in `C:\ProgramData\Aircurve`, the window's data in `%LOCALAPPDATA%\Aircurve`, the startup entry, the shortcuts, and the PawnIO driver if Aircurve's setup was what installed it. Fans go back to BIOS control.

## First test (about 10 minutes)

1. **Settings tab, "USB devices Aircurve found":** the Lian Li UNI HUB and NZXT Kraken should be listed. If one says "Not found", its vendor app is probably still running.
2. **Settings tab, "Lian Li UNI HUB":** set how many fans are on each hub port, 0 for an empty port. Save.
3. **Monitor tab:** check you see CPU, GPU and Kraken "Liquid" temperatures, and RPM for the motherboard headers, the pump and the Lian Li ports. If there are no motherboard fans, the PawnIO driver didn't install.
4. **Fans tab:** each row is a motherboard header, the Kraken pump or a Lian Li port. Rename them to what's plugged in (for example "Front intake", "Radiator"). Remove rows for headers with nothing on them. If the radiator fans are on the PUMP_FAN header, give that row a case-fan curve, not the pump curve.
5. **Calibrate** one fan at a time and listen. It goes to full speed, steps down until it stops, then finds where it starts again.
6. **Curves tab:** drag the points to taste and click *Save and apply*. The dashed line shows the current temperature.
7. **Lighting tab:** the Lian Li ports and the Kraken should be listed and change color as the temperature changes.
8. **Safety check:** open `services.msc` and stop "Aircurve fan control". Motherboard fans should go back to how the BIOS runs them, and Lian Li fans to a steady medium speed. Start it again afterwards.

If something looks wrong, the service logs warnings to Windows Event Viewer under *Windows Logs → Application*, source "Aircurve.Service".

## Developing without the real hardware

```bash
dotnet test --project tests/Aircurve.Core.Tests
ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/Aircurve.Service -- --simulate --config ./dev-config.json
```

`--simulate` uses pretend hardware shaped like this PC (Nuvoton fan chip, Kraken pump, Lian Li hub) and works on any OS. Open <http://127.0.0.1:47600>.

## API

All on `http://127.0.0.1:47600/api`. Anything other than GET needs the header `X-Aircurve: 1`, so web pages in a browser can't change your fans.

| Method | Path | |
| --- | --- | --- |
| GET | `/state` | Live temperatures, fan speeds, lights, active profile, warnings |
| GET | `/hardware` | Every sensor, fan control and RGB device found |
| GET / PUT | `/config` | Read or replace the config. PUT checks it first and returns `{ errors }` if it's wrong |
| POST | `/profile` | `{ "name": "Gaming" }` locks a profile; `{ "name": null }` goes back to auto |
| GET | `/devices` | The USB devices Aircurve's own drivers can see |
| GET | `/update` | Installed and newest version, and update progress |
| POST | `/update/check`, `/update/install` | Look for a new release; download and install it |
| POST | `/monitor/reset` | Starts the lowest and highest values again |
| POST | `/calibrate/{fan}` | Starts calibrating one fan; GET `/calibrate` shows progress |

## Known limits

- **Not yet run on the real PC.** Everything is tested against simulated hardware and against recorded command layouts, not against the actual hub, Kraken and board. Expect a round or two of fixes.
- **Lian Li hub:** the hub can't run UNI FAN SL below about 800 RPM or stop them, so 0% means 800 RPM. All fans on one port share a speed. If the service is killed without a clean stop, the hub keeps the last speed it was given until the service restarts (a few seconds).
- **Lian Li lighting** is one color per port for now, no per-LED effects.
- **MSI lighting** is off by default. It covers the board's own LEDs and the JRGB1, JRAINBOW1 and JRAINBOW2 headers.
- RAM, GPU and keyboard or mouse lighting aren't covered yet.
