# Remaining exact Windows devices

Primary source: HandheldCompanion `a250b19a4b7e29dac3b383f2d1ac517d1af43e4e`.

- `Devices/IDevice.cs` and `Devices/Ayn/*`: four exact Loki model / CPU selectors, inherited fan
  control and RGB ACPI EC command interface, LCC keyboard chord, Guide mouse chord, and individual
  5–15 / 5–28 W bounds.
- `Resources/Devices/AynLoki.json`: separate gyro and accelerometer transforms. HC's old fan-reading
  code reads direct I/O ports and marks the result unverified. This implementation captures the ACPI
  EC duty register for restoration and publishes accepted duty targets; it never presents those
  unrelated ports as fan RPM or claims a live duty observation.
- `Devices/Minisforum/MinisforumV3.cs` and resource JSON:
  `SHENZHEN MEIGAO ELECTRONIC EQUIPMENT CO.,LTD` / `HPPAC`, 3–28 W, real Windows sensor coordinate
  mapping. No built-in controller or firmware fan register is invented for this tablet.
- `Devices/ASUS/ASUS.cs`, `AsusACPI.cs`, `XGM.cs`: ATKACPI device IDs, charge/performance controls,
  fan-curve format and XG Mobile ACPI / 300-byte HID dock commands. Exact ASUS models and discovered
  accessories use these firmware mechanics, independently of LibGPUDriverInteract. The broad ASUS
  vendor fallback is retained only as a source comparison record.
- `Devices/DefaultDevice.cs` and `IDevice.cs`: unmatched CPU fallbacks are excluded from runtime
  selection. Shared AMD SMU and Intel power mechanics remain available to exact supported models;
  detection never performs hardware writes.

Cross-check / HHD-only source: HHD `a87fb308f9f14d4a78ef3cb0b8515827459f8466`.

- `src/hhd/device/generic/{const.py,base.py,__init__.py}`: Zeenix Pro, Win600, Pocket Go;
  system-product identity; actual Xbox or TECNO VID/PID; TECNO report `74` uses MSB-numbered bits
  `(5<<3)+7`, `(5<<3)+6`, `(7<<3)+2`; AYN/TecToy/AYANEO range selectors and sensor transforms.
- `src/hhd/device/orange_pi/*`: NEO-01 and vendor range; actual controller IDs and F15–F18 OEM keys;
  sensor transforms.
- `src/hhd/device/gpd/win/*`: GPD vendor range uses the actual WinControls collection and controller
  companion USB topology, documented touch digitizers and physical rear keyboard edges.
- `src/hhd/device/oxp/{const.py,__init__.py,base.py}`: ONEXPLAYER/AOKZOE product substring ranges.
  Their default protocol is absent / explicitly `none`, so HHD does not provide generic vendor
  RGB/backbutton writes. Broad vendor ranges remain source comparison records; exact Windows models
  use their documented controller, motion and keyboard sources.
- `src/adjustor/drivers/unified/const.py`: GZ302 board power profile, and G1617-02-L / G1622-01[-L]
  / G1628-04[-L] product power selectors. These additional GPD records are CPU-power-only
  definitions; no HID features are inferred from their marketing names. The GPD WIN Max 3 (G1638-01)
  and KONKR FIT records come from the 2026-12-18 refresh below.

This family contains 18 exact profiles. HC exact selectors precede HHD aliases in the registry; the
11 broad vendor/CPU fallback definitions are excluded by exact-identity policy. Every runtime
profile binds to the current supplied manufacturer, product and CPU identity before any native
resource is acquired. Hardware readiness and observations come from the actual transport;
unsupported native CPU codenames and absent sensors remain unavailable.

Loki fan originals and ASUS temporary mode / curves are journaled with the BIOS/EC identity. Read
failures do not prohibit a proved write, but missing originals or readback remain unverified at
shutdown. Charge ceilings are percentages and global persistent state, not per-game transient
policy. The common lifecycle reacquires motion/OEM/controller services on session unlock and resume;
there is no hidden write-on-unlock workaround.

No new hardware acceptance has been performed for these implementations.

## Aura USB modules

