# AGENTS.md — AWR7+ AI Coding Instructions

## 1. Project Overview & Architecture

- AWR7+ is an **independent, 100% driverless Windows desktop utility** (C# / .NET 8 / WPF, with WinForms interop) for the **Dell / Alienware Aurora R7** (`DELL SHADOWCAT`, `ACPI\PNP0C14\AWCC_0`).
- **Default driverless architecture:** `LEDS`, `THERMALS`, `SENSORS`, and `MISC` remain **100% user-mode by default** — `Microsoft.Management.Infrastructure` (`CimSession`) WMI/ACPI for firmware control, vendor user-mode GPU APIs (NVML/NVAPI/ADL), in-box PDH, and Windows Storage IOCTLs. No kernel driver is required for any core feature.
- Hardware access goes through **`Microsoft.Management.Infrastructure` (`CimSession`)**: `root\WMI` → `AWCCWmiMethodFunction` for ACPI/WMI control, and `root\cimv2` → `Win32_PhysicalMemory` for SMBIOS RAM telemetry. NVMe/drive temperatures use the **Windows Storage API** (`IOCTL_STORAGE_QUERY_PROPERTY`).
- **Strict rule:** Never introduce third-party `Ring0` kernel drivers (`WinRing0`, `HwAcc`, `InpOutx64`) or any other kernel driver into the core utility. Keep the default feature set entirely user-mode and HVCI/anti-cheat compatible.
- Not affiliated with, endorsed by, or connected to Dell Inc. or Alienware. Keep the non-affiliation disclaimer in user-facing text.

### Optional TUNING / PawnIO Extension (soft dependency)
- The `TUNING` tab and the `PawnIoOcService` backend are a **strictly optional soft dependency**: at runtime they dynamically load the user-installed `PawnIOLib.dll` and signed `IntelMSR.bin` from `C:\Program Files\PawnIO` (or a local `modules\` folder) only when present, and degrade to a disabled card grid / `"--"` telemetry otherwise. The core `LEDS` / `THERMALS` / `SENSORS` / `MISC` modules remain **100% driverless** when PawnIO is absent or disabled.
- **Licensing & repo hygiene:** Never bundle or commit `PawnIO.sys`, `PawnIOLib.dll`, `IntelMSR.bin`, or any other binary kernel-driver file into the repository, build output, or release ZIP archive. AWR7+ stays purely MIT-licensed; PawnIO is a user-supplied, separately installed dependency.
- `PawnIoOcService` never touches PawnIO directly: it talks exclusively through the driver-agnostic `IMsrTransport` interface, whose default implementation is `PawnIoMsrTransport`. Replacing the kernel MSR backend therefore requires only a new transport implementation, leaving the OC Mailbox logic, telemetry math, and TUNING UI untouched.

## 2. Hardware & WMI Safety Rules

- **Forbidden OpCodes:** Never invoke `GetThermalInfo2` with `OpCode = 0x08` or `0x09`; those factory RPM constants throw WMI `HRESULT 0x80041001`.
- **Cold-boot manual PWM sequence:** Always write the initial target PWM values with `SetThermalControl2` (`OpCode = 0x02`) to `0x32` (`CPU_FAN`), `0x36` (`TOP_FAN`) and `0x3A` (`FRONT_FAN`) **before** unlocking Manual PWM mode with `0x00000201`. This prevents a cold-boot fan spin-up spike. Always restore BIOS Auto mode (`0x00000101`) on exit, logoff, shutdown, error and disposal. `PUMP_FAN` (`TargetId = 0x64`) is hardware-autonomous and read-only via `OpCode = 0x07` — never expose it as a PWM channel.
- **WMI session hygiene:** Reuse one persistent `CimSession` and one cached `AWCC_0` `CimInstance`. Never create a session or query per poll. Deterministically dispose every `CimMethodResult`, parameter collection and enumerator to avoid `WmiPrvSE.exe` leaks. Recreate the session on system power resume (`_WAK` / `PowerModeChanged.Resume`).
- **LED control:** `Set24BitsLEDColor` takes an exact 8-byte BGR buffer `[ZoneMask, 0, 0, 0, B, G, R, Latch]`; `Latch = 0x00` persists to CMOS, `0xFF` is volatile and must be used for intermediate smooth-fade frames. Always apply **Gamma 2.2** correction to RGB channels. `LEDBrightness` accepts only step indices `0, 1, 3, 4, 6, 7, 9, 10, 12, 13, 15`; coerce/validate other values before calling.
- **SMBIOS RAM fallback:** Display `N/A` when `ConfiguredClockSpeed` or `ConfiguredVoltage` is `null` or `<= 0`; never show `0 MT/s` or `0 mV` as if it were a real reading.
- Never call `Clear_OCFailSafeFlag` (`0x0F`) or `Set_OCUIBIOSControl` (`0x0E`) when custom NVRAM/`setup_var` CPU overclocking settings **or active PawnIO MSR overclocking settings** may be present.

## 3. Repository Structure & Git Hygiene

- Application source lives in `src/AWR7Plus/`: `Models/` (data contracts and `AppInfo`), `Services/` (WMI, sensors, storage, logging, autostart), `ViewModels/` (UI state and commands), `Views/` (XAML windows/controls).
- Raw ACPI/DSDT research material stays outside this repository: **never commit raw `.rw`, `.dat`, `.dsl`, `.aml` dumps, `MSDM` tables, OEM keys, personal logs, or captured firmware tables.**
- Other local-only, gitignored paths: `publish/`, `bin/`, `obj/`, `logs/`, `profiles/`, `config.json`, `.vs/`, `modules/`, `*.bin`, `*.sys`, `*.pdb`, `*.log`.
- Keep generated version metadata in sync via `bump-version.ps1` from `version.json`; do not hand-edit `GeneratedVersion.cs`.
- Companion documentation and verification-script repository: https://github.com/utumkodur/Aurora-R7-WMI-ACPI-Guide. Cross-link, do not duplicate raw hardware dumps there either.

## 4. Build, Release & Verification Commands

- When invoking `dotnet`, always check `PATH` **and** standard Windows locations such as `C:\Program Files\dotnet\dotnet.exe`, plus any private SDK supplied via `AWR7PLUS_DOTNET`. Use a .NET 8 SDK for `net8.0-windows`.
- Build and publish the `win-x64`, self-contained, single-file release into `publish/`:

  ```powershell
  & "$dotnet" build .\AWR7Plus.sln -c Release
  & "$dotnet" publish .\src\AWR7Plus\AWR7Plus.csproj -c Release -o .\publish
  ```

- Package releases as `AWR7Plus-v<version>-win-x64.zip` containing only `AWR7Plus.exe`, `LICENSE` and `README.md` at the archive root. Compute the SHA256 checksum of the ZIP (and of the EXE) and include it in the release notes.
- Publish via GitHub CLI; create/push the matching `v<version>` tag first:

  ```powershell
  git tag v<version>; git push origin v<version>
  gh release create v<version> --title "AWR7+ v<version>" --notes $notes ".\publish\AWR7Plus-v<version>-win-x64.zip"
  ```

- Verify before release: build reports `0 errors, 0 warnings`, the published EXE reports the expected `FileVersion`, UIAutomation checks pass, and no local runtime data or debug symbols are inside the ZIP.
- Never commit `publish/`, `bin/` or `obj/` artifacts.

## 5. Performance Profiling & Soak Testing (`tools/AWR7Plus-PerfMonitor.ps1`)
- The repository includes a standalone, zero-WMI PowerShell performance profiler (`v2.2`) at `tools/AWR7Plus-PerfMonitor.ps1`.
- It queries native Win32 process counters (`GetProcessIoCounters` via P/Invoke) at `BelowNormal` priority so it does not artificially inflate `WmiPrvSE.exe` CPU/RAM metrics during telemetry audits.
- **Usage:** Run `.\tools\AWR7Plus-PerfMonitor.ps1` (optional `-IntervalSeconds <int>`, `-DurationMinutes <int>`, `-LogDir <path>`).
- **Git hygiene:** Local profiler logs default to `tools/diag_logs/` (ignored via `.gitignore`). Never stage or commit generated `.csv`, `.log`, or `_Summary.txt` diagnostic outputs.
