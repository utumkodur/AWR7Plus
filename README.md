AWR7+ is an independent, 100% driverless hardware control utility for the Dell Alienware Aurora R7. It replaces the need for vendor control software by talking directly to the machine's standard Windows WMI/ACPI interfaces. No kernel driver is required or bundled: every core module (`LEDS`, `THERMALS`, `SENSORS`, `MISC`) runs entirely in user-mode, and the optional `TUNING` extension activates only when the user separately installs the signed PawnIO driver and `IntelMSR.bin` module.

> **This project is not affiliated with, endorsed by, or connected to Dell Inc. or Alienware. Hardware control is performed via standard Windows WMI/ACPI interfaces. Use at your own risk.**

Current release: **v4.0.13**.

## Main Features

- **100% driverless architecture** — uses native Windows WMI/ACPI (`root\WMI` via `Microsoft.Management.Infrastructure` `CimSession`), `pdh.dll`, `kernel32`/`powrprof`, `IOCTL_STORAGE_QUERY_PROPERTY`, and vendor user-mode GPU APIs only. Zero kernel drivers (`WinRing0`, `InpOutx64`, etc.), fully compatible with HVCI and anti-cheat systems. Without the optional PawnIO extension the entire feature set still runs in user-mode with no kernel driver installed.
- **Optional `TUNING` module (PawnIO / `IntelMSR.bin`, v4.0.0)** — a strictly optional soft dependency that unlocks live MSR telemetry (package/IA power, core VID, package-die/per-core DTS temperatures, throttle-limit reasons) and full FIVR/MSR controls (voltage offsets, turbo and ring ratios, AVX2 offset, `PL1`/`PL2`/`Tau`, `IccMax`, Speed Shift EPP, BD PROCHOT). `PawnIOLib.dll` and `IntelMSR.bin` are loaded dynamically from the host and are never bundled; without them the tab is disabled and every MSR-only reading stays `--`.
- **`CPU Core` (Package Die DTS) sensor** — the processor's own digital thermal sensor is exposed as a first-class sensor source for fan curves, `MAX / All`, `TEMP ALERT`, the `THERMALS` header and the tray tooltip. It requires the optional PawnIO transport; the driverless `MB: CPU Zone` remains the default fan-curve source and `CPU: Smart Zone` stays available.
- **Fan control & curve editor (`THERMALS`)** — full `0–100%` PWM control for `CPU_FAN`, `TOP_FAN`, and `FRONT_FAN` with interactive curves (up to 20 nodes, drag/click/wheel editing, `SILENT` / `BALANCED` / `FULL` presets, `RESET CURVE`), instant `FIXED` duty mode (Enter / mouse wheel / LostFocus), configurable hysteresis, asymmetric rise/fall smoothing, `ZERO RPM` kickstart, SATA-hub `RPM FILTER`, `COPY TO`, and custom per-fan names. Edits preview live with a `MODIFIED` badge and global `ACCEPT` / `DISCARD` commit bar.
- **`CPU: Smart Zone` virtual sensor & Lead-Lag observer (v3.9.0)** — driverless virtual CPU-zone source (`SensorId.CpuSmart`) that fuses the motherboard `MB: CPU Zone` thermistor with smoothed CPU load (`GetSystemTimes`) and Speed Shift / Turbo-aware effective clock (`pdh.dll`), anchored against `MB: Case Amb` via a Lead-Lag envelope so heat-soaked boards never double-count offsets. Includes `FAST`, `BALANCED`, `DAMPED`, and `CUSTOM` presets in the header (`config.json`-persisted). The v3.12.0 power model adds a concave partial-load curve, a capped Turbo component for 2–4 thread game loads, and adaptive cooling that shortens the fan tail after brief background spikes.
- **Driverless `GPU Core` & `PUMP_FAN` monitoring** — reads real graphics silicon core temperatures dynamically via user-mode **NVML → NVAPI → AMD ADL** (no kernel driver) for fan curves, header telemetry, `MAX / All`, `TEMP ALERT`, and the tray tooltip. Dedicated `PUMP_FAN` status is monitored read-only (`ON`/`OFF`) in the header and by `TEMP ALERT` without exposing an unsupported pump PWM channel.
- **`TEMP ALERT` & `EMERGENCY BOOST` safety system** — continuously monitors physical thermal sensors, `GPU Core`, drives, and AIO pump state (even while `CPU: Smart Zone` is used for fan curves). On overheat or a genuine pump `ON -> OFF` transition, pulses chassis LEDs red (volatile frames only) and smoothly ramps all three PWM channels to `100%` via the inline `BOOST` override, temporarily suspending `BIOS AUTO` and restoring it once cleared. A `PUMP_FAN` header that is `OFF` from boot (air-cooled system, no AIO) never raises a false pump alarm; the guard re-arms after sleep/resume.
- **Cold-boot & sleep/resume safety** — pre-loads PWM targets before unlocking Manual mode (`0x00000201`) to prevent cold-boot spin-up spikes, restores `BIOS AUTO` (`0x00000101`) on exit/logoff/shutdown/errors, never calls forbidden opcodes (`0x08`/`0x09`) or OC-clearing CMOS methods (`0x0E`/`0x0F`), and automatically recreates the `CimSession` and re-arms PWM on `_WAK` sleep/resume.
- **24-bit RGB lighting & `THERMAL LUMINANCE` (`LEDS`)** — per-zone control (`FRONT EMBLEM`, `LEFT PANEL`, `RIGHT PANEL`) with `Gamma 2.2`, 11 hardware brightness steps, volatile smooth fades (preserving firmware CMOS), `ON`/`OFF` zone toggles, `SYNC TO ALL`, 5 recent custom color slots, and optional **Thermal Luminance** that scales LED intensity (`35–100%`) by temperature while keeping the chosen hue.
- **Hierarchical telemetry (`SENSORS`)** — HWiNFO-style grouped table (`GPU Core`, `Motherboard Sensors`, `Storage / Drives`, `Fan Speeds`, `Duty Cycle`, `CPU`, `GPU`, `RAM`) with `CURRENT`, `MIN`, `MAX`, `AVERAGE`, culture-invariant formatting, `FREEZE`, `RESET STATS`, `.TXT` report export, and cached-handle NVMe/storage probing (skipping sleeping HDDs and unsupported SATA devices).
- **Read-only safety lock & portable diagnostics (v3.10.0)** — on any host that is not a verified Aurora R7 (`0VDT73` / `DELL SHADOWCAT`), every hardware write is suppressed at the WMI layer, the `LEDS` / `THERMALS` tabs and all tray write actions are disabled, and `MISC` opens with a safety banner. `EXPORT DIAGNOSTICS` now produces a self-contained `.zip` with an explicit `DSDT.aml`, unique `SSDT` tables, a read-only `root\WMI` / SMBIOS / PnP inventory and `[REDACTED]` owner/user fields, strictly excluding `MSDM` / `SLIC` and serial numbers — ready to attach to a public GitHub issue.
- **Profiles, diagnostics & fluid DPI scaling** — JSON profiles with `EXPORT` / `IMPORT` for both `LEDS` and `THERMALS`, a dark `MISC` hardware/register map (`Super I/O`, `I2C1`, `CMOS`, `PHYSICAL DRIVES`, `COPY`, `AUTO-SCROLL` console, `EXPORT DIAGNOSTICS` excluding `MSDM`/OEM keys), dynamic Task Scheduler/HKLM autostart (`--tray`), native edge-to-edge scaling (`1280x760` through `1080p`/`1440p`/`4K`), and a low-overhead compositor render diet (`18 FPS` capped animations, frozen curve resources).
- **System tray integration** — Power Core icon colored by `FRONT EMBLEM`, 4-line 127-character Win32 tooltip (`LED`, `Thermal`, `CPU`, `GPU`), inline `[MIN] ---o--- [MAX]` brightness slider, quick global colors/profiles, and `Manual PWM` / `BIOS Auto` switching with immediate persistence.