[HHD Aura at a87fb30](https://github.com/hhd-dev/hhd/blob/a87fb308f9f14d4a78ef3cb0b8515827459f8466/src/hhd/device/aura/__init__.py)
defines VID `0B05`, PIDs `18C6` (lightbar), `1A30` (keyboard), and `1BC1` (2025 XG Mobile).
`AsusAuraTransport` requires those actual USB collections, an approved application
`FF31:0076/0079/0080` or `FF00:0020`, matching feature size, and the expected feature-report
response. Multiple top-level collections of one physical module collapse to one logical zone;
physical USB location gives stable independent instances when more than one module is attached.

`AsusAuraProtocol` independently encodes the protocol facts from that source: normal modules use
64-byte `5D` Aura reports (brightness uses `5A`), while PID `1BC1` uses 300-byte `5E` reports
throughout. The first explicit command performs the ASUS handshake and, for XG Mobile, `E4 02`,
`C5 50`, and `BD 00 01` initialization. Modes use `B3`, followed by `B5/B4` on normal modules or
`B4/B5` on XG. Brightness maps to four native levels. Lightbar supports cycle/direction and strobe;
keyboard omits cycle; XG omits cycle and strobe. Normal-module boot/awake/sleep/shutdown flags use
the documented `BD` masks; XG power uses `C5` instead.

`GenericAsusService` composes the modules alongside its existing ATKACPI controls, with separate
instance IDs and existing semantic lighting roles. Its `firmwareControls=false` mode owns only
actual Aura USB endpoints, allowing an accessory on another manufacturer's host without advertising
ASUS laptop firmware controls. Endpoint topology changes republish the service descriptor set;
suspend/detach closes handles and resume discovers fresh ones.

Discovery and resume send no lighting configuration. An uncertain write closes that module and is
not automatically repeated. A later explicit command is admitted normally. Successful explicit
writes publish observed state; no Aura readback of colors or power settings is invented. Before any
write, those settings remain unknown. Normal-module power masks use HHD's explicit preference
defaults for fields not yet authored; these are desired settings, not observed originals. Persistent
settings stay on the device at shutdown. Packet/lifecycle test sources use injected endpoints and do
not establish hardware acceptance.

## Upstream refresh 2026-12-18

Reviewed
[HC 1.5.2.1](https://github.com/Valkirie/HandheldCompanion/tree/047ce1b6b649e2b057c0eceaecca5cef6415cd0d),
[HHD master 960ebb2](https://github.com/hhd-dev/hhd/tree/960ebb2ee45d36bc27aea3cee653fae01ebadbf1)
and
[InputPlumber v0.86.1](https://github.com/ShadowBlip/InputPlumber/tree/0b3e1f263918e69899469c9720dc230dc3d9dca6).
HC has no change to the AYN, Minisforum or generic ASUS devices since a250b19.

- **GPD WIN Max 3 (G1638-01).** HHD
  [f7de013](https://github.com/hhd-dev/hhd/commit/f7de0134cfc4ec315014e1ad16843e0d65864de0) adds the
  product, and
  [3d59160](https://github.com/hhd-dev/hhd/commit/3d59160f7d1f9500bb277dc41aa1a2d158cb0cab) /
  [24c58b1](https://github.com/hhd-dev/hhd/commit/24c58b1dc1d838904f4110d4f48d8da3c5e5badd) give it
  DPTC profiles of 20, 40 and 80 W. It is a power-only record with that 20-80 W range, like the
  other HHD GPD power records.
- **KONKR FIT.** HHD
  [8436dc6](https://github.com/hhd-dev/hhd/commit/8436dc694eec660c76927035a827c9810d1cf8ed) maps
  product `KONKR FIT` to the 8/15/25 W handheld DPTC profiles. It is a power-only record with that
  range; its AYANEO 3 style button mapping is evdev data and is not inferred.
- Both records are hardware-unverified and do not claim a controller, fan or lighting.

Not applied, tracked in the [refresh summary](../../../../docs/upstream-refresh-2026-12-18.md): the
ADVAN X-PLAY (board `ARP31B-070P2-XCL`, controller 2F24:0135, report 0x03 byte 9 bits for Game
Assistant, M1 and M2; HHD
[e012b7d](https://github.com/hhd-dev/hhd/commit/e012b7da81273e6a615c1819d74e1ebeecd9947f),
[fd72e75](https://github.com/hhd-dev/hhd/commit/fd72e7550e4f13b98678b63566d5d51f00f2464f)) because
its Windows SMBIOS manufacturer is unknown, and the WIN Max 3 MODE button on 2F24:0137 report 0x15
(HHD [af61252](https://github.com/hhd-dev/hhd/commit/af6125215825ba23368f2c788e2d17703cc9b880)),
which needs a Windows capture of its report framing. HHD
[7111e8e](https://github.com/hhd-dev/hhd/commit/7111e8e4795eb5789e81ff83ae86b757f5ea2dc0) records
the F21-F24 keys an AYANEO 2S sends with the SuiPlay BIOS; which SMBIOS product that unit reports is
unknown.
