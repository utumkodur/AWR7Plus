# Changelog

## [4.0.13] - 2026-12-19

### Changed
- **TUNING — PawnIO OC** — refactored logic to remove redundant driver presence fields and tooltips from the UI.

## [4.0.12] - 2026-12-19

### Changed
- **TUNING — profile export/import** — added functionality to export and import tuning profiles to/from JSON files.
- **TUNING — UI improvements** — added a new "Apply on startup" checkbox with a cleaner layout and a direct button to open the CPU TEST window.

## [4.0.11] - 2026-12-18

### Fixed
- **SENSORS — view-recreation handle leak** — resolved a race condition where `Activate()` initiated a background `Refresh()` before the `SensorsView` was fully realized by the WPF `TabControl`. This caused a leak of ~2.7 Event handles per tab switch. The fix introduces an `IsViewReady` gate, ensuring that telemetry updates only occur once the view is fully loaded and ready for display.

## [4.0.10] - 2026-12-15

### Changed
- **Runtime / tooling** — migrated the solution target framework from `.NET 8` (`net8.0-windows`) to `.NET 10` LTS (`net10.0-windows`).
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
- **CPU TEST — readable window layout** — the CPU TEST window moves from a raw two-card layout to three zones: a header with the logical-thread badge, a CONFIGURATION card with labelled fields (MODE / INSTR SET / THREADS / DURATION / PRIORITY) and a "HOW IT WORKS" note, a LIVE TELEMETRY card with six tiles (CPU LOAD, EFFECTIVE CLOCK, PACKAGE TEMP, SCORE, ITERATIONS, AVG CLOCK), and a RESULTS card with separate BEST SINGLE / BEST MULTI / LAST RUN boxes and the CLOSE button anchored in the bottom-right corner.
- **CPU TEST — scaling like the main shell** — a root `LayoutTransform` scales the dialog from its 1040x700 logical baseline to the client area (1.00–1.50) through a new `WindowScale.Compute` overload with its own baseline; the window opens at 1220x860 clamped to 90% of the work area and has a real `WindowChrome` with `ResizeBorderThickness="6"`, so its edges can be dragged.
- **CPU TEST — readable numbers and an accent progress bar** — the SCORE, BEST SINGLE / BEST MULTI and LAST RUN show the result on a human scale (`35.65 G`, `248.0 M`, `9.73 K`) while the JSON keeps the exact number for comparisons; temperatures use `°C`; the progress bar gets a local `TechProgress` style (dark track plus the application accent colour, so it follows the selected LEDS colour) and the result boxes are wider (300 px), which keeps BEST MULTI-CORE on one line.
- **CPU TEST — threads as a list** — the THREADS field is a combo box from 1 to `Environment.ProcessorCount` (no more silent binding errors from a free-text `TextBox`), and `SelectedThreadCount` clamps the value to that range.
- **CPU TEST — friendly option names** — a new `CpuTestOptionConverter` maps enums and minutes to labels (`Benchmark - multi-core`, `AVX2 + FMA3`, `Below normal`, `5 minutes`, `Infinite (until stopped)`) without changing the types bound to the view-model.
- **CPU TEST — errors covered the status** — the `errors` strip no longer defaults to row 0; it sits in its own row, so `StatusText` (Ready / Running / Completed) stays visible.
- **CPU TEST — CLOSE in the middle of the RESULTS card** — the button has an explicit row and column and is anchored in the bottom-right corner of the card.
- **CPU TEST — the score was never shown** — `ScoreText`, `CompletedIterations` and `AvgClockMhz` are now displayed (the SCORE / ITERATIONS / AVG CLOCK tiles instead of dead view-model data).

### Tests
- 15 new facts: 2 in `WindowScaleTests` (the overload with its own baseline), 6 in `CpuTestOptionConverterTests` (labels, fallback, `ConvertBack`), 7 in `CpuTestWindowXamlTests` (zoom-to-fit, resize border, the full set of `AutomationProperties.Name`, six tiles, the errors-strip row, the CLOSE anchor, the accent progress bar).
- Full suite: **388 tests passed**, 0 failed.

### Verification
- .NET 8 Release build: **0 errors**, 8 warnings (4 unique pre-existing dead-field warnings reported twice by the two WPF build passes — outside the scope of this change).
- Visual check: TUNING → CPU TEST at 1220x860 and after a resize (zoom up to 1.5); a 1-minute AVX2 + FMA3 run on 12 threads: SCORE `35.65 G`, `248.0 M`, `9.73 K`, `73.0 °C`.
- Data format: the UI shows `35.65 G`, `best_benchmark.json` still stores `35645607936`.

