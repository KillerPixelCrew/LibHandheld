# Upstream refresh, 2026-12-18

This records the cross-family upstream refresh from
[LibHandheld issue 3](https://github.com/KillerPixelCrew/LibHandheld/issues/3). It compares the
latest releases and default branches of Handheld Companion (HC), Handheld Daemon (HHD), InputPlumber
and OpenGamepadUI (OGUI) with what each family already cites, separates Windows hardware facts from
Linux plumbing and project UI, and lists what was applied and what was not.

Upstream sources were read as data from shallow clones under `artifacts/upstream`; none of their
code was run or copied. Applied changes reimplement facts (identifiers, offsets, values) with a
citation in the family provenance. HC is CC BY-NC-SA, OGUI and InputPlumber are GPL, and HHD mixes
GPL and MIT, so none of their implementation code is compatible with LibHandheld's MIT license.
Everything below is hardware-unverified unless a family provenance records an attended pass.

## Revisions reviewed

| Project      | Latest release                 | Default branch reviewed                     | Previous baseline cited here                                                          |
| ------------ | ------------------------------ | ------------------------------------------- | ------------------------------------------------------------------------------------- |
| HC           | `1.5.2.1` at `047ce1b` (12-09) | `main` at `7fb25e0` (12-11, 3D models only) | public `a250b19` (10-04), `5c94abca` for Claw power; decompiled 1.3.1.6 for Windows   |
| HHD          | `v4.1.12` at `daa4dbc` (07-10) | `master` at `960ebb2` (12-14)               | `a87fb30` (09-30) for most families; `5b49c5d9` (09-14) for ROG Ally and MSI Claw     |
| InputPlumber | `v0.86.1` at `0b3e1f2` (12-16) | `main` at `1b56e81` (12-16, `.gitignore`)   | none pinned; Acer cites issue 759 (reviewed 10-27). Reviewed every commit since 09-01 |
| OGUI         | `v0.47.0` at `a79179d` (11-12) | `main` at `a79179d`                         | none pinned; reviewed every commit since 07-01 (`v0.45.1`)                            |

Full SHAs: HC `047ce1b6b649e2b057c0eceaecca5cef6415cd0d` and
`7fb25e03855b1a86e7f2c23120387b5447118732`; HHD `960ebb2ee45d36bc27aea3cee653fae01ebadbf1` and
`daa4dbc9b6358cb81697275a1b28e4487e37ece8`; InputPlumber `0b3e1f263918e69899469c9720dc230dc3d9dca6`
and `1b56e81b22df93d3b43959cf782389355f43002e`; OGUI `a79179dc5bc737b3ccaf2b7f66bd67d76f615e4c`.
HHD's last tagged release predates both baselines, so its default branch is the relevant source.

## Applied

| Family     | Change                                                                                                         | Sources                                                         |
| ---------- | -------------------------------------------------------------------------------------------------------------- | --------------------------------------------------------------- |
| RogAlly    | New `rc74xa` ROG Xbox Ally X20: Xbox Ally X row, 7-35 W, no lamp-array step, X20 clock range and glyph profile | HC `c6eb0d9`; HHD `0556cdd`, `e27fc67`, `c506009`; IP `9b71708` |
| RogAlly    | Vendor codes `0xA0` (click) and `0xA4` (hold notification) tap the same right-button control as `0x38`         | HC `c5c76d0`; HHD `820efd4`, `cf4e228`                          |
| Shared     | Gyro axes beyond 2000 dps are clamped to the bound instead of zeroed, for every family                         | HC `b4b8b0b` (1.4.0.0)                                          |
| LegionGo   | Original Legion Go with a missing product name is admitted as 83E1 by one of eight exact `N3CN` BIOS versions  | HHD `746b609`                                                   |
| OneXPlayer | ONEXPLAYER 3: new IMU matrix, no lighting zone 7, charge ceiling `04A3` and bypass `04A4` (always-on `0x0B`)   | HC `b445d86`                                                    |
| Generic    | Power-only records for GPD WIN Max 3 (`G1638-01`, 20-80 W) and KONKR FIT (8-25 W)                              | HHD `f7de013`, `3d59160`, `24c58b1`, `8436dc6`                  |

Each change has regression tests in the family test folder and an "Upstream refresh 2026-12-18"
section in the family provenance with commit links.

## Per-family findings

### Acer

- HC 1.5.2.1's Atlas 8 support (`64bed4a`, `e958340`, `e0ee510`) is an MIT backport of LibHandheld
  at `03f31126` with Killer Pixel Crew's notice retained. It adds no hardware fact the family lacks.
- InputPlumber `f959f48` adds the Atlas 8 from issue 759, already cited; it uses a hold workaround
  for the release-less Guide notification. HHD `5ed4af0` and `eca609b` use the Linux `acer-wmi`
  platform profiles (Eco, Balanced, Performance, Turbo) and the `acer` hwmon fan; both are Linux
  drivers.
- No Acer source changed, and the firmware files owned by another change were not touched.

### AYANEO

- HHD `8436dc6` maps NEXT 2 (`AB09`) keys to F17-F23 evdev codes without a key trace and gives it
  15/25/45 W DPTC profiles; the row keeps HC's chords and 15/30/45 W targets.
- HHD `7111e8e` records F21-F24 on an AYANEO 2S running the SuiPlay BIOS; its SMBIOS product is
  unknown. InputPlumber's mount-matrix and haptics-gain fixes are Linux plumbing.

### GPD

- InputPlumber `93eb3fe` confirms the WIN 5 rear and mode bytes the OEM source already decodes.
- HHD adds the WIN Max 3; only a power record was added (see Generic). HHD `8ca870c` is a Linux
  touchpad naming fix.

### Legion Go

- Applied the BIOS fallback. InputPlumber's IMU axis, touchpad and Go 2 suspend changes (`df72510`,
  `db36ab2`, `d34aa75`, `88c547a`) are evdev/IIO plumbing; HC has no Lenovo change.

