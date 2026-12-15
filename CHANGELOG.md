# Changelog

All notable changes to AWR7+ are documented here. Versions are generated from `version.json` by `bump-version.ps1`.

## [4.0.10] - 2026-12-15

### Changed

- **Runtime / tooling** — migrated the solution target framework from `.NET 8` (`net8.0-windows`) to `.NET 10` LTS (`net10.0-windows`) for both `AWR7Plus` and `AWR7Plus.Tests`.
- **Docs / tooling references** — updated `AGENTS.md`, `.github/copilot-instructions.md`, `README.md`, and `tools/AWR7Plus-PERFMONITOR.ps1` to reference .NET 10 / `net10.0-windows`.

### Verification

- .NET 10 Release build: **0 errors**, 8 pre-existing warnings (unused-field warnings in `TuningViewModel` / `PawnIoMsrTransport`; unchanged by this migration).
- Tests: **421 passed, 0 failed**.
- Published single-file `AWR7Plus.exe` reports `FileVersion 4.0.10.0`.


## [4.0.9] - 2026-12-14

### Changed

- **CPU TEST - non-modal window** - the CPU TEST window now opens modeless (`Show()` instead of `ShowDialog()`), so the main AWR7+ window remains usable and tabs can be switched while a test is running.
- **CPU TEST - always on top, single instance** - the CPU TEST window stays on top (`Topmost`), and clicking `CPU TEST` again reactivates the existing window instead of opening another copy.
- **CPU TEST - follows main window visibility** - when the main window is hidden to the tray, the CPU TEST window is hidden as well; when the main window is restored, the CPU TEST window is restored with it.

### Fixed

- **CPU TEST - safe close while running** - closing the CPU TEST window during an active test (Alt+F4 / system close) is cancelled, while the application shutdown path can still close it cleanly.

## [4.0.8] - 2026-12-11

### Fixed

- **TUNING — PawnIO startup guard** — the optional PawnIO module now guards against boot-loop scenarios where a saved tuning profile has `"AutoEnablePawnIo": true` but the driver is not yet present on first launch. The apply policy is deferred until the backend reports readiness, preventing silent failures and ensuring that `APPLY NOW` only writes when the transport layer is fully available.

### Tests

- Full suite: **388 tests passed**, 0 failed.

## [4.0.7] - 2026-12-11

### Changed

- **CPU TEST — readable window layout** — the test window moves from a raw two-card layout to three zones: a header with the logical-thread badge, a CONFIGURATION card with labelled fields (MODE / INSTR SET / THREADS / DURATION / PRIORITY) and a "HOW IT WORKS" note, a LIVE TELEMETRY card with six tiles (CPU LOAD, EFFECTIVE CLOCK, PACKAGE TEMP, SCORE, ITERATIONS, AVG CLOCK), and a RESULTS card with separate BEST SINGLE / BEST MULTI / LAST RUN boxes and the CLOSE button anchored in the bottom-right corner.
- **CPU TEST — scaling like the main shell** — a root `LayoutTransform` scales the dialog from its 1040x700 logical baseline to the client area (1.00–1.50) through a new `WindowScale.Compute` overload with its own baseline; the window opens at 1220x860 clamped to 90% of the work area and has a real `WindowChrome` with `ResizeBorderThickness="6"`, so its edges can be dragged.
- **CPU TEST — friendly option names** — a new `CpuTestOptionConverter` maps enums and minutes to labels (`Benchmark - multi-core`, `AVX2 + FMA3`, `Below normal`, `5 minutes`, `Infinite (until stopped)`) without changing the types bound to the view-model.
- **CPU TEST — threads as a list** — the THREADS field is a combo box from 1 to `Environment.ProcessorCount` (no more silent binding errors from a free-text `TextBox`), and `SelectedThreadCount` clamps the value to that range.
- **CPU TEST — readable numbers and an accent progress bar** — SCORE, BEST SINGLE / BEST MULTI and LAST RUN show the result on a human scale (`35.65 G`, `248.0 M`, `9.73 K`) while the JSON keeps the exact number for comparisons; temperatures use `°C`; the progress bar gets a local `TechProgress` style (dark track plus the application accent colour, so it follows the selected LEDS colour) and the result boxes are wider (300 px), which keeps BEST MULTI-CORE on one line.

### Fixed

- **CPU TEST — errors covered the status** — the `errors` strip no longer defaults to row 0; it sits in its own row, so `StatusText` (Ready / Running / Completed) stays visible.
- **CPU TEST — CLOSE in the middle of the RESULTS card** — the button has an explicit row and column and is anchored in the bottom-right corner of the card.
- **CPU TEST — the score was never shown** — `ScoreText`, `CompletedIterations` and `AvgClockMhz` are now displayed (the SCORE / ITERATIONS / AVG CLOCK tiles instead of dead view-model data).

### Tests

- 15 new facts: 2 in `WindowScaleTests` (the overload with its own baseline), 6 in `CpuTestOptionConverterTests` (labels, fallback, `ConvertBack`), 7 in `CpuTestWindowXamlTests` (zoom-to-fit, resize border, the full set of `AutomationProperties.Name`, six tiles, the errors-strip row, the CLOSE anchor, the accent progress bar).
- Full suite: **388 tests passed**, 0 failed.

### Verification

- .NET 8 Release build: **0 errors**, 8 warnings (4 unique pre-existing dead-field warnings reported twice by the two WPF build passes — outside the scope of this change).
- Visual check: TUNING → CPU TEST at 1220x860 and after a resize (zoom up to 1.5); a 1-minute AVX2 + FMA3 run on 12 threads: SCORE `35.65 G`, 4571 MHz, 73.0 °C.
- Data format: the UI shows `35.65 G`, `best_benchmark.json` still stores `35645607936`.

## [4.0.6] - 2026-12-10

### Added

- **TUNING - CPU TEST benchmark/stress window** - new `CPU TEST` panel in TUNING opens a dedicated window for driverless CPU tests (Benchmark Single-Core, Benchmark Multi-Core, Stress CPU, Stress CPU+Memory). Tests use deterministic user-mode compute workloads with continuous integrity checks per worker, live telemetry (elapsed/remaining, score, CPU load, effective clock, package/core temp when available), and selectable instruction set, thread count, duration and priority.
- **CPU benchmark results persistence** - successful benchmark runs save/merge Personal Best to `results/best_benchmark.json` and append run history to `results/benchmark_history.json` (last 100 entries), with culture-invariant JSON formatting.

### Safety

- CPU TEST is fully independent of PawnIO/OC: it runs with PawnIO missing or disabled, uses no kernel driver, and performs no WMI/MSR writes. PawnIO is used only as optional telemetry input when already available.

## [4.0.5] - 2026-12-08

### Changed

- **TUNING — optional PawnIO switch (OFF by default) — a new toggle in the TUNING section allows the user to enable or disable the PawnIO module without having to install or uninstall the driver. The default state is OFF — neither PawnIOLib.dll nor IntelMSR.bin is loaded, there is no access to CPU die telemetry (MSR 0x64F/0x6B1), and all MSR controls remain inactive. Enabling the switch activates full TUNING functionality with live MSR telemetry and FIVR/MSR controls; disabling it restores driverless mode without loading the module/driver. Saved MSR values are not reverted when the switch is turned off.

## [4.0.4] - 2026-12-07

### Fixed

- **TUNING — centered POWER LIMITS / HWP power glyph** — the shared power path is now a centered IEC-style symbol (`M 12 3.5 L 12 11 M 7.4 7.4 A 6.5 6.5 0 1 0 16.6 7.4`) instead of the off-centre glyph that rendered like a `C`. Existing size, stroke and fill styling are unchanged.
- **TUNING — TCC OFFSET tooltips now bind** — the supported tooltip is a bindable view-model property with change notification, so the TCC OFFSET control shows the supported text when the offset is available and the explicit unsupported text otherwise. The unsupported tooltip constant remains public for regression tests.

### Tests

- Added a geometry regression test for the centered power glyph.
- Added a view-model regression test proving the TCC OFFSET tooltip is bindable and updates with support state.
- Added STA XAML assertions covering both tooltip strings and the TCC OFFSET tooltip binding.
- Full suite: **361 tests passed**.

### Verification

- Clean .NET 8 Release build with **0 errors, 0 warnings**.
- Published single-file `AWR7Plus.exe` reports `FileVersion 4.0.4.0`.
- Release archive contains only `AWR7Plus.exe`, `LICENSE` and `README.md` at the root; SHA256 checksums are published with the release.
- No WMI/ACPI, fan-control, LED, sensor or PawnIO/MSR logic changed. The driverless core is unchanged and no kernel driver or PawnIO binary is bundled.

