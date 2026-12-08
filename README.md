# aircurve

A personal fan and RGB control app for Windows. One place for fan curves, the AIO pump and lighting, with lighting that can follow the same temperatures as the fans.

![Overview](docs/overview.png)

## What it does

- **Fan curves on any sensor or mix of sensors.** For example "the hotter of CPU and GPU" for case fans, and coolant temperature for the pump.
- **Smooth behaviour.** Hysteresis (fans only slow down after a real drop) and separate speed-up and slow-down rates, so fans don't keep surging.
- **Safety first.**
  - If a sensor stops reporting, every fan that depends on it goes to 100% at once.
  - If CPU or GPU reaches the emergency temperature (90°C by default), every fan goes to 100% until it's 5°C lower.
  - When the service stops, fans go back to BIOS control. Windows restarts the service if it ever crashes.
  - Fans that read 0 RPM while they should be spinning show a warning.
- **Profiles** (Silent, Balanced, Gaming) that switch on automatically when an app you list is running, or by hand from the top bar or the tray.
- **Calibration** measures where each fan stops and starts, and sets a safe minimum.
- **Lighting** through OpenRGB: one color, off, or a temperature gradient. Each profile can have its own lighting.
- **Runs as a Windows service**, so the fans stay controlled with the window closed or before you log in. The tray icon changes color with temperature.

![Curve editor](docs/curves.png)

## How it's built

| Part | What it is |
| --- | --- |
| `src/Aircurve.Core` | Control loop, curves, safety rules, profiles, calibration. No Windows code, fully unit tested. |
| `src/Aircurve.Service` | Windows service. Reads sensors and sets fans with [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor), lighting through the [OpenRGB SDK](https://openrgb.org/sdk.html). Serves the dashboard and API on `http://127.0.0.1:47600`, reachable only from this PC. |
| `src/Aircurve.Desktop` | Tray icon and dashboard window (WebView2). |

Settings live in `C:\ProgramData\Aircurve\config.json`. On first start Aircurve finds your hardware and writes a starter config. The previous version is kept as `config.json.bak` on every save.

## Setting up this PC

The hardware is an MSI MAG Z690 Tomahawk WiFi, an NZXT Kraken X73, and Lian Li UNI FAN SL on a UNI HUB.

1. **Install PawnIO** from <https://pawnio.eu>. It's the signed driver LibreHardwareMonitor uses to reach the motherboard's fan chip (it replaced the old WinRing0 driver, which Windows Defender now blocks).
2. **Close NZXT CAM and L-Connect 3, and turn off their autostart.** Two programs controlling the same pump or hub will fight each other.
3. **Put the Lian Li UNI HUB in motherboard sync mode.** Connect the hub's "MB" cable to a motherboard fan header (for example SYS_FAN1). Then set the hub to follow the motherboard, either with the hub's sync setting or in L-Connect before you close it. The UNI FANs then follow that header, and Aircurve controls the header. All fans on the hub share one speed.
4. **Install OpenRGB** from <https://openrgb.org>. Open it, check that it lists the UNI HUB, the Kraken and the motherboard, then go to *SDK Server* and click *Start Server*. In *Settings*, turn on "Start at login", "Start minimized" and "Start server".
5. **In the BIOS (optional)**, leave the fan headers in PWM mode. Aircurve takes over from the BIOS curves while it runs.

## Installing

1. Open the latest run of the [build workflow](../../actions/workflows/build.yml) and download the **Aircurve-win-x64** artifact. Unzip it.
2. Right-click Start, open **Terminal (Admin)**, and run:
   ```powershell
   Set-ExecutionPolicy -Scope Process Bypass
   & "$HOME\Downloads\Aircurve-win-x64\install.ps1"
   ```
3. The dashboard opens and the tray icon appears next to the clock.

To remove it, run `uninstall.ps1` from `C:\Program Files\Aircurve` the same way.

## First test (about 10 minutes)

1. **Sensors tab:** check you see CPU, GPU and Kraken "Liquid" temperatures, and RPM for the fan headers and the pump. If there are no motherboard fans, PawnIO is missing or the service isn't running as administrator.
2. **Fans tab:** each row is a motherboard header or the Kraken pump. Rename them to what's plugged in (for example "Lian Li hub", "Radiator"). If the radiator fans are on the PUMP_FAN header, give that row a case-fan curve, not the pump curve.
3. **Calibrate** one fan at a time and listen. It goes to full speed, steps down until it stops, then finds where it starts again.
4. **Curves tab:** drag the points to taste and click *Save and apply*. The dashed line shows the current temperature.
5. **Safety check:** open `services.msc` and stop "Aircurve fan control". The fans should go back to how the BIOS runs them. Start it again afterwards.
6. **Lighting tab:** with OpenRGB running, the devices should change color as the temperature changes.

If something looks wrong, the service logs warnings to Windows Event Viewer under *Windows Logs → Application*, source "Aircurve.Service".

## Developing without the real hardware

```bash
dotnet test --project tests/Aircurve.Core.Tests
ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/Aircurve.Service -- --simulate --config ./dev-config.json
```

`--simulate` uses pretend hardware shaped like this PC (Nuvoton fan chip, Kraken pump, three RGB devices) and works on any OS. Open <http://127.0.0.1:47600>.

## API

All on `http://127.0.0.1:47600/api`. Anything other than GET needs the header `X-Aircurve: 1`, so web pages in a browser can't change your fans.

| Method | Path | |
| --- | --- | --- |
| GET | `/state` | Live temperatures, fan speeds, lights, active profile, warnings |
| GET | `/hardware` | Every sensor, fan control and RGB device found |
| GET / PUT | `/config` | Read or replace the config. PUT checks it first and returns `{ errors }` if it's wrong |
| POST | `/profile` | `{ "name": "Gaming" }` locks a profile; `{ "name": null }` goes back to auto |
| POST | `/calibrate/{fan}` | Starts calibrating one fan; GET `/calibrate` shows progress |

## Known limits

- Lian Li fan speed goes through a motherboard header, so all fans on the hub share one speed. Separate speeds per hub port would need a USB driver for the UNI HUB, which isn't written.
- It's only been run against simulated hardware so far. Sensor and fan names on the real board may differ from the simulation; the starter config uses whatever LibreHardwareMonitor reports.