## Optional Module: TUNING (PawnIO / IntelMSR)

The `TUNING` module is a strictly optional local extension. AWR7+ remains 100% driverless by default: without PawnIO the tab shows a disabled card grid, MSR-only rows read `--`, and every core module continues to run entirely in user-mode with no kernel driver, no `Ring0` library, and no HVCI or anti-cheat conflicts. AWR7+ never downloads, bundles, or ships `PawnIO.sys`, `PawnIOLib.dll`, `IntelMSR.bin`, or any other kernel-driver binary; the codebase stays purely MIT-licensed.

### What it unlocks

- **Live MSR telemetry** in `SENSORS` and `THERMALS`: CPU Package Power (W) and IA Cores Power (W) from RAPL, CPU Core VID (V), CPU Package Die and per-core DTS temperatures (°C), and hardware throttle-limit reasons (`THERMAL`, `PL1/PL2`, `EDP/CURRENT`). A badge is bright while the limit is active and turns dim amber when the limit only latched earlier (`MSR 0x64F` / `0x6B1` log bits); `CLEAR` resets those logs, falling back to a software baseline when the module keeps the registers read-only. The Package Die reading is exposed directly as the `CPU Core` sensor source for fan curves, `MAX / All`, `TEMP ALERT`, the `THERMALS` header and the tray tooltip.
- **Full FIVR and MSR controls** in the `TUNING` tab: IA Core / Ring / iGPU voltage offsets (`S11.0.10V`, Adaptive and Static modes), per-core Turbo Ratio multipliers (`MSR 0x1AD`) with Sync All Cores, Ring/Uncore ratios (`MSR 0x620`), AVX2 negative ratio offset, Package Power Limits (`PL1` / `PL2` / `Tau` via `MSR 0x610`), TCC Activation Offset (`MSR 0x1A2` bits 27:24, lowers the throttle point below TjMax; needs `IntelMSR.bin` 0.2.12 or later), VR Current Limit (`IccMax`), Speed Shift EPP (`MSR 0x774`), BD PROCHOT toggle, JSON tuning profiles under `profiles\tuning\`, and optional S3/S4 resume (`_WAK`) re-apply.

### TUNING switch (opt-in, OFF by default)

The optional **PawnIO** switch in the TUNING tab is disabled by default and its state is persisted in `config.json` (`PawnIoEnabled`), so the choice survives a restart. When OFF, no PawnIO module or driver is loaded — there is no access to CPU die telemetry (MSR 0x64F/0x6B1) and all MSR controls remain inactive. Loading a saved tuning profile switches the backend ON only when that profile sets `"AutoEnablePawnIo": true` (the default, and what older profiles without the field mean); `APPLY NOW` keeps its original contract and writes only when the backend is already ready, so switch PawnIO ON first. The core modules (`LEDS`, `THERMALS`, `SENSORS`, `MISC`) continue running entirely in user-mode without any kernel driver involvement.

### Setup

1. Install the official signed PawnIO driver from [pawnio.eu](https://pawnio.eu/) (or run `winget install -e --id namazso.PawnIO`).
2. Download the signed `IntelMSR.bin` module from [namazso/PawnIO.Modules Releases](https://github.com/namazso/PawnIO.Modules/releases) and place it in `C:\Program Files\PawnIO\modules\IntelMSR.bin` (or `<AWR7Plus_dir>\modules\IntelMSR.bin`).
3. *(Optional, for locked Dell Z370 boards)* Unlock `Overclocking Lock` (`0x5D6`) and `CFG Lock` (`0x527`) in UEFI NVRAM using the companion hardware-verified scripts in [utumkodur/AWR7_NVRAM](https://github.com/utumkodur/AWR7_NVRAM).

### Safety & overclocking disclaimer

Voltage, frequency, current, and power-limit modifications are performed entirely at your own risk and can make the system unstable or unbootable. `Apply active tuning profile on startup` is disabled by default to prevent boot loops from an unstable undervolt or overclock; enable it only after validating the profile manually. Set `"AutoEnablePawnIo": false` in a profile to keep the optional driver closed even when that profile is loaded or replayed at startup. As a last line of defence, a startup apply that does not survive 90 seconds twice in a row switches the opt-in off automatically (marker `profiles\tuning\.startup-apply.state`) instead of trying a third time. AWR7+ is an independent project and is not affiliated with, endorsed by, or connected to Dell Inc., Alienware, or Intel.

## Screenshots

Captures of the most recent release:

![LEDS control — per-zone power buttons, one-line status and recent custom colours](docs/screenshots/leds.png)

![Thermals and fan curves](docs/screenshots/thermals.png)

![TUNING / OC controls](docs/screenshots/tuning.png)

![CPU TEST](docs/screenshots/test.png)

![Sensors and telemetry — invariant formatting and per-row tooltips](docs/screenshots/sensors.png)

![MISC and system details — subsystem COPY and AUTO-SCROLL console](docs/screenshots/misc.png)

## Requirements

- Dell / Alienware Aurora R7 (`DELL SHADOWCAT`) with its firmware WMI interface available through `wmiacpi.sys`.
- Other Aurora models (R5 / R6 / R8 / R9–R12) and unrecognised boards currently launch in read-only diagnostic mode: telemetry and EXPORT DIAGNOSTICS work, while every hardware write control is locked. Diagnostic dumps from R5–R8 will help evaluate direct WMI/ACPI support for earlier Shadowcat-era boards (whereas R9–R12 moved RGB to USB HID and use a different thermal WMI protocol, and unfortunately will not be supported).
- - Windows 10 or Windows 11, x64.
- Administrator elevation; the manifest requests `requireAdministrator`.

The published build is a self-contained single-file executable, so no .NET runtime installation is required.

## Install and run

1. Download `AWR7Plus.exe` from the Releases page of the `AWR7Plus` repository.
2. Right-click the file and choose **Run as administrator**.
3. Windows SmartScreen may report that an unsigned open-source executable is from an unknown publisher. This is expected for unsigned community builds; review the source and hashes before choosing **More info → Run anyway**.

Build from source with:

```powershell
.\build.ps1
```

The script generates version metadata from `version.json`, builds the solution and publishes to `publish\`. Set `AWR7PLUS_DOTNET` if the .NET 10 SDK is not on `PATH`.

## Performance & soak-test profiler

For long-term stability testing or for reporting resource issues on other Aurora models (R5–R8), the repository includes a standalone, read-only, zero-WMI PowerShell profiler (`v2.4`) in `tools/AWR7Plus-PERFMONITOR.ps1`.

It self-elevates, runs at `BelowNormal` priority and reads native Win32 counters (`GetProcessIoCounters`, `GetGuiResources`) without issuing any WMI/CIM query in the sampling loop, so it never adds `WmiPrvSE.exe` load of its own. Each sample records CPU (single-core and all-core), Private RAM, Working Set, OS/GDI/USER handles, thread count, disk I/O (ops/s and KB/s) and every `WmiPrvSE.exe` instance into a culture-invariant CSV, alongside a plain-text summary report.

Leak attribution is warm-up aware and burst-tolerant: the reference level is the median of the *quietest* 10-minute window measured after the warm-up, so a post-launch handle ratchet, a profile apply or `WmiPrvSE.exe` churn can never define the baseline — the summary still reports how far the first window sat above that resting level. Growth is expressed as a handles/min regression, the summary reports the longest run of consecutive 10-minute windows that grew, and a step detector reports jumps of ≥ 15 handles per sample together with the application log line captured next to it. Annotations appended to `markers.txt`, plus every new non-`Hardware` line from `awr7plus_YYYYMMDD.log`, are merged into the CSV `Marker` column and the event log; sampling gaps (system suspend/resume) are flagged as warnings.

Per-type handle attribution is optional and uses Sysinternals **handle.exe**. AWR7+ does not bundle or redistribute it — the Sysinternals license terms do not permit publishing the software for others to copy or transferring it to a third party. Download it yourself from <https://learn.microsoft.com/sysinternals/downloads/handle> and place `handle.exe` in `tools\handle\` (or add it to `PATH`); the profiler picks it up automatically. Without it, everything except the `HANDLE TYPES` table still works.

```powershell
# Default: 5-second sampling, runs until Ctrl+C, logs to tools\diag_logs
.\tools\AWR7Plus-PERFMONITOR.ps1