## [4.0.1] - 2026-12-05

### Fixed

- **TUNING — turbo time window (`Tau`, `MSR 0x610`)** — `Tau` is now encoded with the Intel `2^Y × (1 + Z/4)` representation (5-bit exponent `Y` in bits 21:17, 2-bit mantissa `Z` in bits 23:22) instead of a linear `seconds / time unit` scaling. 28 s with the common 1/1024 s RAPL time unit now produces `0x6E`, not the saturated `0x7F`, and reads back as 28 s.
- **TUNING — AVX2 ratio offset** — the OC Mailbox uses commands `0x1A` (read) / `0x1B` (write); the former `0x14` / `0x15` pair is the BCLK Aware Adaptive Voltage / PVD Ratio Threshold command.
- **TUNING — FIVR voltage writes keep `MaxRatio`** — `WriteFivrVoltage` reads the domain's current data word (`cmd 0x10`) before writing (`cmd 0x11`), so the max OC ratio in bits 7:0 is preserved instead of being zeroed. If that read-back is refused, the write is refused as well.
- **TUNING — honest handling of the signed `IntelMSR.bin` allow-list** — `OC LOCK` shows `N/A` instead of a misleading `UNLOCKED` while `MSR_FLEX_RATIO` (`0x194`) cannot be read. `SPEED EPP` (`0x774`) and `BD PROCHOT` (`0x1FC`) are decided at runtime by a one-time silent read probe of the loaded module; while the module does not expose them, their controls are replaced by an explicit `N/A` note, edits are ignored and `APPLY NOW` / `READ FROM CPU` leave them out entirely. The probe result is logged once.
- **TUNING — default `IccMax`** — the profile default is `255.75 A`, the largest value the field can encode. The former `100 A` sat below the stock limit of 6-core parts and caused premature EDP / current-limit throttling after `RESET DEFAULTS`.
- **TUNING — no swallowed write failures** — every `Write*` / `Read*` result is checked. `APPLY NOW` and `READ FROM CPU` report section by section what the CPU accepted, rejected or could not read (status line and log), sections that could not be read keep their previous editor values, refused OC Mailbox commands are logged with the completion code from bits `[39:32]`, and failed native requests are logged with their `HRESULT` (identical repeats are throttled).
- **TUNING — readable voltages and ratio limits** — FIVR values read back from the CPU are rounded to one decimal (hardware step `1000/1024 mV`), a successful `APPLY` logs the value that was really programmed when the hardware step moved it (for example `IA core voltage: -22.0 mV -> -22.5 mV (FIVR step 0.9766 mV)`), and per-core turbo ratios cannot be set below the base multiplier reported by `MSR_PLATFORM_INFO`.

### Changed

- **K-25 — events are detached on exit.** Every event subscription made by `App` is stored in a field and removed again by `DetachEvents()`, which runs after the fan engine stopped and before the first `Dispose()`. The two crash handlers stay armed until everything is torn down.
- **K-22 — the `BIOS AUTO` switch no longer blocks the UI thread.** `FanCurveEngine.SetBiosAutoAsync` performs the gate wait, the poll-worker stop and the WMI mode writes off the caller's thread; `Start`, `Stop` and every mode switch are serialized by a mode gate. The switch button is disabled while a switch is in flight, and a failed switch is logged instead of surfacing as an unhandled exception.
- **K-22b — every fan-mode write runs under the mode gate.** The `BOOST` transitions and the S3/S4 resume re-arm take the gate without ever waiting for it: the poll worker must not block on a gate that a mode switch holds while waiting for that same worker. When the gate is busy the transition is retried on the next tick. `Dispose()` marks the engine as disposed while it still holds the gate, and `Fan engine stopped.` is written once per shutdown.

### Safety

- The mandatory PWM/WMI sequence is unchanged: `WmiHardwareService.cs` (`SafeEnterManualMode()`), `EvaluatePoints()` were not modified, and `UpdateCpuSmartCache()` / `PollOnce()` were verified byte-identical. The pre-load targets (`0x32`, `0x36`, `0x3A`) are still written before the `0x00000201` unlock, and BIOS Auto (`0x00000101`) is still restored on exit, logoff and shutdown.
- No kernel driver is bundled: `PawnIO.sys`, `PawnIOLib.dll` and `IntelMSR.bin` remain user-supplied. AWR7+ stays 100% driverless without them.

### Verification

Clean .NET 8 Release build with **0 errors, 0 warnings**; the single-file `AWR7Plus.exe` reports `FileVersion 4.0.1.0` and all **262 tests** pass (91 more than 4.0.0), including the new mode-switch, resume, event-detach and TUNING tests. The release archive contains only `AWR7Plus.exe`, `LICENSE` and `README.md`.

## [4.0.0] - 2026-12-05

### Added

