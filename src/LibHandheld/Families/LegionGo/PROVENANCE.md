# Lenovo Legion Go family

This backend independently implements the device protocols described by these pinned sources. It
does not distribute SapientiaUsb, HC code or HC illustrations.

Primary Windows reference:
[Handheld Companion a250b19](https://github.com/Valkirie/HandheldCompanion/tree/a250b19a4b7e29dac3b383f2d1ac517d1af43e4e).
Secondary cross-check: [HHD a87fb30](https://github.com/hhd-dev/hhd/tree/a87fb308).

| Feature                                | Source anchor                                                                                                                          | Implementation                                                                                                                                                                                                                                                                                                                                                             |
| -------------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Exact model admission                  | `HandheldCompanion/Devices/IDevice.cs`, LENOVO SystemModel switch                                                                      | `LegionGoModels`: 83E1, 83N0/83N1, 83L3, 83N6/83Q2/83Q3; Windows SMBIOS registry identity                                                                                                                                                                                                                                                                                  |
| Sustained and boost power              | `Devices/Lenovo/LegionGo.cs`, `SetCPUPowerLimit`, `set_long_limit`, `set_short_limit`                                                  | Long + cross-loading and short + peak WMI features, paired validation and original-state journal                                                                                                                                                                                                                                                                           |
| OEM performance modes                  | `Devices/Lenovo/LegionGo.cs`, LegionMode and SmartFanMode methods                                                                      | Quiet 1, balanced 2, performance 3, custom 255                                                                                                                                                                                                                                                                                                                             |
| Charge protection                      | `Devices/Lenovo/LegionGo.cs`, `SetBatteryChargeLimit`                                                                                  | Lenovo feature 0x03010001; 80% protection switch                                                                                                                                                                                                                                                                                                                           |
| Fan curve and full speed               | `Devices/Lenovo/LegionGo.cs` and `FanTable.cs`                                                                                         | Ten little-endian duty entries in the 64-byte WMI table, full-speed feature 0x04020000                                                                                                                                                                                                                                                                                     |
| Go 2 fan override                      | `Devices/Lenovo/LegionGoTablet2.cs`                                                                                                    | Signed PawnIO indexed EC transport; measured RPM 0xC6C0, override 0xC6C8; 1500–5200 RPM, zero releases                                                                                                                                                                                                                                                                     |
| Native HID selection                   | `Devices/Lenovo/LegionGoTablet.cs`, `LegionGoSZ1.cs`                                                                                   | 17EF 6182–6185 / 61EB–61EE FFA0:0001; Go S 1A86 E310/E311, 65-byte command and 33-byte Windows input collection shapes                                                                                                                                                                                                                                                     |
| Lighting                               | Active raw-HID branches in tablet and S device classes                                                                                 | Tablet per-ring profile 3 with six-bit brightness/period; Go S native percentages and inverted speed, source priority over HHD's six-bit S encoding                                                                                                                                                                                                                        |
| Controller and rumble                  | `Controllers/Lenovo/LegionControllerXInput.cs`, `LegionControllerDInput.cs`                                                            | Exact-vendor/product XInput selection and two motors; descriptor-decoded DirectInput fallback with the HC Legion button indices                                                                                                                                                                                                                                            |
| OEM buttons, pads, IMU                 | `Controllers/Lenovo/LegionController.cs`, `LegionControllerS.cs`                                                                       | Native press/release edges; rear paddles, M1/M2, Page/Desktop and wheel; exact HC motion axes/scales and selectable left/right tablet gyro                                                                                                                                                                                                                                 |
| Tablet touchpad gestures               | `Controllers/Lenovo/LegionController.cs`, `HandleTouchpadInput`; `Devices/Lenovo/LegionGoTablet.cs`, default RightPadClickDown mapping | Single tap and double-tap hold as physical pad click; stationary long-touch as separate held/release `touchpad-secondary-click` OEM gesture. The consumer owns mouse policy.                                                                                                                                                                                               |
| Controller initialization and baseline | Gyro, touchpad and Windows-mode commands in tablet/S device classes; HHD tablet `hid.py` gyro release                                  | Acquisition enables high-quality motion and controlled pad delivery; release sends documented low-quality/off motion and Windows baseline exactly once, bound to the acquired endpoint firmware/location. Explicit mapping reset action implements both reset packet sequences.                                                                                            |
| Recovery and runtime changes           | New implementation                                                                                                                     | Shared command serializer, half-second reconnect helper and atomic family journal; readback never gates writes, uncertain writes are not automatically repeated; controller management changes without restarting the family. The vendor/OEM reader remains active during controller-only handoff; gamepad forwarding, hiding identities and rumble release independently. |

The Go S DirectInput byte layout is not established by HC or HHD; this implementation asks Windows
to parse its real Generic Desktop descriptor instead of applying tablet byte offsets. HC's Go 2
left-gyro Z inversion is still marked TODO in the reference, so this backend retains the actual HC
decoder rather than guessing a firmware-specific correction. Controller mapping factory resets are
not issued implicitly: they overwrite persistent mappings and neither reference provides a readable
original mapping transaction. No vendor artwork is embedded; consumers use their generic fallback.

Compilation and source regression coverage are distinct from physical acceptance. These additional
Lenovo models have not been hardware-tested by this port.

## Upstream refresh 2026-12-18

Reviewed
[HC 1.5.2.1](https://github.com/Valkirie/HandheldCompanion/tree/047ce1b6b649e2b057c0eceaecca5cef6415cd0d),
[HHD master 960ebb2](https://github.com/hhd-dev/hhd/tree/960ebb2ee45d36bc27aea3cee653fae01ebadbf1)
and
[InputPlumber v0.86.1](https://github.com/ShadowBlip/InputPlumber/tree/0b3e1f263918e69899469c9720dc230dc3d9dca6).
HC has no Lenovo change since a250b19.

- **Original Legion Go BIOS fallback.** HHD
  [746b609](https://github.com/hhd-dev/hhd/commit/746b6098070d1e15bf71c94083fdf9fa70b2eb38) admits
  an original Legion Go whose product name is missing or invalid, as seen on replacement
  motherboards, when the vendor is `LENOVO` and the BIOS version is one of eight observed `N3CN`
  releases. `LegionGoModels.Match` applies the same exact list to the SMBIOS BIOS version only after
  no product matched, and selects 83E1. The list was reimplemented, not copied. No such unit has
  been seen here, so the fallback is hardware-unverified.
- **Linux only.** InputPlumber's IMU mount-matrix, touchpad poll-rate, spurious touchpad click and
  Go 2 suspend changes (`df72510`, `db36ab2`, `d34aa75`, `88c547a`) concern its evdev and IIO
  plumbing; the Windows HID decoders here follow HC and are unchanged.