# 4-hour soak with per-type handle snapshots every minute (the warm-up only skips the launch burst)
.\tools\AWR7Plus-PERFMONITOR.ps1 -Label A1-idle -DurationMinutes 240 -HandleSnapshotSec 60

# Timestamp an action from a second terminal (enters the CSV Marker column)
"switch -> SENSORS" | Add-Content -LiteralPath .\tools\diag_logs\markers.txt -Encoding UTF8
```

Each session writes `AWR7Plus_Perf_*.csv`, `AWR7Plus_Handles_*.csv` (per-type snapshots), `AWR7Plus_Events_*.log` and `AWR7Plus_Summary_*.txt` to `tools\diag_logs\` (or `-LogDir`). The folder is git-ignored, so the logs stay local and can be attached directly to a GitHub issue. Stop the session with `Ctrl+C` — that finalizes the summary report; closing the console window with `X` keeps the raw CSVs (flushed every ~30 s) but skips the report. If script execution is blocked by policy, start it with `powershell -ExecutionPolicy Bypass -File .\tools\AWR7Plus-PERFMONITOR.ps1`.

For reproducing and verifying specific handle leaks (e.g., the SENSORS view-recreation leak), the repository also includes a dedicated reproduction script: `tools/AWR7Plus-HandleLeakRepro.ps1`. This script automates the detection of handle growth by snapshotting handle types and generating a detailed report, allowing for precise regression testing of fixes.

## Verified build

Release builds are verified with **0 errors, 0 warnings**. The displayed version, assembly version and file version are generated from `version.json` by `bump-version.ps1`; the published ZIP and its SHA256 checksum are listed in the matching GitHub release. Local runtime data (`config.json`, `profiles\`, `logs\`) and debug symbols are intentionally excluded from the public ZIP.

UIAutomation verification (programmatic only — no physical clicks, `mouse_event` or `SendKeys`) reported all current checks as passing, including:

```text
TABS_OK=True
STATUS_BAR_ONLY_ALLOWED=True
STATUS_INFO_PRESENT=True
RENAME_SENSOR_REMOVED=True
MISC_MOVED_INFO=True
MISC_TOPOLOGY_DECODED=True
MISC_PHYSICAL_DRIVES_OK=True
MISC_FANS_CONTEXT=True
MISC_SENSORS_CONTEXT=True
MISC_FORBIDDEN_CONTEXT=True
MISC_TEXT_SELECTABLE=True
MISC_REGISTER_NuvotonNCT67=True
MISC_REGISTER_IntelSerialI=True
MISC_REGISTER_ExtendedCMOS=True
LED_FRONT_EMBLEM=True
LED_ALIENHEAD_REMOVED=True
LED_ZONE_CARDS=True
LED_PROFILE_REAPPLY_OK=True
CURVE_AREA_HEIGHT_OK=True
RESET_CURVE_NOT_CLIPPED=True
PUMP_HEADER=True
PUMP_READ_ONLY_REMOVED=True
PUMP_LEGACY_HEADER_REMOVED=True
PUMP_NO_STATIC_DUTY=True
PUMP_FAN_NAMES=True
REFRESH_SENSORS_REMOVED=True
LEGACY_MODE_LABELS_REMOVED=True
BIOS_AUTO_TEXT_REMOVED=True
BIOS_AUTO_SWITCH_OK=True
BIOS_AUTO_TILES_LOCK_OK=True
BIOS_AUTO_RESTORED=True
BIOS_AUTO_TILES_UNLOCK_OK=True
SENSOR_COMBO_CPU___Amb1=True
SENSOR_COMBO_Chassis___Amb2=True
SENSOR_COMBO_GPU___System=True
SENSOR_COMBO_NOT_TRUNCATED=True
LEGEND_IN_HEADER_OK=True
PRESET_ROWS_ALIGNED=True
CARD_ALIGNMENT_OK=True
PRESET_POINTS_OK=True
CPU_FAN_HUB_TOOLTIP_OK=True
SENSOR_TOOLTIPS_OK=True
SENSOR_PUMP_BINARY=True
SENSOR_NO_RENAME_BUTTON=True
FIXED_PWM_BOX_GEOMETRY_OK=True
FIXED_PWM_UNIT_LABEL_OK=True
RPM_FOUR_DIGIT_OK=True
SENSOR_CATEGORY_HIERARCHY=True
SENSOR_REQUIRED_ROWS_OK=True
ALL_DRIVES_ENUMERATED=True
DEAD_TEMPERATURE_ROW_COUNT=0
NO_DEAD_DRIVE_ROWS=True
SENSOR_NUMERIC_HEADERS_OK=True
SENSOR_HEADER_DARK_THEME=True
SENSOR_HEADER_NO_HOVER_TRIGGERS=True
HEADER_ALIGNMENT_OK=True
SMBIOS_MEMORY_SUMMARY=True
SMBIOS_MEMORY_SUMMARY_CACHED=True
SENSOR_UNITS_SINGLE_LINE=True
INFO_HEADER_OK=True
INFO_METADATA_OK=True
INFO_WINDOW_SIZE_OK=True
INFO_DISCLAIMER_OK=True
INFO_CLOSED=True
CUSTOM_COLOR_DIALOG_OK=True
CUSTOM_COLOR_GAMMA_NOTE=True
CUSTOM_COLOR_HEX_WIDTH_OK=True
CUSTOM_COLOR_CLOSED=True
APP_EXITED=True
CONFIG_RESTORED=True
CONFIG_FINAL=A4C887462ACF946F2EA1B3E6D867010F4A6D53AA6CD44C23E2B6D17EE53E0CA1
```

Counts observed in the same run: `CURVE_MODE_BUTTONS=3`, `CURVE_AREA_GAPS=654 654 654`, `RESET_CURVE_COUNT=3`, `AXIS_LEGEND_COUNT=3`, `PRESET_SILENT_COUNT=3`, `PRESET_BALANCED_COUNT=3`, `PRESET_FULL_COUNT=3`, `PRESET_BUTTON_COUNT=9`, `CPU_FAN_HUB_TOOLTIP_COUNT=2`, `CURVE_BUTTON_COUNT=6`, `FIXED_BUTTON_COUNT=6`, `FIXED_VALUE_FIELD_COUNT=3`, `RPM_TELEMETRY_TEXTS=1661 RPM | 593 RPM | 762 RPM`, `DRIVE_TEMPERATURE_ROW_COUNT=1`, `MISC_DRIVE_INVENTORY_COUNT=12`, `LED_REPICK_LOAD_COUNT=2`, `EXPORT_DIAGNOSTICS_COUNT=2`.

A separate UIAutomation run invoked `EXPORT DIAGNOSTICS` and verified `DIAG_HEADER_OK=True`, `DIAG_EXCLUSION_OK=True`, `DIAG_REGISTER_ROWS_OK=True` and `DIAG_NO_KEY_DATA=True`. Tray structure and inline brightness geometry were checked through code/reflection: saved LED profiles, eight core colors, `OFF (All Zones)`, `Custom color...`, saved thermal profiles, `Manual PWM` / `BIOS Auto`, and `[MIN] ---o--- [MAX]` all passed. The new round also verified in source that the tray `OFF (All Zones)` menu item uses the `#252838` / `#4A5068` swatch and that LEDS top bars fall back to `#252838` when `Enabled=false`. The driverless storage probe enumerated all six physical drives with friendly model names in `MISC`; only the NVMe drive returned a valid `StorageDeviceTemperatureProperty` sample (`34 °C`) and therefore appears under `Storage / Drives`, while seek-penalty/unsupported SATA drives are silent with no dead `-- °C` rows and no log entries. A separate UIA geometry check confirmed the painted text edges match (`HEADER_RIGHT=1227 VALUE_RIGHT=1227 DELTA=0` for `CURRENT`, with the same exact match for `MIN`, `MAX` and `AVERAGE`); the header TextBlock's element bounds sit 8 px inside the column because the new template's border padding is outside the label.

