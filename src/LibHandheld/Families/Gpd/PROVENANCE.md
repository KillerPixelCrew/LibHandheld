# GPD native implementation

The model and protocol facts were independently reimplemented. No HC or HHD implementation code is
included.

Primary source: HandheldCompanion public source at `a250b19a4b7e29dac3b383f2d1ac517d1af43e4e`,
`HandheldCompanion/Devices/GPD`, `Devices/IDevice.cs`, and `Resources/Devices/GPD*.json`. Secondary
source: the pinned HHD inventory source, `src/hhd/device/gpd/win/wincontrols.py`, `wincontrols2.py`,
and `const.py`.

- Twenty concrete HC model selectors cover WIN 2, WIN 3, six WIN 4 CPU variants, four WIN Mini
  variants, seven WIN Max 2 variants and WIN 5. The abstract WIN Max 2 class supplies inherited
  facts rather than another hardware model. Exact SMBIOS product and CPU brand selectors distinguish
  reused board IDs; unknown processors do not inherit an arbitrary EC map.
- Original WIN 4 uses the 0x2E/0x2F SuperIO window. Chip signature 0x55 at 0x2000 gates the
  documented unlock bit at 0x1060. Its fan command is 0xC311, scale 0–127.
- Later WIN 4 and WIN Max 2 use 0x4E/0x4F, manual flag 0x275 and duty 0x1809, scale 0–184. WIN Mini
  uses 0x47A, scale 0–244. Mini's known broken speed readback is not published as measured RPM.
- WIN 5 drives both 0x47A and 0x47B, scale 0–244; RPM is high byte 0x478 and low byte 0x479. Its
  read-only Type-C-only power-source observation uses indexed 0x4E/0x4F EC address 0x0577, matching
  HC: 0x02/0x10 indicate Type-C-only supply. Failed reads publish unknown and never infer an
  accepted target. Firmware rear-button reports have genuine edges on 2F24:0137/0135, usage
  FF00:0001. Firmware without that interface retains the HC keyboard fallback.
- WinControls V1/V2 configuration formats retain firmware layout checks, page offsets and pre-EEPROM
  checksums. Rumble intensity, stick deadzones/boundaries and supported RGB fields are persistent
  explicit user commands. V1 rear acquisition changes only macro keys/delays and restores only those
  bytes, retaining lighting and stick preferences changed during the cycle.
- The 2025 Mini's 045E:002D controller configuration endpoint uses the V2 format. Its rear macro
  regions are captured and restored independently of persistent fields. GPD digitizers 093A:0255 and
  0911:5288 use their actual Windows HID contact and axis descriptors; they supply canonical touch
  coordinates and click state rather than synthesizing mouse movement.
- GPD's cloned Xbox VID/PID is joined to the GPD companion collection on the same built-in USB hub
  before a modern model claims its XInput slot. Ambiguous identical pads are refused. Legacy WIN
  2/WIN 3 keep HC's exact model plus VID/PID path; hardware identity acceptance for those older
  controller layouts remains a separate live check.

Power and EC handles open only after exact model selection. Each service degrades independently; CPU
or configuration failure does not stop the physical controller. Native operations share the existing
lifecycle serializer, first-original journals, suspend/resume handling and controller ownership
transitions. Written observations are distinct from verified readback; uncertain writes are not
retried.

This is source-backed implementation evidence. Compilation, source regression tests, and live device
acceptance are separate checks; no GPD hardware was probed while implementing this lane.

## Upstream refresh 2026-12-18

Reviewed
[HC 1.5.2.1](https://github.com/Valkirie/HandheldCompanion/tree/047ce1b6b649e2b057c0eceaecca5cef6415cd0d),
[HHD master 960ebb2](https://github.com/hhd-dev/hhd/tree/960ebb2ee45d36bc27aea3cee653fae01ebadbf1)
and
[InputPlumber v0.86.1](https://github.com/ShadowBlip/InputPlumber/tree/0b3e1f263918e69899469c9720dc230dc3d9dca6).
HC has no GPD change since a250b19.

- InputPlumber
  [93eb3fe](https://github.com/ShadowBlip/InputPlumber/commit/93eb3fe385abd7133b8d089b9e15ca1ce48750e5)
  maps the WIN 5 vendor report on 2F24:0137 `FF00`: byte 8 `0x68` mode switch, byte 9 `0x69` left
  back, byte 10 `0x6a` right back, zero on release. That agrees with `GpdWin5OemSource`; nothing
  changed.
- HHD [f7de013](https://github.com/hhd-dev/hhd/commit/f7de0134cfc4ec315014e1ad16843e0d65864de0) /
  [af61252](https://github.com/hhd-dev/hhd/commit/af6125215825ba23368f2c788e2d17703cc9b880) add the
  WIN Max 3 (G1638-01): MODE on the 2F24:0137 vendor interface 0, report 0x15, byte 8 `0x00`
  released and `0x60` pressed, with touchpad and no managed L4/R4. Only its power record was added,
  under Generic; a WIN Max 3 family row needs Windows fan, EC and report-framing evidence. See the
  [refresh summary](../../../../docs/upstream-refresh-2026-12-18.md).
- HHD [8ca870c](https://github.com/hhd-dev/hhd/commit/8ca870ce44a1a087032175b3213654f5384b8d74)
  separates the WIN Mini touchpad from a same-named mouse node by absolute axes. The Windows
  digitizer path here already selects the touch collection by VID/PID and descriptor, so it does not
  apply.
