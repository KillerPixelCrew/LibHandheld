# ZOTAC Gaming Zone

Windows facts come from HandheldCompanion commit `a250b19a4b7e29dac3b383f2d1ac517d1af43e4e`:

- `Devices/IDevice.cs`: exact `PC PARTNER LIMITED` / `ZOTAC` baseboard vendor and `G0A1W` board
  selector.
- `Devices/Zotac/GamingZone.cs`: 8–30 W envelope; indexed EC `4E/4F`, fan mode `044A`, duty `044B`
  scaled to 255; vendor HID `1EE9:1590`, 65-byte input/output shape; command header, CRC, rear-key
  remap, lighting, saved-profile reload; `UMAInterface.SetEcValue(Index=122)` allocation formula.
- `Controllers/Zotac/ZoneController.cs`: independent interface 01 four-byte wheel input. Buffer byte
  2 without report ID corresponds to Windows report byte 3.
- `Resources/Devices/GamingZone.json`: separate acceleration and angular velocity coordinate
  matrices.

HHD commit `a87fb308f9f14d4a78ef3cb0b8515827459f8466`, `src/hhd/device/generic/const.py` and
`base.py`, adds the exact system-product alias `ZOTAC GAMING ZONE` and cross-checks the USB
identity. Its lack of Zone motion takes no precedence over HC's real Windows sensor implementation.

Gamepad and haptics use the matched physical Windows XInput slot. Wheel edges are separately named
OEM events; they are not falsely mapped to rear paddles. Motion samples come only from actual
Windows sensor streams, never inferred from XInput or wheel reports.

M1/M2 takeover changes volatile mappings and records an intent to reload the saved firmware profile.
No original mapping read is known. A profile reload is therefore reported unverified, never as
byte-for-byte restoration. Pending crash restoration is attempted once; unconfirmed or failed
restoration is not automatically retried. Lighting persistence first reloads the saved profile so
temporary rear mappings cannot be saved as permanent configuration.

UMA allocation is firmware behavior, distinct from GPU-driver tuning in LibGPUDriverInteract. It is
global and takes effect after Windows restarts. With the pre-installed InpOut driver, `ZotacCmos`
writes HC's `SetVRamSize` pair (port 0x70 index 0x7A, then port 0x71 allocation) through the shared
InpOut transport under `Global\Access_ISABUS.HTP.Method`; otherwise the `UMAInterface` WMI provider
must actually be present. With neither route the control is unavailable. No native writes occur
during model detection.

These are source-based implementations. No new Zone hardware acceptance has been performed.

## Upstream refresh 2026-12-18

Reviewed
[HC 1.5.2.1](https://github.com/Valkirie/HandheldCompanion/tree/047ce1b6b649e2b057c0eceaecca5cef6415cd0d),
[HHD master 960ebb2](https://github.com/hhd-dev/hhd/tree/960ebb2ee45d36bc27aea3cee653fae01ebadbf1)
and
[InputPlumber v0.86.1](https://github.com/ShadowBlip/InputPlumber/tree/0b3e1f263918e69899469c9720dc230dc3d9dca6).
HC and HHD have no Zone change. InputPlumber
[5a54d02](https://github.com/ShadowBlip/InputPlumber/commit/5a54d02165011d31a57c22e4e2b598418e028874)
only moves its evdev button capability map. Nothing changed here.