## [4.0.6] - 2026-12-10

### Added
- **TUNING - CPU TEST benchmark/stress window** - new `CPU TEST` panel in TUNING opens a dedicated window for driverless CPU tests (Benchmark Single-Core, Benchmark Multi-Core, Stress CPU, Stress CPU+Memory). Tests use deterministic user-mode compute workloads with continuous integrity checks per worker, live telemetry (elapsed/remaining, score, CPU load, effective clock, package/core temp) and selectable instruction set, thread count, duration and priority.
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

## [4.0.3] - 2026-12-07

### Fixed
- **TCC Activation Offset (0x1A2 RMW [27:24]) and sticky throttle-limit log badges with CLEAR/software-baseline fallback (0x64F/0x6B1) (2026-12-07 14:11)**

## [4.0.2] - 2026-12-07

### Fixed
- **AVX2 offset OC Mailbox bit-packing/RMW fix ([9:5], 0-31) confirmed on i7-8700K; add CPU Core Max/TjMax Distance/Uncore Power/MSR effective clock SENSORS rows and CPU Core Max THERMALS/TEMP ALERT source (2026-12-07 02:08)**

## [4.0.1] - 2026-12-05

### Changed
- **4.0.1 - TUNING fixes (Tau encoding, AVX2 mailbox commands, MaxRatio, IccMax default, IntelMSR allow-list handling), event detaching on exit (K-25), non-blocking fan mode switching (K-22) and fan-mode writes under the mode gate (K-22b) (2026-12-05 19:25)**

## [4.0.0] - 2026-12-05

### Changed
- **4.0.0 - optional TUNING (PawnIO/IntelMSR) module (FIVR voltage, turbo/ring ratios, PL1/PL2/Tau, IccMax, EPP, AVX2, BD PROCHOT) behind a driver-agnostic IMsrTransport; CPU Core package-die DTS telemetry for fan curves, MAX/All, TEMP ALERT, tray and SENSORS (2026-12-05 02:59)**

All notable changes to AWR7+ are documented here. Versions are generated from `version.json` by `bump-version.ps1`.

## [4.0.12] - 2026-12-19

### Changed
- **TUNING — profile export/import** — added functionality to export and import tuning profiles to/from JSON files.
- **TUNING — UI improvements** — added a new "Apply on startup" checkbox with a cleaner layout and a direct button to open the CPU TEST window.

## [4.0.11] - 2026-12-18

### Fixed
- **SENSORS — view-recreation handle leak** — resolved a race condition where `Activate()` initiated a background `Refresh()` before the `SensorsView` was fully realized by the WPF `TabControl`. This caused a leak of ~2.7 Event handles per tab switch. The fix introduces an `IsViewReady` gate, ensuring that telemetry updates only occur once the view is fully loaded and ready for display.

## [4.0.10] - 2026-12-15

### Changed
- **Runtime / tooling** — migrated the solution target framework from `.NET 8` (`net8.0-windows`) to `.NET 10` LTS (`net10.0-windows`).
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
- **CPU TEST — readable window layout** — the CPU TEST window moves from a raw two-card layout to three zones: a header with the logical-thread badge, a CONFIGURATION card with labelled fields (MODE / INSTR SET / THREADS / DURATION / PRIORITY) and a "HOW IT WORKS" note, a LIVE TELEMETRY card with six tiles (CPU LOAD, EFFECTIVE CLOCK, PACKAGE TEMP, SCORE, ITERATIONS, AVG CLOCK), and a RESULTS card with separate BEST SINGLE / BEST MULTI / LAST RUN boxes and the CLOSE button anchored in the bottom-right corner.
- **CPU TEST — scaling like the main shell** — a root `LayoutTransform` scales the dialog from its 1040x700 logical baseline to the client area (1.00–1.50) through a new `WindowScale.Compute` overload with its own baseline; the window opens at 1220x860 clamped to 90% of the work area and has a real `WindowChrome` with `ResizeBorderThickness="6"`, so its edges can be dragged.
- **CPU TEST — readable numbers and an accent progress bar** — the SCORE, BEST SINGLE / BEST MULTI and LAST RUN show the result on a human scale (`35.65 G`, `248.0 M`, `9.73 K`) while the JSON keeps the exact number for comparisons; temperatures use `°C`; the progress bar gets a local `TechProgress` style (dark track plus the application accent colour, so it follows the selected LEDS colour) and the result boxes are wider (300 px), which keeps BEST MULTI-CORE on one line.
- **CPU TEST — threads as a list** — the THREADS field is a combo box from 1 to `Environment.ProcessorCount` (no more silent binding errors from a free-text `TextBox`), and `SelectedThreadCount` clamps the value to that range.
- **CPU TEST — friendly option names** — a new `CpuTestOptionConverter` maps enums and minutes to labels (`Benchmark - multi-core`, `AVX2 + FMA3`, `Below normal`, `5 minutes`, `Infinite (until stopped)`) without changing the types bound to the view-model.
- **CPU TEST — errors covered the status** — the `errors` strip no longer defaults to row 0; it sits in its own row, so `StatusText` (Ready / Running / Completed) stays visible.
- **CPU TEST — CLOSE in the middle of the RESULTS card** — the button has an explicit row and column and is anchored in the bottom-right corner of the card.
- **CPU TEST — the score was never shown** — `ScoreText`, `CompletedIterations` and `AvgClockMhz` are now displayed (the SCORE / ITERATIONS / AVG CLOCK tiles instead of dead view-model data).

