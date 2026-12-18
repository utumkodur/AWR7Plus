# AGENTS.md — AWR7+ AI Coding Instructions

## 0. Agent Execution Loop & Context Scope (CRITICAL FOR LOCAL MODELS)

- **Scope strictly by module:** Use the **Module File Map (Section 3)** below. When working on a specific feature (`LEDS`, `THERMALS`, `TUNING`, `SENSORS`, or `MISC`), **only** read and edit files listed under that module and `Core / Shell`. Do not scan unrelated services or views.
- **Anti-Loop & Tool Discipline (CRITICAL):** Prefer reading whole module files directly (`Read`) rather than regex searching (`Search`/`grep`). **Never** repeat the same `Search` query or search the same file twice if it returns `no results found`. If a type is not in the active module, check `Models/CoreModels.cs` or `Services/Interfaces.cs` directly instead of guessing regex patterns.
- **Inspect before editing:** Always read the target `.cs` or `.xaml` file and its paired ViewModel/Service before writing code.
- **Small, incremental changes:** Modify one logical component at a time. Never rewrite large files wholesale unless explicitly asked.
- **Immediate build & test verification:** After **every** edit to `.cs`, `.xaml`, or `.csproj`, immediately run:
  ```powershell
  dotnet build .\AWR7Plus.sln -c Release
  dotnet test .\tests\AWR7Plus.Tests\AWR7Plus.Tests.csproj -c Release --no-build
  ```
  Fix all compiler errors, warnings, and test failures before moving on.
- **Protect existing contracts:** Never alter existing XAML layout geometry, element names (`x:Name`), or automation properties tested by UIAutomation unless explicitly instructed. Never bypass `IMsrTransport` or `Interfaces.cs` abstractions.

## 1. Project Overview & Architecture

