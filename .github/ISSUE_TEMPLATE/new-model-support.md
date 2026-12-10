---
name: New Alienware Model Support (Diagnostic Bundle)
about: Submit a read-only diagnostic .zip dump from an Alienware Aurora R5, R6, R8, R9–R12 or sibling model
title: "[Hardware Support] Alienware Aurora <MODEL> (<MOTHERBOARD_ID>)"
labels: enhancement, hardware-support
assignees: utumkodur
---

## System Information
- **PC Model:** (e.g., Alienware Aurora R8, R9, R10, R11, R12)
- **Motherboard / BaseBoard Product ID:** (shown at the top of the `MISC` tab in AWR7+)
- **BIOS Version:** 
- **Cooling Configuration:** (e.g., Factory AIO Liquid Cooler / Air-Cooled / Custom fans)
- **Chassis Lighting Zones:** (e.g., Alienhead + Left/Right side panels + Front Tron ring)

## How to Generate the Safe Read-Only Diagnostic Bundle
Starting with **AWR7+ v3.10.0**, running the utility on an unsupported motherboard automatically activates **Read-Only Safety Mode** (all PWM fan write opcodes and RGB LED write commands are locked out to keep your system safe):

1. Download **AWR7+ v3.10.0** (or newer) from the [Releases](https://github.com/utumkodur/AWR7Plus/releases) page.
2. Right-click `AWR7Plus.exe` and choose **Run as administrator**.
3. The app will open directly on the **MISC** tab with a read-only safety notice.
4. Click **EXPORT DIAGNOSTICS** to generate the diagnostic `.zip` bundle.
   - *Privacy & Security Note:* Windows OEM product keys (`MSDM` / `SLIC` firmware tables), serial numbers, and Windows user/owner names are automatically excluded/redacted.
5. Drag and drop the generated **`.zip`** file below into this issue.

## Diagnostic Bundle Attachment
<!-- Drag and drop your AWR7Plus_diagnostics_*.zip file right below this line -->


## Additional Notes
<!-- Optional: mention any specific behavior, number of fans installed, or lighting zones on your unit --> 