- **Optional `TUNING` module (PawnIO / `IntelMSR.bin`)** — new `TUNING` tab between `THERMALS` and `SENSORS` with full FIVR/MSR controls behind an explicit "not ready" overlay: IA Core / Ring / iGPU voltage offsets (`S11.0.10V`, Adaptive and Static modes), per-core Turbo Ratio multipliers (`MSR 0x1AD`) with Sync All Cores, Ring/Uncore ratios (`MSR 0x620`), AVX2 negative ratio offset, Package Power Limits (`PL1` / `PL2` / `Tau` via `MSR 0x610`), `IccMax`, Speed Shift EPP (`MSR 0x774`), BD PROCHOT, JSON tuning profiles (`profiles\tuning\`) and optional S3/S4 resume (`_WAK`) re-apply.
- **Live MSR telemetry in `SENSORS`** — CPU Package Power (W), IA Cores Power (W), CPU Core VID (V), CPU Package Die and per-core DTS temperatures, plus hardware throttle-limit reasons (`THERMAL`, `PL1/PL2`, `EDP/CURRENT`).
- **`SensorId.CpuCore` (Package Die DTS) fan source** — the processor's own digital thermal sensor is selectable for fan curves, participates in `MAX / All`, `TEMP ALERT` and the tray tooltip, and appears in the `THERMALS` header strip. Channels fall back to the physical `MB: CPU Zone` reading when PawnIO is unavailable, and `--` is shown instead of a fake value.
- **`PawnIoOcService` + `IMsrTransport`** — the OC mailbox, telemetry math and TUNING UI now talk through a driver-agnostic MSR transport. `PawnIoMsrTransport` is the only class that loads `PawnIOLib.dll` / `IntelMSR.bin` and calls `pawnio_execute`, so a future MSR backend can be swapped without touching the OC logic.

### Safety

- The optional driver is never bundled: `PawnIO.sys`, `PawnIOLib.dll` and `IntelMSR.bin` remain user-supplied and are now explicitly gitignored (`modules/`, `*.bin`, `*.sys`). Without PawnIO, AWR7+ remains 100% driverless.
- Tuning writes are opt-in; `Apply active tuning profile on startup` defaults to `false`, unavailable readings show `--`, and the Dell WMI OC methods `Clear_OCFailSafeFlag` (`0x0F`) / `Set_OCUIBIOSControl` (`0x0E`) are still never called.

### Verification

Clean .NET 8 Release build with **0 errors, 0 warnings**; the single-file `AWR7Plus.exe` reports `FileVersion 4.0.0.0` and all **171 tests** pass (including the new `FakeMsrTransport` end-to-end OC mailbox, turbo-ratio, power-limit, lock-bit and degraded-transport tests). The published folder contains only clean AWR7+ output — no `PawnIO.sys`, `PawnIOLib.dll` or `IntelMSR.bin`.

## [3.12.0] - 2026-12-04

### CPU: Smart Zone — CPU / PDH / UI budget

- **Native telemetry read order**: the production observer now reads `GetSystemTimes` load first and skips the PDH effective-clock query whenever the active load stays inside the deadzone (the power proxy is zero regardless of clock). A `deltaTime = 0` recompute (preset / profile / tuning change, immediate `PollOnce(0)`) reuses the last published load and clock and only recalculates the output with the current heat state, so neither source is re-read.
- **Cold-tick `Math.Exp` skip**: a `dt > 0` tick whose heat state is already `0.0` and whose power proxy is `0.0` skips the exponential filter entirely.
- **Failed `Ambient2` read**: the case anchor is now marked as sampled for the tick even when the read returns `< 0`, so `RefreshUnassignedPhysicalSensors` cannot repeat the same failing WMI call in that pass.
- **Tab-aware observer**: new engine flag `TrackCpuSmartWhenUnassigned` (defaults to `true` for standalone engines/tests). `MainViewModel` enables it only on `THERMALS` / `SENSORS` and issues a non-blocking `PollNow()` when returning to those tabs while no fan channel consumes `CpuSmart`; `LEDS` / `MISC` stop the observer completely.
- **Direct SENSORS reads**: `SensorService.ReadEffectiveCpuClockMhz()` / `ReadCpuLoad()` call `NativeTelemetryService` directly (own 400 ms sampling floor) instead of depending on the fan engine snapshot.
- **Thread safety**: `NativeTelemetryService` serializes the shared `PROCESSOR_POWER_INFORMATION` buffer with a dedicated lock and publishes the cached base clock through `Volatile.Read` / `Volatile.Write`.
- **Tooltip diet**: the CPU SMART tooltip always rebuilds when a main field changes (`MbCpuC`, `MbCaseC`, `BoostC`, `SmartTempC`, `Profile`); clock/load-only drift below `150 MHz` / `5 %` keeps the previous string and raises no `PropertyChanged`. `ToolTipOpening` force-refreshes the exact live values through `RefreshSmartToolTip()`.

### CPU: Smart Zone — game sensitivity & short-spike cooling

- **Concave load curve**: the default load exponent changed from `1.25` to `0.80`, so a 2–4 thread game at 20–35 % total CPU now produces a useful Lead-Lag lead instead of the old trace-level offset. The exponent is a config-only `AppSettings.CpuSmartLoadExponent` (default `0.80`, clamped `[0.50, 2.00]` on `Load` / `ToJson` / `Save`, no UI control added).
- **Capped Turbo component**: when `activeLoad > 0` and `freqRatio > 1.02`, `powerProxy` adds `Math.Min(0.18, (freqRatio - 1.02) * 0.60)` on top of `loadTerm * freqRatio`, acknowledging real Speed Shift / Turbo headroom.
- **Adaptive cooling**: while falling (`powerProxy < _smartHeatState`) and lightly excited (`heat < 0.45`), the effective `FallTauSec` scales from `35 %` up to the full preset value; heating keeps `RiseTauSec` unchanged. A single 2 s background spike therefore sheds its small lead quickly instead of leaving a long fan tail, while a fully soaked socket keeps its thermal inertia.
- **Invariants preserved**: `load <= deadzone → powerProxy == 0`; `load == 1.0` at `freqRatio == 1.0 → powerProxy == 1.0`, so every existing Lead-Lag assertion (`50`, `61`, `62`, `46`, `55` °C) remains unchanged. `TEMP ALERT` still evaluates only the physical `SensorId.CpuAmbient1` sensor.

### Verification

Clean .NET 8 Release build with **0 errors, 0 warnings**; the single-file `AWR7Plus.exe` reports `FileVersion 3.12.0.0` and all **137/137 tests** pass (134 after the first performance stage plus 3 new: gaming partial load vs full load, short background spike vs full soak, and `AppSettings.CpuSmartLoadExponent` default/clamp/Load/ToJson coverage). The PWM safety sequence (`0x32/0x36/0x3A` before `0x00000201`, restore `0x00000101`), forbidden opcodes and `TEMP ALERT`'s physical-sensor fallback are untouched, verified by full diffs.

## [3.11.2] - 2026-12-03

### Storage temperatures: IOCTL off the lock, zero steady-state allocations

- **`StorageTemperatureService.Read`** now claims its throttle slot and drive snapshot under a short `lock (_sync)`, then runs the whole `DeviceIoControl` pass **outside the lock**: `CachedReadings` (the fan poll loop and TEMP ALERT) never waits behind disk I/O any more. An in-flight flag keeps one pass at a time - a caller that arrives mid-pass gets the published snapshot instead of blocking.
- An **unchanged temperature reuses the stored immutable record**: a new `StorageTemperatureReading` is allocated only on a real transition (a drive's first valid sample or a moved value), so a steady pass allocates nothing and rebuilds no snapshot. A transiently failed read still keeps the live row alive exactly as before.
- The former double linear scan (`FindReading` + `_readings.IndexOf`) is replaced by a `Key` → index dictionary; the immutable-snapshot contract consumed by `ThermalAlertService.ReadMaxTemperature` is byte-identical.

### Settings persistence off the UI thread

- New **`SettingsFileWriter`**: a coalescing background writer for `config.json` with a 400 ms debounce and a `SemaphoreSlim` single-writer gate. Serialization of the live settings happens on the UI thread (consistent snapshot, never walked while being mutated); only the file I/O runs on the thread pool - tab switches, gamma/alert toggles and fan renames no longer touch the disk on the dispatcher.
- **`FlushPendingSettingsSync()`** in the exit path cancels any armed debounce, waits out an in-flight write and writes the final state synchronously before teardown, so no last user change is lost.
- `AppSettings` gains `ToJson()` (normalize + serialize on the caller's thread) and static `WriteJsonFile()` (atomic tmp-and-move write); the original `Save(path)` behaves exactly as before.
- `ProfileStore` retries now await **`Task.Delay`** instead of blocking `Thread.Sleep` (`MoveIntoPlaceAsync` / `DeleteWithRetryAsync` with byte-identical synchronous wrappers), and a non-blocking `SaveAsync<T>` path is available for async callers.

### Verification

Clean .NET 8 Release build with **0 errors, 0 warnings** and **132/132 tests passing** (126 carried over plus 6 new: `StorageTemperatureDietTests` assert the steady pass reuses the same snapshot and reading objects, and `SettingsFileWriterTests` cover burst coalescing into one latest-state write, re-arming, the synchronous flush and post-dispose no-ops). `FanCurveEngine`, the WMI/PWM safety sequences and `PollOnce`/`EvaluatePoints` are untouched, verified by full diffs.

## [3.11.1] - 2026-12-03

### Memory allocation diet (NVAPI / WMI / UI)

- **NVAPI thermal reads** reuse one `_nvSettings` query buffer with a preallocated 3-sensor array passed by `ref`; the steady-state GPU-core path no longer allocates a `NvGpuThermalSensor[3]` array per read.
- **WMI `Invoke`** builds its diagnostic call description (`method(0x…)`, hex dump for byte buffers) only inside the failure `catch` via `DescribeCall`; the per-tick poll and every LED fade frame allocate no context strings when hardware tracing is off. Log content on failures is unchanged.
- **THERMALS header strip** keeps a `(int Value, string Text)` cache per header, so an unchanged reading reuses the remembered string — a steady telemetry tick formats none of the five temperature labels.
- `FanEditorViewModel.Points` falls back to `Array.Empty<CurvePoint>()` instead of allocating a new list on every read of a missing fan.
- `LedControllerService.StateOf` performs an allocation-free loop lookup and serves a frozen shared default for defensive reads; every write path (`SetZoneColor`, `SetZoneBrightness`, `SetGlobalBrightness`, `SetZonesEnabled`, `SyncZoneToAll`, `ApplyProfile`, `FadeAsync`) uses `TryGetZoneForWrite` so a change aimed at a missing zone is logged and skipped instead of silently mutating a throwaway dummy.
- The tray's saved-profile menus remove-and-dispose the old `ToolStripItem`s before rebuilding instead of leaking them behind `DropDownItems.Clear()`.

### Batched LED colour changes

- New `LedControllerService.SetZoneColors(mask, r, g, b)` applies one colour to every zone in the mask and raises `StateChanged` **once** after the batch; `ApplyColor`, `ApplyGlobalColor` and `ApplyTrayColor` use it, so a three-zone recolour costs one UI/tray refresh instead of three.
- `LedViewModel.Refresh()` no longer raises a whole-collection `Zones` notification (each `ZoneViewModel` already notifies its own properties), and the dead ternary in `SelectZone` is simplified to a plain assignment.

### Fully asynchronous autostart

- `IAutostartService` is async-only (`RefreshAsync` / `EnableAsync` / `DisableAsync`). `RunSchTasksAsync` drains both redirected pipes concurrently via `ReadToEndAsync` before `WaitForExit`, removing the sequential-read deadlock risk while a stderr buffer fills.
- The MISC AUTOSTART toggle runs its whole refresh → toggle → refresh sequence in `Task.Run` behind an `AutoStartBusy` flag; the button greys out through `CanExecute` and rapid clicks cannot queue `schtasks.exe` spawns. Startup keeps exactly one synchronous query so the initial toggle state is still correct before the window shows.

### Resource cleanup and engine robustness

- `FanCurveEngine.StopWorker` now disposes the `CancellationTokenSource` strictly after the worker join, and the fire-and-forget `PollAsync` pass logs exceptions with the same guard as the periodic `Tick`.
- `ExitTool` stops the SENSORS refresh timer and disposes the fan engine (event detach + poll semaphore) after restoring BIOS Auto.
- The `LogService` doc comment now matches the real 30-second flush interval.

### Extracted view models

- `FanTileViewModel` and `ZoneViewModel` moved verbatim into their own files (`ViewModels/FanTileViewModel.cs`, `ViewModels/ZoneViewModel.cs`) with unchanged namespaces and logic.

### Verification

Clean .NET 8 Release build with **0 errors, 0 warnings**; the single-file `AWR7Plus.exe` reports `FileVersion 3.11.1.0` and all **126 tests** pass. The PWM safety sequence (pre-load `0x32/0x36/0x3A` → `0x00000201`, restore `0x00000101`), forbidden opcodes and `PollOnce`/`EvaluatePoints` are untouched, verified by full diffs. New files are picked up automatically by the SDK project globbing; `FakeAutostartService` was updated to the async interface.

## [3.11.0] - 2026-12-03

### Compact manual fan timing controls

- `FanTileControl` replaces the three full-width Hysteresis / Smoothing / Fall Rate sliders with one compact **46 px timing row** split into three equal numeric columns (8 px gutters) and the existing `ZERO RPM` / `RPM FILTER` switch row.
- Each column is a manual `TextBox` with a side unit (`°C`, `%/s`) in the `FixedPwmInput` chrome: **Enter** commits, **Escape** reverts, **LostFocus** commits and reformats with `InvariantCulture`, and the mouse wheel steps `±1 °C`, `±1 %/s` and `±0.5 %/s` (**Shift** = `±0.1 %/s`).
- New `HysteresisEdit` / `SmoothingEdit` / `StepDownEdit` mirrors plus `CommitHysteresis` / `CommitSmoothing` / `CommitStepDown` clamp to `0-15 °C`, `0-100 %/s` and `0.0-20.0 %/s`; `AcceptChanges()` flushes any half-typed value so global **ACCEPT** never loses it, and `Refresh()` / **DISCARD** restore the formatted baseline. The three plain-language tooltips and accessibility `HelpText` bindings are preserved.

### CPU: Smart Zone CUSTOM inputs inline in a fixed header

- The four CUSTOM tuning fields (rise, fall, max boost, deadzone) and their **OK** button now render on the **same horizontal line**, immediately right of the `CUSTOM` toggle, as a single-row 24 px strip (`↑ 28 s  ↓ 28 s  + 26 °C  DZ 26 %  OK`). Existing control names are unchanged.
- The THERMALS header is now a fixed **34 px** band with **32 px** cards and a **24 px** CPU SMART telemetry block; the temperature value has `MinWidth="38"`. Toggling `BALANCED` / `DAMPED` ↔ `CUSTOM` no longer changes the header height, border bounds or the CPU SMART text position (zero vertical and horizontal shift).

### Status bar profile telemetry

- The bottom status bar now shows the live active profiles: `AUTHOR: … | LED: <name> | THERMAL: <name>`, driven by `MainViewModel.ActiveLedProfile` / `ActiveThermalProfile` with a `none` fallback and change notifications from the existing `ActiveProfileChanged` handlers.

### Stability

- `UiActivity.VisibilityChanged` handlers in `AioPumpMark`, `FanSpinner`, `BiosAutoMark` and `CurveEditor` now verify `Dispatcher.CheckAccess()` and marshal via `BeginInvoke`, so a visibility toggle raised from a tray/background thread can never touch WPF objects cross-thread.

### Verification

Clean .NET 8 Release build with **0 errors, 0 warnings**; the single-file `AWR7Plus.exe` reports `FileVersion 3.11.0.0` and all **126 tests** pass. `ThermalsViewXamlTests` now assert the seven-row tile layout, the three manual timing inputs (no sliders left), inline same-row CUSTOM fields at the 1200 px baseline, and a regression check that switching CUSTOM → BALANCED keeps the CPU SMART card height/position and the temperature text X/Y motionless.

## [Unreleased]

### Added
- **Zero-WMI performance & soak-test profiler (`tools/AWR7Plus-PerfMonitor.ps1` v2.2):** Standalone PowerShell diagnostic script running at `BelowNormal` priority that tracks CPU (Total, Single-Core, Kernel), Private/WorkingSet RAM, OS handles, thread counts, native Win32 disk I/O (`GetProcessIoCounters` in ops/s and KB/s), and `WmiPrvSE.exe` load without injecting WMI/CIM polling overhead.
- **Bug report & telemetry issue template (`.github/ISSUE_TEMPLATE/bug_report.md`):** Dedicated GitHub issue form guiding users to attach `EXPORT DIAGNOSTICS` bundles and `PerfMonitor` CSV/summary logs.

## [3.10.3] - 2026-12-03

### Windows 11 detection in the status bar

- `ReadOsVersion()` now delegates formatting to the pure `MainViewModel.FormatOsVersion` helper. Windows 11 still reports `ProductName = "Windows 10 ..."` for compatibility, so any build `>= 22000` is displayed as **Windows 11** while preserving the edition suffix (`Pro`, `Home`, `Enterprise`, etc.).
- Builds below `22000` remain **Windows 10**, and a missing or empty `CurrentBuild` still omits the `(build ...)` suffix.

### Verification

Clean .NET 8 Release build with **0 errors, 0 warnings**; the single-file `AWR7Plus.exe` reports `FileVersion 3.10.3.0` and all **126 tests** pass. New `MainViewModelOsTests` cover build `26300`, the `22000` boundary, build `19045`, and missing/empty build values.

## [3.10.2] - 2026-12-03

### Diagnostics report cleanup & unsupported-host clarity

- **No duplicate register-map headers:** `EXPORT DIAGNOSTICS` no longer repeats `Topology:` and `BIOS:` after the subsystem block. Both are emitted once, inside `--- WMI TOPOLOGY / REGISTER MAP ---`, where the fixed 18-row layout already carries them.
- **Detected host metadata:** a new `Detected  : <model> / <board>` line sits directly under the Aurora R7 `Hardware  :` target reference, falling back to `Unknown` when either WMI value is blank.
- **Reference maps are labelled on non-R7 hosts:** `Device:` shows the detected host plus `(target: DELL SHADOWCAT / ACPI\PNP0C14\AWCC_0)`, and the `Super I/O:`, `I2C LED:` and `CMOS Map:` values end with `[R7 target reference]`, so an exported report cannot be mistaken for the host's own register map. Supported R7 output is unchanged.
- **No redundant fan WMI on unsupported hardware:** `GetFanRpm` / `GetFanPwm` are skipped during diagnostics export when the host is unsupported, eliminating six expected WMI failures and error-log entries per export.

### Verification

Clean .NET 8 Release build with **0 errors, 0 warnings**; the single-file `AWR7Plus.exe` reports `FileVersion 3.10.2.0` and all **120 tests** pass. New `MiscDiagnosticsTests` guard header uniqueness, detected-host fallbacks, the three reference-map markers, the fixed 18-row key order and the zero-vs-three fan WMI read counts.

## [3.10.1] - 2026-12-02

### BIOS AUTO restored immediately on Windows logoff / shutdown

- `SessionEnding` is now handled (`App.xaml.cs`): the application exits through `ExitTool(promptPending: false)` instead of waiting for the window close path.
- Exiting with unsaved live edits no longer blocks Windows teardown on the modal `PendingDialogs` prompt. With `promptPending: false` the dialog loop is skipped entirely: `_exiting` is set at once, settings are saved, `_fans.Stop(restoreAuto: true)` restores **BIOS AUTO** (`0x00000101`), services are disposed and the tool shuts down cleanly.
- Tray **Exit** and window close still use `ExitTool()` with the default `promptPending: true`, so the save/discard prompt keeps working for deliberate exits.

### Fixed

- Broken Markdown link in `.github/ISSUE_TEMPLATE/new-model-support.md`: the **Releases** link now points at `https://github.com/utumkodur/AWR7Plus/releases` instead of a nested `[https://github.com](...)` expression.

### Verification

Clean .NET 8 Release build with **0 errors, 0 warnings**; the single-file `AWR7Plus.exe` reports `FileVersion 3.10.1.0` and all **112 tests** pass. New `ExitSafetyTests` guard the `SessionEnding` hook and confirm `ExitTool` never reaches `PendingDialogs` when `promptPending` is `false`.

## [3.10.0] - 2026-12-02

### Read-only safety lock on unsupported hardware

- The host is now identified at startup (`Win32_BaseBoard.Product` = `0VDT73` **or** `Win32_ComputerSystem.Model` = `DELL SHADOWCAT` / `SHADOWCAT`, case-insensitive). Anything else is treated as unsupported **until detection completes**, so a detection failure can never enable writes.
- On unsupported hosts every hardware write is suppressed at the single WMI chokepoint (`SetFanPwm`, `SetFanMode`, `SafeEnterManualMode`, `RestoreBiosAuto`, `SetLedColor`, `SetBrightness`), so no write can leak from the UI or the tray: never `0x00000201`, PWM duty, `0x00000101` or `Set24BitsLEDColor` / brightness.
- `LEDS` and `THERMALS` tabs are disabled and dimmed, and the tray's colour / saved profiles / brightness / thermal menus are locked (Open and Exit stay functional). `SENSORS` and `MISC` remain fully active.
- The window opens on `MISC` with a banner: **“Unsupported hardware detected — write controls locked for safety. Use EXPORT DIAGNOSTICS on MISC to collect hardware data for future model support.”**
- The fan engine only starts manual PWM on verified R7 hardware; other hosts run in read-only diagnostic mode and still receive telemetry.

### Self-contained diagnostic `.zip` export

- `EXPORT DIAGNOSTICS` now writes `AWR7Plus_Diagnostics_<Model>_<Timestamp>.zip` next to the plain-text report and confirms the path in the console.
- **ACPI tables:** `DSDT.aml` is read explicitly with `GetSystemFirmwareTable('ACPI', 'DSDT')` (the enumeration API omits it). All distinct `SSDT` tables are read from the kernel ACPI registry cache (`HKLM\HARDWARE\ACPI\SSDT`), deduplicated by content hash, because `GetSystemFirmwareTable('SSDT')` only ever returns the first instance. `MSDM`, `SLIC` and every other table are strictly excluded, and only `DSDT`/`SSDT` signatures are accepted.
- **Inventory:** `wmi_smbios_probe.txt` documents `root\WMI` (`AWCC*`, `WmiMonitor*`, `MSAcpi*`, Dell/Alienware) class, method, qualifier and parameter details, read-only `GetThermalInfo2` samples, SMBIOS (`Win32_ComputerSystem`, `Win32_BaseBoard`, `Win32_BIOS`, `Win32_SystemEnclosure`) and PnP controllers.
- **Privacy:** serial numbers, `IdentifyingNumber`, `UUID` and asset tags are omitted, while `PrimaryOwnerName` and `UserName` are masked as `[REDACTED]` so the bundle can be attached to a public GitHub issue. `EXCLUDED.txt` records the MSDM/SLIC and serial exclusions.

### Air-cooled `PUMP_FAN` guard

- `TEMP ALERT` now tracks `pumpEverSeenActive`: the state is set only after `PUMP_FAN` reports a real `ON`, and a pump-failure alert fires only on a genuine `ON -> OFF` transition. A header that is `OFF` from boot (no AIO fitted) no longer raises a false alarm.
- The flag is reset on `_WAK` sleep/resume through the new `FanCurveEngine.SessionResumed` event, so a pump that was off through sleep is not treated as a pre-existing failure. Physical thermal sensors still alert regardless of pump state.

### Compatibility groundwork

- The detection, read-only lock and diagnostic bundle establish the groundwork for extending support to the Aurora **R5 / R6 / R8 / R9-R12**. Users of those models can now launch AWR7+ safely in read-only mode and export a `.zip` bundle for future model support without any risk of an unsupported write.

### Verification

Clean .NET 8 Release build with **0 errors, 0 warnings**; the single-file `AWR7Plus.exe` reports `FileVersion 3.10.0.0`. The headless suite grows to **110 tests** with new `HardwareCompatibilityTests` (signature match and write suppression), `DiagnosticProbeTests` (DSDT/SSDT acceptance, MSDM/SLIC rejection) and `PumpGuardTests` (OFF-from-boot, ON-to-OFF failure and physical-sensor alerts).

## [3.9.4] - 2026-12-02

### THERMALS timing-label tooltips

- The `HYSTERESIS`, `SMOOTHING` and `FALL RATE` labels on every fan tile now explain their slider in plain English: what the steady-temperature gap does, and how the rise/fall rates trade reaction speed for quieter ramps - no opcodes, register addresses, WMI names or hex IDs.
- Each label sits inside a transparent **88 x 28 px** hover target, so the whole label cell (not just the text glyphs) shows the tooltip. `AutomationProperties.HelpText` mirrors the same text for assistive technology, while the numeric tooltips on the sliders themselves stay unchanged.

### Verification

Clean .NET 8 Release build with **0 errors, 0 warnings**; the single-file `AWR7Plus.exe` reports `FileVersion 3.9.4.0`. Headless suite grows to **86 tests**: source guards verify the non-empty jargon-free constants and the `ToolTip` / `HelpText` XAML bindings, and the STA XAML load test verifies the loaded 88 x 28 hit targets on every fan tile.

## [3.9.3] - 2026-12-02

### Tray / background-window polling fixes

- **Drive temperatures are engine-cycle data now:** `FanCurveEngine.PollOnce` performs the throttled storage pass itself (before the channel loop and the boost pre-load), so drive-based curves, `MAX / All` and TEMP ALERT react to a heating NVMe even while the SENSORS tab is closed or the whole window sits in the tray. `StorageTemperatureService.Read()` keeps its built-in 5-second throttle and never wakes rotating media; the engine-side change detection compares one rounded integer per drive - zero allocation on the hot path.
- **`PollingUpdated` is complete in the tray:** the GPU-core cache, the three motherboard thermistors (including unassigned ones) and the drive temperatures now feed `telemetryChanged`, so TEMP ALERT, Thermal Luminance and the tray tooltip see a rise on the very tick it happens even when every fan channel sits on a stable sensor or a FIXED duty. The CPU: Smart Zone observer owns the change detection for its two anchors (it marks them sampled, so `RefreshUnassignedPhysicalSensors` never compares them again in the same tick): a raw thermistor move masked by the Lead-Lag envelope - a case-ambient rise below the CPU reading, a socket dip under saturated heat - still notifies.
- **`MaxDeltaSeconds` vs `PollingIntervalMs`:** the hard 2.0 s clamp now scales with the configured interval (`max(2 s, interval x 1.25)`), applied in `NextDelta`, `UpdateBoost`, `UpdateCpuSmartCache` and passed to `FanChannelController.Advance` as an optional parameter (the default stays 2 s, so existing callers are unaffected). A 5 s poll integrates its full 5 s of slew rate, CpuSmart RC filtering and BOOST ramping instead of 2 s; a 60 s post-S3/S4 jump still collapses safely to ~6.25 s.
- **Tray profile switches feed CPU: Smart Zone at once:** `ApplyProfile` primes the observer (dt = 0, heat state preserved) before initializing the channels when the new profile assigns a channel to the virtual sensor while the window is hidden and no previous channel consumed it, so the channel starts from the current estimate instead of a stale or invalid -1 reading.
- **RPM FILTER survives the tray:** returning to visibility (tray restore or taskbar restore) resets every channel's median/EMA buffer before the first fresh tachometer sample - hours-old pre-hide speeds no longer blend into the restored reading (tray ticks feed `FilterRpm(-1)`, which holds the last pre-hide smooth value).
- **Taskbar restore behaves like the tray Show path:** the `StateChanged` visibility transition triggers the new `MainViewModel.NotifyWindowRestored()`, refreshing the active SENSORS / MISC module immediately instead of waiting for the next interval tick of its refresh timer.

### Repository hygiene

- The local-only `project_base/` research folder is gone (the raw DSDT disassembly and ACPI table captures were permanently deleted from disk after explicit user confirmation; nothing from it was ever tracked in Git). `AGENTS.md` and `.github/copilot-instructions.md` keep the verbatim rule against committing raw `.rw` / `.dat` / `.dsl` / `.aml` dumps, `MSDM` tables, OEM keys and captured firmware tables, and `.gitignore` now protects the extensions themselves - including the previously missing `*.dat`.

### Verification

Clean .NET 8 Release build with **0 errors, 0 warnings**; the single-file `AWR7Plus.exe` reports `FileVersion 3.9.3.0`. Headless suite grows to **85 tests** with a dedicated `TrayBackgroundPollingTests` class covering every fix: engine-cycle storage reads in the tray (drive-based curve and `MAX / All`), GPU-core / unassigned-thermistor / drive rises triggering `PollingUpdated` with TEMP ALERT and `AlertBoostActive`, full 5 s integration for slew rate, CpuSmart and BOOST with bounded post-resume jumps, the tray `ApplyProfile` CpuSmart prime (pinned deterministically against the background follow-up poll) and the RPM-filter reset on tray return.

## [3.9.2] - 2026-12-01

### Startup / polling fixes

- Removed the duplicated `base.OnStartup(e)` call from `StartupCore` (the real call already lives in `OnStartup`), and aligned the default `PollingIntervalMs` in `AppSettings` with the engine's `2000..10000` clamp so a fresh `config.json` never advertises an interval the running engine silently raises.
- `PollAsync(forceUi: true)` can no longer be lost: a forced request arriving while a plain poll is already queued or running is remembered in a dedicated flag, consumed by the running pass or the next periodic tick - the forced UI publish always lands.
- `Start()` now performs the complete first pass itself (channels, sensors, GPU core cache, boost reconciliation, pump status) and `LoopAsync` begins at the first interval instead of repeating all of those reads in the same millisecond: the cold-boot sequence costs exactly one read per physical sensor (verified by the updated headless counters test).
- `_WAK` resume pre-load reads through the per-tick sensor cache, so channels sharing a thermistor sample it once per resume sequence.

### CPU: Smart Zone is same-tick fresh

- The observer now advances **before** the channel loop in `PollOnce`: a `CPU: Smart Zone` channel, the fan-tile telemetry and a just-selected `SetCpuSmartTuning` preset all read the estimate computed in the very pass that advanced it, without the previous one-tick delay and without any extra WMI reads (the observer samples its two anchors through the shared per-tick cache that the channel loop then hits). A dedicated regression test fails on the old ordering (mutation-verified).

### SMOOTH FADE is cancellable

- Rapid colour clicks now cancel the running fade through a per-request `CancellationTokenSource` instead of queueing one transition per click on the fade gate: exactly one final Extended-CMOS write survives (previously each queued fade ended with its own CMOS frame), the newest transition continues from wherever the cancelled one stopped, and the UI refresh happens only for the completed (non-superseded) fade.

### Native PDH / GPU

- `ReadGpuPdhMetrics` computes both GPU rows from **one** shared `PdhCollectQueryData` per SENSORS pass (previously two collects back to back in the same millisecond); the old single-metric signatures remain as thin wrappers.
- The instance array is read from one reusable buffer (grown only on demand, freed at shutdown) with direct offset reads (`CStatus` at +8, the double at +16) instead of an `AllocHGlobal`/`FreeHGlobal` pair and a `Marshal.PtrToStructure` per item.
- New `ClosePdhQueries()` releases both long-lived queries (CPU clock + GPU counters) from `App.ExitTool()`; idempotent, the next read reopens lazily.
- The AMD ADL shutdown call now goes through an explicit `[UnmanagedFunctionPointer(Cdecl)]` delegate instead of `Action<IntPtr>` + `DynamicInvoke`.

### Logging

- `LogLevel.User` entries from background threads (fan engine, alert pulse, fades) are dispatched with `Dispatcher.InvokeAsync` instead of a blocking `Invoke`, so a busy UI thread can never stall hardware control.

### UI / allocation diet

- `PowerCoreMark` renders the shared frozen `AppGeometry` instances (no `Geometry.Parse` per construction) with a frozen default brush; the default `CurveEditor.Accent` and `FanSpinner.Accent` brushes are frozen too.
- `MainViewModel.UpdateHeadColor` freezes the header brush and skips the rebuild when the readable colour did not change; the dead `LedViewModel.HeadBrush` property (an unfrozen brush per refresh, bound nowhere) is gone.
- `ThermalsViewModel.RefreshTelemetry` caches the last `CpuSmartSnapshot` and the boost/alert state: a steady tick builds no tooltip `StringBuilder` and raises none of the seven boost/alert notifications - they fire only on a real change.
- `CurveEditor` rebuilds its tick/unit/hover-badge `FormattedText` objects on a DPI change (like the live label), and a node drag performs exactly one snapshot rebuild + repaint per mouse move (the binding and tile refresh paths are suppressed while dragging).
- `SensorService.Refresh` reuses one update buffer guarded by a short lock (producer stamp+copy and consumer read are atomic, superseded passes are dropped) and updates rows through the key index instead of allocating a snapshot array and scanning every row.
- The tray telemetry delegate is cached once in `App` (no closure per fan poll), and `TrayService.RefreshToolTip` compares the raw inputs before formatting anything.
- `ZoneViewModel` freezes and caches its zone brush, exposes `ZoneColor`/`TransparentZoneColor` for the glow gradients, and notifies every derived colour property on a recolour.

### FRONT EMBLEM (LEDS)

- The card background is now the same `TileSurface` as LEFT PANEL and RIGHT PANEL (the old darker local gradient made the middle card look foreign).
- All glow gradient ends fade out in the zone's own hue through the new `TransparentZoneColor` (RGB kept, alpha zero) instead of transparent black, which smeared a dark rim into the artwork.
- The emblem halo is **shield-shaped**: an enlarged `PowerCoreShieldGeometry` path with a radial gradient, replacing the circular ellipse that drew a round shadow under the hexagon. Blur-free, and the layer still collapses while the zone is OFF.

### Verification

Clean .NET 8 Release build with **0 errors, 0 warnings**; the single-file `AWR7Plus.exe` reports `FileVersion 3.9.2.0`. Headless suite grows to **73 tests**: same-tick CPU SMART freshness (mutation-verified), forced-publish coalescing, fade cancellation (exactly one persisted CMOS write per rapid double-click), single-collect `ReadGpuPdhMetrics`, idempotent `ClosePdhQueries`, the steady-tick-silent THERMALS mirror, `TransparentZoneColor` notifications and the XAML source guards.

## [3.9.1] - 2026-12-01

### WMI / provider-host reduction (System.Management removed)

- `SensorService.Refresh()` reads every board thermistor, the RPM/PWM readbacks and the GPU core straight from the fan engine's per-tick cache while it is running (`TryGetLiveSensorTemperature` / `TryGetLiveFanTelemetry`, filtered RPM preserved): one lock-free snapshot instead of nine separate `GetTemperature`/`GetFanRpm`/`GetFanPwm` firmware calls per SENSORS pass; direct guarded reads remain the fallback while the engine is stopped.
- `MAX / All` resolves through the per-tick sensor cache and marks the three thermistors as sampled, so a MAX-driven tick costs exactly one WMI read per physical sensor instead of two; `Start()`'s smart prime now feeds the pre-load selector and the channel init loop through the same cache (one read per sensor for the whole cold-boot sequence, previously up to seven CPU-zone reads).
- CPU load and effective clock come from `GetSystemTimes` / in-box PDH (or the engine's `CpuSmartSnapshot`) instead of `Win32_PerfFormattedData_*` queries; a 400 ms sampling floor inside `ReadCpuLoadRatio()` keeps the SENSORS refresh and the fan tick from corrupting each other's delta window.
- **GPU Load % and GPU Memory now come from PDH** (`\GPU Engine(*)\Utilization Percentage`, `\GPU Process Memory(*)\Dedicated Usage`, `PdhGetFormattedCounterArrayW` with the documented buffer-size/item-count order, English counter names, no instance-name marshalling, silent NaN when the counters are absent) instead of `Win32_PerfFormattedData_GPUPerformanceCounters_*` - same instance-average/sum formulas, no provider session at all.
- SMBIOS RAM and BIOS version use the existing `CimSession` (`root\cimv2`) with deterministic instance disposal; a standalone session is created only for monitor-only launches. The `System.Management` package reference is gone from the project - every read now goes through the cached CIM session or a user-mode native API.

### GDI / tray

- **Fixed the tray icon HICON leak:** `IconFactory.Create` cloned the wrapper returned by `Icon.FromHandle` (which never owns the handle, so `Dispose()` leaked one native icon per recolour) and destroys the raw handle through `DestroyIcon` immediately. The clone's self-owned duplicate handle was verified against .NET 8's `System.Drawing.Common` on a live process. The tray glyph paths are now frozen `AppGeometry` instances instead of a `Geometry.Parse` per recolour.
- `TrayService.UpdateColor` skips the whole `RenderTargetBitmap` + PNG + `Bitmap` regeneration and the `Shell_NotifyIconW` tooltip re-push when the head colour did not change (brightness-only or Left/Right zone writes); the private `NotifyIcon` fields (`_window`, `_id`, `_added`) are resolved once into `static readonly FieldInfo`s instead of a reflection `GetField` per tooltip update.

### TEMP ALERT is event-driven

- The always-on 450 ms timer is gone. Evaluation rides the existing `FanCurveEngine.PollingUpdated` cycle (plus the explicit `Refresh()`/`Start()` paths), performs **no background work while the feature is disabled**, and the 450 ms timer is armed only while an alarm is actually active for the red LED pulse. A request arriving while another evaluation is in flight is queued and replayed with the freshest caches instead of being dropped, so a threshold crossing or a clear can never be lost to a race.

### WPF render diet

- All `<BlurEffect>` shader passes are gone: the LEDS side-panel bands and ribs, the front-emblem halo and the AIO pump glow ring use gradient/opacity layers (visually equivalent glow, no offscreen bitmap effects), and every glow layer collapses (`Visibility="Collapsed"`) while its zone is OFF.
- `CurveEditor.OnRender` caches both dynamic `FormattedText` objects (live operating-point label and hover badge) and rebuilds them only when the text or DPI actually changes, so the 65 ms node pulse no longer allocates DirectWrite objects per frame; `Nearest` compares squared distances with no `Math.Sqrt`/`Math.Pow`.
- `ThemeService.Apply` skips identical `(headColour, dimmed)` requests entirely and freezes every brush it writes; `PaletteColor.Brush` and `ZoneViewModel.ZoneBrush` are frozen and cached (a recolour rebuilds the cached brush instead of allocating a fresh one per binding read).

### Startup / MISC

- Startup performs a single `schtasks.exe /Query` (the `AutostartService` constructor) instead of two synchronous ones; the MISC refresh no longer re-queries the scheduler state at construction time.
- The MISC subsystem card keeps its 18 fixed rows and updates only the values that actually changed in place (no `Clear()` + 18x `Add()` per LED state or engine-mode event), defers rebuilds while the MISC tab or the window is off screen, and replays them on activation/restore.
- Tray-mode polls skip the tachometer readbacks (the tray tooltip shows only °C and PWM %) and run the CPU: Smart Zone observer only when a channel actually consumes it; the restored window's `PollNow()` re-reads everything.

### Verification

Clean .NET 8 Release build with **0 errors, 0 warnings**; the single-file `AWR7Plus.exe` reports `FileVersion 3.9.1.0`. Headless suite grows to **66 tests**: MAX/Start single-read guards on the fake firmware bridge, five TEMP ALERT behaviour checks (event-driven activation, idle timer, disabled background skip, pulse lifecycle, dispose contract), the 400 ms `ReadCpuLoadRatio` sampling floor, PDH GPU counter envelopes, the tray-icon/geometry freeze guards, no-`BlurEffect`/no-`System.Management` source guards and the full STA XAML shell load.

## [3.9.0] - 2026-12-01

### CPU: Smart Zone (PRO) - new virtual sensor `SensorId.CpuSmart (0x11)`

- **100% driverless virtual CPU-zone observer** selectable like any other fan-curve source: the motherboard `MB: CPU Zone` thermistor is fused with smoothed CPU load (`kernel32!GetSystemTimes`, no perf counters, no WMI in the control loop) and the effective core clock through an asymmetric RC filter with an idle deadzone. It compensates the board sensor's inertia and low amplitude on air coolers and AIOs alike.
- **Lead-Lag envelope instead of an additive offset** (Prime95 166 W finding): the un-soaked anchor is `Min(mbCpu, mbCase + 5)` from the case-ambient thermistor (`Ambient2`, read via the existing per-tick sensor cache - zero extra WMI), the synthetic lead shrinks as the board heats up, and the published estimate is `Max(mbCpu, anchor + lead)` clamped to `[mbCpu, 100]`. A heat-soaked 64 C socket with a 31 C case lands at ~66 C instead of a double-counted ~78 C, while a cold board under sustained load runs +20..26 C ahead of the physical reading after 10-15 s.
- Four tuning presets in a new `CPU SMART` header card (live estimate, dynamic tooltip with MB CPU Zone / Case / load / clock / boost-over-MB): **FAST** (rise 4.5 s, fall 14 s, lead +32 C, deadzone 10%), **BALANCED** default (+30 C, 12%), **DAMPED** for 240-360 mm AIOs (+28 C, 15%) and **CUSTOM** with four persisted numeric fields (Enter / OK / LostFocus commit). Tuning saves immediately to `config.json` - never part of ACCEPT/DISCARD and never locked by BIOS AUTO.
- **TEMP ALERT stays physical:** a channel assigned to `CPU: Smart Zone` is judged on the real `SensorId.CpuAmbient1` reading, so CPU load alone can never pulse the case LEDs or engage EMERGENCY BOOST. `MAX / All` remains physical-only and `WmiHardwareService.GetTemperature` still passes exactly `0x01 / 0x03 / 0x06`.
- New SENSORS row `CPU: Smart Zone (Est.)`, `CpuSmartSnapshot` diagnostics, tray CPU slot follows a Smart-Zone channel, resume (`_WAK`) trims the heat state to 0.25, and existing `config.json` / thermal profile JSON files load unchanged (new keys default to `Balanced`).

### Driverless effective CPU clock (in-box PDH)

- `NativeTelemetryService.ReadEffectiveCpuClockMhz()` reads `\Processor Information(_Total)\% Processor Performance` through `pdh.dll` (`PdhOpenQueryW` / `PdhAddEnglishCounterW` - locale-independent, user-mode, no WMI provider, no driver): the observer's frequency ratio now follows real Intel Speed Shift / Turbo Boost rises and idle dips instead of coarse `CurrentMhz` P-state steps.
- Exact win-x64 `PDH_FMT_COUNTERVALUE` layout (DWORD `CStatus` at offset 0, double union at offset 8) with both `PDH_CSTATUS_VALID_DATA` and `PDH_CSTATUS_NEW_DATA` accepted; the first call seeds the rate counter, calls closer than 400 ms serve the cached last good sample, and any PDH failure silently falls back to the raw `CallNtPowerInformation` clock. A regression test guards the marshaling layout that once made every formatted read fail quietly.

### THERMALS render diet - an open window is near-idle

- `FanSpinner`: zero `DispatcherTimer`, zero per-frame `InvalidateVisual()`. The five blades are one frozen geometry rebuilt only on a size change, accent-tinted pens only on a real colour change, and the rotation runs on the compositor through `RenderTransform` + `DoubleAnimation` capped at 18 FPS with three discrete speed tiers (stopped / 2.2 s / 1.2 s / 0.65 s per revolution) restarted only on a tier, visibility or load transition - RPM jitter inside a tier costs one integer compare.
- `AioPumpMark` and `BiosAutoMark`: every decorative `DoubleAnimation` capped at 18 FPS.
- `CurveEditor`: frozen cached brushes / pens / dash styles and one shared Consolas `Typeface`; tick and unit labels formatted once; the accent-tinted set rebuilt only when the accent colour actually changes; the hover pulse reuses one in-place-mutated brush; the curve fill geometry is cached per snapshot+size; the hover pulse timer slowed from 45 ms to 65 ms.

### Verification

Clean .NET 8 Release build with **0 errors, 0 warnings**; the single-file `AWR7Plus.exe` reports `FileVersion 3.9.0.0`. Headless suite grows to **49 tests**: Lead-Lag sustained-load damping, the heat-soaked-board envelope (64-67 C, not ~78 C), the cold-start lead window (+20..26 C), TEMP ALERT's physical fallback, the exact PDH x64 struct layout, PDH seed/gap smoke checks, and the THERMALS XAML render including the CUSTOM profile at 1200x760 and 1920x1080.

## [3.8.0] - 2026-12-01

### Window & display scaling

- Replaced the fixed `1280x820` Viewbox shell with an edge-to-edge fluid layout plus a uniform root `LayoutTransform` against a `1460x850` logical baseline (`0.80..1.75` clamp): the UI now renders natively at 1200x760, 1080p, 1440p and 4K with no black pillars and no blurry bitmap scaling.
- New default startup size of **1860x1120**, centered, with an 88%-of-work-area clamp so smaller screens (1080p, 1366x768) open cleanly without overflowing; a config still holding the previous 1480x900 default upgrades to the new size once, while deliberate user resizes are restored exactly.
- Window placement is now monitor-aware (per-monitor DPI work areas, maximized work-area fix through `WM_GETMINMAXINFO`), covered by new pure `WindowPlacement`/`WindowScale` helpers and tests.

### THERMALS

- **Fixed the critical FIXED-mode bug:** the poll-loop target evaluator ignored `FanControlMode.Fixed` and kept following the curve points, so a typed percentage never reached the fans. FIXED now applies `Math.Clamp(FixedPwm, 0, 100)` instantly (1000%/s step, `deltaTime = 0` edit passes included), still respecting the EMERGENCY BOOST floor; `SetMode`/`SetFixedPwm` force an immediate poll so the hardware and tile telemetry update right away.
- The FIXED slider is gone: telemetry (`°C`, `RPM`, `%`), the `SENS` source selector, `CURVE`, `FIXED` and the numeric duty box now share one single-line control row, handing the freed height to the XY curve editor.
- The numeric FIXED box commits on Enter, LostFocus and mouse-wheel stepping, accepts a trailing `%` sign and surrounding whitespace, and global ACCEPT commits a still-focused pending value.
- Honest sensor naming throughout: the header strip orders the real `GPU Core` first, then `MB: CPU Zone`, `MB: GPU Zone` and `MB: Case Ambient` with new hand-authored PCB-thermistor and PCIe-slot-probe glyphs (clearly not a CPU chip or a graphics card), and the fan sensor dropdown lists plain-English sources with the GPU core first.

### GPU Core telemetry (100% driverless)

- New `GpuTemperatureService` reads the real graphics silicon core temperature through the vendor's own user-mode driver APIs, loaded dynamically with `NativeLibrary.TryLoad` - NVIDIA **NVML** first (`nvmlInit_v2`, `nvmlDeviceGetTemperature`, scalar-only, no struct versioning), NVIDIA **NVAPI** second (`NVAPI_THERMAL_TARGET_ALL` selector with V2/V1 fallback), AMD **ADL** last (OverdriveN/Overdrive5, millidegrees). No Ring0/kernel driver, no NuGet package.
- `SensorId.GpuCore (0x10)` keeps every legacy ID stable; the value is cached once per fan-engine tick and feeds the THERMALS header, the SENSORS `GPU Core (Die)` row, `MAX / All` curves, TEMP ALERT and the tray tooltip. One startup diagnostic line names the active backend (or the reason it is unavailable).
- The poll loop now also reads RPM/PWM while hidden in the tray, so live percentages survive minimization.

### Tray tooltip

- Pure Win32 127-character tooltip (`Shell_NotifyIconW`, full x64 `NOTIFYICONDATAW` = 976 bytes, `NIF_TIP`), delivered through .NET 8's native 127-char `NotifyIcon.Text` plus the direct shell push, and re-applied after every icon change so LED updates can never wipe it back to 63 characters.
- Clean four-line layout (`LED:` / `Thermal:` / `CPU: 40°C (31%)` / `GPU: 34°C (29%)`) - no app name, no version, no RPM - with fair budget sharing so `ALIENWARE DEFAULT` / `test_test_test` and even 35-character names stay untruncated.

### LEDS

- Enlarged the zone artwork (side panels up to 175x285, front emblem up to 280x280) inside the fluid card layout, and closed the dead spacer gap in the profile row.

### SENSORS & MISC

- Removed the `RAM Total (GB)` and `AIO PUMP` rows (the THERMALS pump indicator and TEMP ALERT pump monitoring stay) and dropped the `SMBIOS MEMORY:` header line from the SENSORS toolbar.
- Replaced every internal/API-flavoured tooltip string across the UI with concise plain-English descriptions - zero WMI class names, opcodes, register addresses or hex IDs in user-facing hover text (the MISC diagnostics panel keeps its technical reference table by design).
- Startup failures are never silent anymore: `AppDomain.UnhandledException` and `TaskScheduler.UnobservedTaskException` are logged and a `logs\startup_crash.txt` capture file is written before shutdown.

### Verification

Clean .NET 8 Release build with **0 errors, 0 warnings**; published single-file `AWR7Plus.exe` reports `FileVersion 3.8.0.0`. Headless suite grows to **43 tests** covering the FIXED-mode regression, GPU core caching (`MAX` integration, NaN fallback), the exact tray tooltip format and 976-byte Win32 struct guard, window placement/scale math for 1440p/1080p/1366x768, the full `MainWindow` shell on an STA thread, and live-launch checks.

## [3.6.0] - 2026-11-29

### Window & global UI

- Double-clicking the custom title bar now maximizes and restores the window like a native Windows title bar.
- Removed redundant module tagline subheaders from `LEDS`, `THERMALS`, `SENSORS` and `MISC`, then rebalanced vertical space across the views.

### LEDS

- Renamed `SELECT/DESELECT` to `ALL ZONES`; one click still selects all three zones and the next click deselects them.

### THERMALS & profiles

- User-defined custom fan names are saved and restored with thermal profiles and now update both THERMALS tiles and SENSORS group names/tooltips; names participate in pending-change tracking.
- Replaced the per-tile `ACCEPT` / `DISCARD` buttons with one global `ACCEPT` / `DISCARD` pair in the thermal profile bar. Tile edits still preview instantly and are marked with a subtle `MODIFIED` badge and dim-accent border.
- Reallocated the reclaimed tile height to larger fan curve graphs and better-spaced `HYSTERESIS`, `SMOOTHING` and `FALL RATE` sliders.

### TEMP ALERT & emergency BOOST

- Upgraded `LED ALERT` to `TEMP ALERT` with a compact numeric threshold input and `OK` button, removing the redundant threshold slider.
- Moved fan boost into an inline square `BOOST` safety switch inside the `TEMP ALERT` card, styled to stand out while matching the active theme.
- Manual boost, threshold alerts and AIO pump stop now ramp all three PWM channels smoothly and temporarily suspend `BIOS AUTO`; firmware control is restored cleanly when the condition clears.

### MISC

- Consolidated autostart controls into a single dynamic `ENABLE AUTOSTART` / `DISABLE AUTOSTART` button reflecting the live Task Scheduler / Run key state.

### Verification

Clean .NET 8 Release build with **0 errors, 0 warnings**; the single-file `AWR7Plus.exe` reports `FileVersion 3.6.0.0` and headless/UIAutomation checks pass at `1300x840` and `1800x1150`.

## v3.5.0 (2026-11-29)

### LEDS

- Replaced the circular zone power icon with a compact rectangular `ON` / `OFF` button in the bottom-right corner of each zone card; it toggles hardware power without changing the editing selection.
- Replaced the three-line zone caption with a single readable status/telemetry line: `SELECTED` / `IDLE` / `LED OFF • #RRGGBB • brightness%`.
- Added `SYNC TO ALL`, copying colour, brightness step and power state from the active or first selected zone; colour transitions still respect `SMOOTH FADE` with volatile `0xFF` frames and a final persistent `0x00` write.
- Added up to five recent custom colours as fixed swatch slots with dark placeholders, captured after a confirmed custom-colour dialog.
- Added a live `GAMMA 2.2` checkbox backed by `AppSettings`, persisted without mixing unaccepted LED edits into `config.json`.
- Softened the dark palette entries (`Indigo`, `Navy`) and hardened brightness-step normalization for old or hand-edited configs.

### SENSORS

- Forced `CultureInfo.InvariantCulture` in the SMBIOS memory summary (`32.0 GB`).
- Rounded `AVERAGE` RPM values to whole numbers and PWM percentages to at most one decimal.
- Filled `MIN`, `MAX` and `AVERAGE` of the binary `AIO PUMP` row with `—`.
- Supplied dedicated tooltips for every fixed row, naming the WMI register, performance counter or native API and explaining the value; fan rows include their live THERMALS custom name.

### MISC

- Added a compact `COPY` button next to `REFRESH` in the `RGB / ACPI SUBSYSTEM` header; it copies all key/value pairs as plain text and logs the action in the console.
- Unified typography and vertical spacing in the subsystem detail table.
- Added an event-driven `AUTO-SCROLL` checkbox (on by default) that follows the newest console entry without a timer.

### Verification

Clean .NET 8 Release build with **0 errors, 0 warnings**; published single-file `AWR7Plus.exe` reports `FileVersion 3.5.0.0`. No new background polling was introduced.

## Earlier releases

- **v3.7.1** — Compact tray tooltip with immediate telemetry, live temperature/PWM curve badge, THERMALS three-sensor header strip and XAML Geometry fix.
- **v3.7.0** — Dynamic Thermal Luminance with config.json tuning, JSON profile export/import, tray telemetry tooltip and Phase 1 reliability fixes.
- **v3.4.0** — Smooth BOOST ramp, MAX/drive sensors, zero-RPM kickstart, hub RPM filter, thermal LED alert, live curve/copy/per-tile accept and Tech-Alien-Cyber UI.
- **v3.3.2** — BIOS AUTO locks thermal profile controls, reliable profile deletion/list sync, command state notifications and case-insensitive profile storage.
- **v3.3.1** — SMBIOS RAM telemetry fallback: `N/A` for missing or non-positive speed/voltage.
- **v3.3.0** — `CimSession` migration, deterministic CIM disposal, sleep/resume recovery and ultra-low tray polling overhead.
- **v3.2.1** — Tray profile sync, SENSORS `CURRENT` theme color, author credit and guide link.
- **v3.2.0** — AWR7+ rebranding, MIT/open-source cleanup, tab guard and profile/SENSORS fixes.
- **v3.1.1** — Restored pump strip, removed WHEA from SENSORS and tightened the tab guard.
- **v3.1** — Versioning system, header contrast, guarded tab switching, cyan factory LED profile, faster SENSORS refresh, BIOS AUTO button and reversible pump card.