### Tests
- 15 new facts: 2 in `WindowScaleTests` (the overload with its own baseline), 6 in `CpuTestOptionConverterTests` (labels, fallback, `ConvertBack`), 7 in `CpuTestWindowXamlTests` (zoom-to-fit, resize border, the full set of `AutomationProperties.Name`, six tiles, the errors-strip row, the CLOSE anchor, the accent progress bar).
- Full suite: **388 tests passed**, 0 failed.

### Verification
- .NET 8 Release build: **0 errors**, 8 warnings (4 unique pre-existing dead-field warnings reported twice by the two WPF build passes — outside the scope of this change).
- Visual check: TUNING → CPU TEST at 1220x860 and after a resize (zoom up to 1.5); a 1-minute AVX2 + FMA3 run on 12 threads: SCORE `35.65 G`, `248.0 M`, `9.73 K`, `73.0 °C`.
- Data format: the UI shows `35.65 G`, `best_benchmark.json` still stores `35645607936`.

## [4.0.6] - 2026-12-10

### Added
- **TUNING - CPU TEST benchmark/stress window** - new `CPU TEST` panel in TUNING opens a dedicated window for driverless CPU tests (Benchmark Single-Core, Benchmark Multi-Core, Stress CPU, Stress CPU+Memory). Tests use deterministic user-mode compute workloads with continuous integrity checks per worker, live telemetry (elapsed/remaining, score, CPU load, effective clock, package/core temp) and selectable instruction set, thread count, duration and priority.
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

## [4.0.3] - 2026-12-07

### Fixed
- **TCC Activation Offset (0x1A2 RMW [27:24]) and sticky throttle-limit log badges with CLEAR/software-baseline fallback (0x64F/0x6B1) (2026-12-07 14:11)**

## [4.0.2] - 2026-12-07

### Fixed
- **AVX2 offset OC Mailbox bit-packing/RMW fix ([9:5], 0-31) confirmed on i7-8700K; add CPU Core Max/TjMax Distance/Uncore Power/MSR effective clock SENSORS rows and CPU Core Max THERMALS/TEMP source (2026-12-07 02:08)**

### Changed
- **AVX2 offset OC Mailbox bit-packing/RMW fix ([9:5], 0-31) confirmed on i7-8700K; add CPU Core Max/TjMax Distance/Uncore Power/MSR effective clock SENSORS rows and CPU Core Max THERMALS/TEMP source (2026-12-07 02:08)**

## [4.0.1] - 2026-12-05 19:25

### Fixed
- **TUNING fixes (Tau encoding, AVX2 mailbox commands, MaxRatio, IccMax default, IntelMSR allow-list handling), event detaching on exit (K-25), non-blocking fan mode switching (K-22) and fan-mode writes under the mode gate (K-22b) (2026-12-05 19:25)**

## [4.0.0] - 2026-12-05 02:59

### majorChanges
- **4.0.0 - optional TUNING (PawnIO/IntelMSR) module (FIVR voltage, turbo/ring ratios, PL1/PL2/Tau, IccMax, AVX2, BD PROCHOT) behind a driver-agnostic IMsrTransport; CPU Core package-die DTS telemetry for fan curves, MAX/All, TEMP ALERT, tray and SENSORS (2026-12-05 02:59)**