- **AWR7+** is an independent, **100% driverless Windows desktop utility** (C# / .NET 10 / WPF with WinForms tray interop) for the **Dell / Alienware Aurora R7** (`DELL SHADOWCAT`, `ACPI\PNP0C14\AWCC_0`).
- **Default driverless architecture:** Core modules (`LEDS`, `THERMALS`, `SENSORS`, `MISC`) run **100% in user-mode** via `Microsoft.Management.Infrastructure` (`CimSession`) WMI/ACPI, vendor user-mode GPU APIs (`NVML` -> `NVAPI` -> `AMD ADL`), `pdh.dll` / `kernel32` / `powrprof`, and Windows Storage IOCTLs (`IOCTL_STORAGE_QUERY_PROPERTY`).
- **Strict zero-driver rule:** Never introduce `Ring0` kernel drivers (`WinRing0`, `HwAcc`, `InpOutx64`) or any kernel driver into core features. Keep the default application HVCI and anti-cheat compatible.
- **Non-affiliation:** Not affiliated with, endorsed by, or connected to Dell Inc., Alienware, or Intel. Preserve the non-affiliation disclaimer in all user-facing views (`MiscView`, `InfoDialogWindow`, documentation).

### Optional TUNING / PawnIO Extension (soft dependency)
- The `TUNING` tab and `PawnIoOcService` are an **opt-in, strictly optional soft dependency** (disabled by default). They dynamically load user-installed `PawnIOLib.dll` and signed `IntelMSR.bin` from `C:\Program Files\PawnIO` (or local `modules\`) when present, and degrade cleanly to a disabled card grid / `"--"` telemetry otherwise.
- **Licensing & repo hygiene:** Never bundle, download, or commit `PawnIO.sys`, `PawnIOLib.dll`, `IntelMSR.bin`, or any kernel-driver binary into the repo, build output, or release ZIP. AWR7+ remains purely MIT-licensed.
- **Transport isolation:** `PawnIoOcService` communicates exclusively through the driver-agnostic `IMsrTransport` interface (`PawnIoMsrTransport` default implementation). Keep MSR register math and UI decoupled from the transport layer.

## 2. Hardware, Thermal & WMI Safety Rules

- **Read-only board lock:** On non-Aurora R7 hosts (`0VDT73` / `DELL SHADOWCAT`), suppress all WMI/hardware writes and lock write controls while keeping telemetry and diagnostics functional.
- **Forbidden OpCodes:** Never invoke `GetThermalInfo2` with `OpCode = 0x08` or `0x09` (throws WMI `HRESULT 0x80041001`).
- **Cold-boot & sleep/resume PWM sequence:**
  - Always write initial target PWM values via `SetThermalControl2` (`OpCode = 0x02`) to `0x32` (`CPU_FAN`), `0x36` (`TOP_FAN`), and `0x3A` (`FRONT_FAN`) **before** unlocking Manual PWM mode (`0x00000201`) to prevent cold-boot spin-up spikes.
  - Always restore BIOS Auto mode (`0x00000101`) on exit, logoff, shutdown, unhandled error, and disposal.
  - Recreate the `CimSession` and re-arm PWM state on system power resume (`_WAK` / `PowerModeChanged.Resume`).
  - `PUMP_FAN` (`TargetId = 0x64`) is hardware-autonomous and read-only (`OpCode = 0x07` / binary `ON`/`OFF`) — never expose it as a writable PWM channel.
- **Thermal Alert & Emergency Boost:** Preserve the overheat and `PUMP_FAN` (`ON` -> `OFF`) emergency boost guard (`ThermalAlertService`). An air-cooled system where `PUMP_FAN` is `OFF` from boot must never trigger a false pump alarm.
- **WMI & Handle Hygiene:** Reuse a single persistent `CimSession` and cached `AWCC_0` `CimInstance` in `WmiHardwareService`. Deterministically dispose every `CimMethodResult`, parameter collection, and enumerator to prevent `WmiPrvSE.exe` leaks. Keep background polling low-overhead without inflating WMI load.
- **LED Control:** `Set24BitsLEDColor` requires an exact 8-byte BGR buffer `[ZoneMask, 0, 0, 0, B, G, R, Latch]`. Use `Latch = 0xFF` (volatile) for smooth fades and alert pulses; reserve `Latch = 0x00` (CMOS) for explicit user commits. Apply **Gamma 2.2** correction to RGB channels. Coerce/validate `LEDBrightness` strictly to step indices `{0, 1, 3, 4, 6, 7, 9, 10, 12, 13, 15}`.
- **Storage & SMBIOS Fallbacks:** Skip sleeping HDDs and unsupported SATA devices silently (no dead `-- °C` rows or error log spam). Display `N/A` when SMBIOS `ConfiguredClockSpeed` or `ConfiguredVoltage` is `null` or `<= 0`.
- **OC Protection:** Never invoke `Clear_OCFailSafeFlag` (`0x0F`) or `Set_OCUIBIOSControl` (`0x0E`) when custom NVRAM/`setup_var` or active PawnIO MSR settings may exist.

## 3. Module File Map (`src/AWR7Plus/`)

To prevent context bloat, load **only** the files belonging to the active feature module plus `Core / Shell` abstractions:

- **Module `LEDS`:**
  - Views: `Views/LedView.xaml(.cs)`, `Views/CustomColorDialogWindow.xaml(.cs)`
  - ViewModels: `ViewModels/LedViewModel.cs`, `ViewModels/ZoneViewModel.cs`
  - Services & Models: `Services/LedControllerService.cs`, `Services/ThermalLuminanceService.cs`, `Services/ColorDialogs.cs`, `Models/ColorPalette.cs`
- **Module `THERMALS`:**
  - Views & Controls: `Views/ThermalsView.xaml(.cs)`, `Views/FanTileControl.xaml(.cs)`, `Views/CurvePointDialogWindow.xaml(.cs)`, `Views/Controls/CurveEditor.cs`, `Views/Controls/FanSpinner.cs`, `Views/Controls/BiosAutoMark.xaml(.cs)`, `Views/Controls/AioPumpMark.xaml(.cs)`
  - ViewModels: `ViewModels/ThermalsViewModel.cs`, `ViewModels/FanTileViewModel.cs`, `ViewModels/FanEditorViewModel.cs`
  - Services: `Services/FanChannelController.cs`, `Services/FanCurveEngine.cs`, `Services/ThermalAlertService.cs`
- **Module `TUNING`:**
  - Views & Controls: `Views/TuningView.xaml(.cs)`, `Views/Controls/OcLockMark.xaml(.cs)`
  - ViewModels: `ViewModels/TuningViewModel.cs`
  - Services & Models: `Services/PawnIoOcService.cs`, `Services/PawnIoMsrTransport.cs`, `Models/TuningProfile.cs`, `Models/TuningApplyResult.cs`
- **Module `SENSORS`:**
  - Views: `Views/SensorsView.xaml(.cs)`
  - ViewModels: `ViewModels/SensorsViewModel.cs`
  - Services: `Services/SensorService.cs`, `Services/NativeTelemetryService.cs`, `Services/GpuTemperatureService.cs`, `Services/StorageTemperatureService.cs`
- **Module `MISC`:**
  - Views: `Views/MiscView.xaml(.cs)`
  - ViewModels: `ViewModels/MiscViewModel.cs`
  - Services & Models: `Services/DiagnosticProbeService.cs`, `Models/MiscInfoRow.cs`
- **Core / Shell (Shared Infrastructure):**
  - Root & Manifest: `App.xaml(.cs)`, `app.manifest` *(requires `requireAdministrator` — do not alter)*, `GeneratedVersion.cs` *(generated by `bump-version.ps1` — read-only, do not edit)*, `AWR7Plus.csproj`
  - Shell & Dialogs: `Views/MainWindow.xaml(.cs)`, `Views/InfoDialogWindow.xaml(.cs)`, `Views/ConfirmDialogWindow.xaml(.cs)`, `Views/PendingChangesDialogWindow.xaml(.cs)`, `Views/TrayBrightnessPanel.cs`, `Views/Converters.cs`, `Views/Controls/PowerCoreMark.xaml(.cs)`, `Themes/Theme.xaml`, `Controls/AppGeometry.cs`
  - ViewModels & Models: `ViewModels/MainViewModel.cs`, `ViewModels/IModuleViewModel.cs`, `ViewModels/RelayCommand.cs`, `Models/ObservableObject.cs`, `Models/CoreModels.cs`, `Models/AppSettings.cs`, `Models/WindowPlacement.cs`, `Models/WindowScale.cs`
  - Core Services: `Services/Interfaces.cs`, `Services/WmiHardwareService.cs`, `Services/ProfileStore.cs`, `Services/ProfileTransfer.cs`, `Services/ProfileDialogs.cs`, `Services/SettingsFileWriter.cs`, `Services/TrayService.cs`, `Services/ThemeService.cs`, `Services/UiDispatcher.cs`, `Services/UiActivity.cs`, `Services/ThreadAffinity.cs`, `Services/LogService.cs`, `Services/RepeatedErrorThrottle.cs`, `Services/AutostartService.cs`, `Services/IconFactory.cs`, `Services/InfoDialogs.cs`, `Services/PendingDialogs.cs`

## 4. C# / WPF Coding Standards & Git Hygiene

- **C# & WPF Standards:**
  - Target `.NET 10` (`net10.0-windows`, x64) with `<Nullable>enable</Nullable>`, file-scoped namespaces, and culture-invariant formatting (`CultureInfo.InvariantCulture`) for telemetry strings and exports.
  - **Strict MVVM:** Keep `.xaml.cs` code-behind minimal (window setup, Win32 hooks, `PowerModeChanged`). Never place WMI calls, thermal math, or business logic in Views.
  - Marshal all background polling updates onto the WPF `Dispatcher` via `UiDispatcher`. Respect compositor efficiency (18 FPS capped animations, frozen resources).
  - Deterministically dispose all native handles, `CimSession` instances, PDH queries, and timers.
- **Sensitive & Local-Only Exclusions (NEVER COMMIT):**
  - Raw firmware/ACPI dumps: `*.rw`, `*.dat`, `*.dsl`, `*.aml`, `MSDM`/`SLIC` tables, OEM keys, serial numbers, or personal diagnostic dumps.
  - Build/runtime artifacts: `publish/`, `bin/`, `obj/`, `logs/`, `profiles/`, `config.json`, `.vs/`, `modules/`, `*.bin`, `*.sys`, `*.pdb`, `*.log`, `tools/diag_logs/`.
  - Keep `EXPORT DIAGNOSTICS` (`DiagnosticProbeService`) free of `MSDM`/`SLIC` tables and serial numbers, with user/owner fields `[REDACTED]`.
- **Versioning & Docs:** Update version metadata strictly via `.\bump-version.ps1` from `version.json` (never hand-edit `GeneratedVersion.cs`). Cross-link companion repo `utumkodur/Aurora-R7-WMI-ACPI-Guide` without duplicating raw dumps.

## 5. Build, Test & Release Commands

- **SDK Resolution:** Check `PATH`, `C:\Program Files\dotnet\dotnet.exe`, and `AWR7PLUS_DOTNET` for a .NET 10 SDK.
- **Standard Build & Publish:** Use `.\build.ps1` or run directly:
  ```powershell
  dotnet build .\AWR7Plus.sln -c Release
  dotnet test .\tests\AWR7Plus.Tests\AWR7Plus.Tests.csproj -c Release
  dotnet publish .\src\AWR7Plus\AWR7Plus.csproj -c Release -o .\publish
  ```
- **Release Verification:** Before tagging (`v<version>`), verify `0 errors, 0 warnings`, all unit tests pass, UIAutomation checks pass, `FileVersion` matches `version.json`, and `AWR7Plus-v<version>-win-x64.zip` contains **only** `AWR7Plus.exe`, `LICENSE`, and `README.md` at the archive root with SHA256 checksums recorded.

## 6. Performance Profiling & Diagnostics

- **Soak & Resource Audits:** Use `.\tools\AWR7Plus-PerfMonitor.ps1` (`-IntervalSeconds`, `-DurationMinutes`, `-LogDir`) for soak/memory/handle audits. It runs at `BelowNormal` priority using native Win32 `GetProcessIoCounters` so it does not skew `WmiPrvSE.exe` metrics.
- **Handle Leak Detection:** Use `.\tools\AWR7Plus-HandleLeakRepro.ps1` to specifically identify and reproduce handle leaks, focusing on `CimSession`, PDH queries, and native Win32 handles that may not be deterministically disposed.