### MSI Claw

- HHD now supports the Claw 8 EX AI+ and changes several power tables (`c70fb98`, `65ac057`). HC
  remains the Windows reference; the differences are recorded in the family provenance.
- EX input quirks from HHD (`16754d9`, `b5828df`, `1f21679`, `02f83f1`) and InputPlumber (`afef2c4`,
  `1ad9861`, `ed1cbcb`): swapped face buttons, an extra AT scancode `0xDB`, F15 with G or Tab from
  the left face button, duplicate WMI hotkeys, and M-keys reading disabled on firmware 4.19 in
  XInput mode. None has a Windows capture.

### ONEXPLAYER and AOKZOE

- Applied HC's OXP3 motion, zone and charge facts. HHD `6b8a456` raises the OXP3 to PL1 40 / PL2 42
  W, while HC keeps 3-35 W.
- InputPlumber `932c193` adds the Intel ONEXPLAYER X2 Mini (G3E), DMI `ONEXPLAYER X2Mini`, with the
  OXP3 input topology. HHD `2d51c20` is an evdev volume-key fix.

### ROG Ally

- Applied the X20 row and right-button codes. HHD `6f6045a` re-sends gamepad mode after sleep on the
  X20; suspend here already releases and resume reacquires the controller, rewriting the tables.
- HHD `5a9f734` toggles its mouse mode from F22 on Xbox Ally X units; that is HHD's own feature.

### Steam Deck

- InputPlumber `8a47f61` corrects its IMU scale to the ranges `NeptuneReport` already uses.
- HC `5057358` and InputPlumber `b3599bd`, `872f6c6`, `0fd5ec1`, `2cfb5be` concern the emulated Deck
  (calibrated gyro, IMU slot order, 8 ms cadence, haptic pulses). They belong to the consumer and
  VIIPER, not to this library.

### Zotac

- No HC or HHD change. InputPlumber `5a54d02` moves an evdev capability map.

### Generic

- Applied the WIN Max 3 and KONKR FIT power records. The ADVAN X-PLAY is deferred below.
- InputPlumber's AYN Odin/Thor and Retroid additions are Android ARM devices outside the Windows
  scope.

### OpenGamepadUI

- `v0.45.1..v0.47.0` contains no device protocol change. Its AYANEO 3 module udev rule (`5b98a1f`)
  wraps the Linux `ayaneo-ec` attribute the AYANEO README already cites; the rest is UI.

### Linux-only and project UI work

HC's library, overlay, profile, VIIPER and DualSense Edge commits; HHD's adjustor UI, CEC, overlay,
updater, Steam client, `charge_types` and DMI-read hardening; and InputPlumber's composite device,
udev hide/unhide, event filtering, target and SI-unit refactors have no Windows hardware fact for
this library.

## Deferred and larger ports

1. **ROG Ally trigger haptics** (InputPlumber `dbcd6c0`): RC73XA and RC74XA accept output report
   `0x0D` with `0F lt rt left right FF 00 EB`. Needs a trigger-motor haptic contract.
2. **ONEXPLAYER 3 G-Key and HOME edges** (HC `b445d86`): vendor code `0x25` with a keyboard-type
   remap page 3. Rewrites controller configuration; needs a capture and attended test.
3. **ONEXPLAYER 3 lighting sequence** (HC `b445d86`): G-Key/logo breathing, B8 stick presets and
   150/300/600 ms spacing because the MCU drops close commands.
4. **OneXConsole manager app** (HC `66a087c`): `OneXConsole`, `CompatLayerCT`, task `OneXConsole` on
   ONEXPLAYER models other than the AOKZOE A1. Publishing it changes consumer policy.
5. **ONEXPLAYER X2 Mini (Intel, G3E)** (InputPlumber `932c193`): needs Windows power and fan facts.
6. **GPD WIN Max 3 family row** (HHD `f7de013`, `af61252`): MODE on 2F24:0137 report 0x15 byte 8
   (`0x60` pressed), touchpad, fan and EC need Windows evidence.
7. **ADVAN X-PLAY** (HHD `e012b7d`, `fd72e75`, `f4215ab`): board `ARP31B-070P2-XCL`, controller
   2F24:0135 interface 3, 32-byte report `0x03` byte 9 bits for Game Assistant, M1 and M2 (HHD swaps
   M1/M2). Its Windows SMBIOS manufacturer is unknown.
8. **Power envelope disagreements**: HHD's OXP3 40/42 W, Claw EX 8-35 W with SPPT 45 W, Claw A8
   28/40/48 W performance and A1M 8 W floor differ from HC; HC is kept until hardware decides.

## Needs attended hardware

- ROG Xbox Ally X20: SMBIOS baseboard manufacturer (HC assumes `ASUSTeK COMPUTER INC.`, InputPlumber
  matches system vendor `ASUS`), controller PID, `0xA0`/`0xA4` behavior, 7-35 W envelope, gyro
  signs, and whether Aura needs the lamp-array step.
- ONEXPLAYER 3: new IMU orientation, charge ceiling and bypass through the WMI EC, and that zone 7
  is truly absent.
- Original Legion Go with a missing product name: the BIOS fallback on a real replacement board.
- Gyro clamp: fast flicks on any family, compared with the previous zeroing.
- GPD WIN Max 3 and KONKR FIT: power control within the recorded ranges.
- MSI Claw 8 EX AI+: face-button keys, the `0xDB` scancode, and M1/M2 on firmware 4.19.