## Safety notes

- Do not run another fan-control utility at the same time; competing writers can overwrite PWM values.
- BIOS AUTO is a single immediate, icon-only toggle in the THERMALS header: a rotating fan followed by a padlock. With firmware control active, the button, fan and closed lock glow in the theme color and the tiles are locked. In manual mode the button, fan and open lock use the normal button color and the tiles are active. The fan rotation is decorative and matches the pump impeller speed; it is not an RPM reading. The switch does not require `ACCEPT CHANGES`, stops PWM writes without stopping telemetry, and loading a saved curve turns it off again.
- `TEMP ALERT` takes a numeric `°C` threshold confirmed with `OK`. The inline square `BOOST` switch and automatic alert/pump-stop boost ramp all three PWM channels smoothly, temporarily suspend `BIOS AUTO` and restore it as soon as the boost condition clears.
- The app never calls the firmware opcode pairs that can erase CPU overclocking settings, and it never exposes the unsupported pump RPM readback.

## Hardware reference

* **WMI & ACPI Protocol:** The full reverse-engineering guide, WMI/ACPI protocol tables and verification suite live in [Aurora-R7-WMI-ACPI-Guide](https://github.com/utumkodur/Aurora-R7-WMI-ACPI-Guide).
* **UEFI / NVRAM Modding:** Verified `setup_var.efi` offsets for CPU unlocking, power limits, and VRM loadline tuning are documented in [AWR7_NVRAM](https://github.com/utumkodur/AWR7_NVRAM) (safe to use alongside AWR7+).

## License

Released under the [MIT License](LICENSE). Copyright (c) 2026 utumkodur and the AWR7+ contributors.

See the non-affiliation disclaimer at the top of this file, in the **MISC** tab and in the **INFO** dialog opened from the right side of the status bar.
