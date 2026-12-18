# ONEXPLAYER and AOKZOE

These files independently implement register transactions and wire formats. They do not include the
reference projects' implementation source. Shared Windows/CPU/input lifetime lives in
`Internal/Devices`; adding a variant changes one model row rather than duplicating that lifetime.

Primary Windows facts come from the decompiled Handheld Companion 1.3.1.6 reference in WSGM's
_ref/HandheldCompanion, especially HandheldCompanion/Devices/OneXPlayer, Devices/AOKZOE,
Devices/IDevice.cs and Resources/Devices. Public HC a250b19 is historical corroboration only; it is
not the authoritative Windows reference. HC wins where its Windows mechanism differs from HHD.
Additional selectors and protocol facts come from
[HHD a87fb30](https://github.com/hhd-dev/hhd/tree/a87fb308f9f14d4a78ef3cb0b8515827459f8466/src/hhd/device/oxp).

| Reference paths                                                                                                    | Implementation                                                                                                                                                                                                                  |
| ------------------------------------------------------------------------------------------------------------------ | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `IDevice.cs` One-Netbook/AOKZOE selectors; `Misc/MotherboardInfo.cs`                                               | `OneXPlayerModels`: exact BaseBoard manufacturer/product/version; G1 CPU variants remain separate.                                                                                                                              |
| `OneXAOKZOE.cs` takeover and indexed fan; `OneXPlayerMini.cs`, `AOKZOEA1.cs`, `OneXPlayerOneXFly.cs` fan overrides | `OneXNativeService`: ACPI F1/F2 takeover, Mini 1E, OXP2 EB; indexed 44A/44B versus ACPI 4A/4B or C4/C5; per-model minimum/maximum PWM.                                                                                          |
| `OneXPlayerX2.cs`, `OneXPlayerWmiEc.cs`                                                                            | `OneXWmiEc`: root/WMI `SuRwECRegInterface`, bank + offset + value packing; X2 04EB bit40 takeover, 0470 temperature.                                                                                                            |
| `OneXPlayerX2MiniPro.cs`, `OneXPlayer3.cs`                                                                         | X2 Mini explicitly uses indexed EC, not WMI. OXP3 inherits the verified X2 WMI mechanism. HID sides 1/2/7 (OXP3: 1/2) and 5/6.                                                                                                  |
| `OneXPlayerX1.cs`, `OneXPlayerX1Mini.cs`                                                                           | Firmware-gated X1 charge ceiling 04A3 and bypass 04A4 (0/1/3), serial or HID lighting as appropriate; native 64/65-byte vendor report framing. X2 does not inherit X1 charge registers; OXP3 uses them through WMI (see below). |
| `OneXPlayerG1.cs`, `AOKZOEA1.cs`, `OneXPlayerOneXFly.cs`, `OneXAOKZOE.cs`                                          | `OneXCommandCodec` / `OneXVendorTransport`: FF01:0001 HID v2, G1 HID v1; 18/20 RGB repetitions, brightness encoding, the 12-color palette and separate serial framing.                                                          |
| `Resources/Devices/OneX*.json`, `AOKZOEA1.json`                                                                    | Per-model motion matrices in the model table, including the published Apex repeated-axis quirk.                                                                                                                                 |
| HHD `const.py`, `base.py`, `serial.py`, `hid_v1.py`, `hid_v2.py`                                                   | HHD-only F1 EVA/OLED/L, OXP2 GA18/Pro aliases, X1 Mini Pro/Air/EVA-02 selectors; serial OEM offsets, USB/PnP COM selector, native OEM debounce/pulse semantics; A1X/Apex vendor vibration format.                               |

All 21 concrete HC source records for these two families are represented. G1 AMD is split by CPU
envelope; Mini A07 and HHD-only X1 variants remain independently selectable. The public consumer
selects a model or auto-detects one, then calls the same semantic TDP/fan/charge/lighting
operations. Transport handles are acquired only when a selected engine starts.

Fan/turbo originals are captured in a firmware-and-model-bound journal before the first mutation,
and restored on suspend, controller handoff and stop. Readback failure does not disable a proved
write path. If an original cannot be read, only the documented automatic/takeover-off baseline can
be restored. Accepted restores retire their journal entries without verification; failed restores
retain the original. An uncertain command is not automatically resubmitted. Persistent charge,
brightness, color and vibration preferences are not reset during shutdown.

The native OEM reader configures the applicable HC controller remap pages after the four-second
firmware readiness delay, with 50 ms between pages. X1 uses two B4 pages; X2/OXP3 add the third B4
page. X2 Mini Pro uses its own bank and rear-button keys and ends with intercept-off; Apex uses its
own B2 third page and intercept-off. A native B8 status report with byte 5 equal to 0x20 requests
the applicable configuration again after 200 ms. X1 Mini instead sends B3 [1, 5, 5], and only B8
byte 3 equal to 0xFE requests that command again. An uncertain configuration write ends the writer
and is not automatically retried by later status reports. The supplied sources do not establish
original mapping-page readback or restoration. Accepted page writes do not prove their observed
firmware state or live hardware behavior.

The HHD-only X1 Air and X1 Pro EVA-02 inherit the X1-family control envelope where HHD supplies the
selector/protocol but no Windows power envelope. Those inherited values need hardware confirmation.
Compilation and packet fixtures are separate from live hardware acceptance; no new hardware pass is
claimed by this source port.

HC a250b19's Apex IMU resource assigns both raw X and Z to output Y. The later Z assignment wins;
output Z remains zero. The library reproduces that source behavior explicitly, rather than
duplicating raw Y or inventing an unmeasured physical axis. This is source parity, not a claim that
the upstream orientation is correct.

## Upstream refresh 2026-12-18

Reviewed
[HC 1.5.2.1](https://github.com/Valkirie/HandheldCompanion/tree/047ce1b6b649e2b057c0eceaecca5cef6415cd0d),
[HHD master 960ebb2](https://github.com/hhd-dev/hhd/tree/960ebb2ee45d36bc27aea3cee653fae01ebadbf1)
and
[InputPlumber v0.86.1](https://github.com/ShadowBlip/InputPlumber/tree/0b3e1f263918e69899469c9720dc230dc3d9dca6).
HC's ONEXPLAYER 3 update,
[b445d86](https://github.com/Valkirie/HandheldCompanion/commit/b445d86f19935257b382b8e36711a56b6dec9751)
(contributed to HC by sinanozisik), supersedes the 1.3.1.6 OXP3 class. Its facts were reimplemented
here; no HC code was copied. None of this has been run on an OXP3.

- **Motion.** `Resources/Devices/OneXPlayer3.json` now gives both sensors signs X -1, Y -1, Z 1 with
  raw X sent to Z, raw Y to X and raw Z to Y (HC `AxisRemapIndices`); the signs apply to the output.
  `ThreeMotion` follows it.
- **Lighting zones.** The OXP3 has no connector zone 7. Primary lighting addresses only the stick
  zones 1 and 2; the G-Key and logo stay on secondary zones 5 and 6.
- **Charge.** HC now reports battery protection as supported on the OXP3 without a firmware check
  and writes the X1 registers `04A3` (ceiling) and `04A4` (bypass) through the X2 WMI EC. Always-on
  bypass is `0x0B` (OneXConsole `EC_VALUE_BYPASS_POWER_MODE2`) rather than the X1's `3`; until-sleep
  stays `1`. The OXP3 row now advertises both controls.

Not applied, tracked in the [refresh summary](../../../../docs/upstream-refresh-2026-12-18.md):

- HC's G-Key (vendor code `0x25`) with a keyboard-type remap page 3
  (`02 38 20 03 preset 24 02 02 05 00 00 25 02 01 68 00 00`) and HOME/G-Key press/release tracking.
  It rewrites controller configuration, so it needs an attended capture first.
- HC's lighting sequence: G-Key and logo breathing, B8 stick presets, and 150/300/600 ms gaps
  because the MCU drops commands sent too close together. The library keeps its 200 ms gap.
- HHD [6b8a456](https://github.com/hhd-dev/hhd/commit/6b8a456c1d57eb1431a478fa9efcade6cf86505a)
  raises the OXP3 to PL1 40 / PL2 42 W. HC 1.5.2.1 keeps cTDP 3-35 W, which this row follows.
- HC
  [66a087c](https://github.com/Valkirie/HandheldCompanion/commit/66a087cf88e4556dcabe832fb62ed62927cd6515)
  watches OneXConsole (`OneXConsole`, `CompatLayerCT`, task `OneXConsole`) on ONEXPLAYER models
  other than the AOKZOE A1 when it is installed. Publishing it as a manager app is a consumer policy
  change.
- InputPlumber
  [932c193](https://github.com/ShadowBlip/InputPlumber/commit/932c19399b9a20eb04c3f3b2589edd604132232f)
  adds the Intel ONEXPLAYER X2 Mini (G3E), DMI product `ONEXPLAYER X2Mini`, with the OXP3 input
  topology. No Windows power or fan facts exist for it yet.
- HHD's OXP volume-key debounce and keyboard polling fixes
  ([2d51c20](https://github.com/hhd-dev/hhd/commit/2d51c20529d97eb3f09a1ee580bb489457d48eef)) are
  evdev plumbing.
