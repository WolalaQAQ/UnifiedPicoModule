# Changelog

English | [简体中文](CHANGELOG_zh.md)

## [0.6.0] - 2026-12-14

### Features
- **Pure TCP transport for `PicoFacialBridge` (`Bridge.Transport: "Tcp"`)**: Added a framed TCP client (`BridgeTcpSource`) targeting `127.0.0.1:19030` by default (configurable via `Bridge.IP` and optional `Bridge.Port`) to pair with **`PicoFacialBridge v0.9.0+`** over `adb -d forward tcp:19030 tcp:19030`. Enables eye and face tracking over an ordinary USB data cable on isolated LANs (such as campus Wi-Fi with AP isolation) without a relay executable or USB tethering.
- **Full `BridgeSplit` parity over TCP**: Supports incremental `[uint16 LE len][payload]` (1–4096 bytes) reassembly across fragmented and coalesced TCP reads, `PXR_MODE` capability negotiation, `E` / `A` / `F` / `X` v1/v2 decoding, `MARCO\0` / `POLO` heartbeats, live `SetExternalMouthActive` face-channel handover (for `MFR1` / external mouth trackers without dropping eyes), immediate-EOF reconnect pacing on `ReconnectMs` when `adb forward` closes before Bridge starts, and graceful `STOP` + FIN on teardown.
- **Automated TCP transport test suite**: Added `tools/BridgeTcpTests` and `tools/test-bridge-tcp.ps1` covering configuration validation, fragmented/coalesced framing, external-mouth renegotiation, immediate-EOF retries, invalid length disconnects, and abrupt drop recovery, wired into the release workflow.

### Design Rationale
- Extracted the transport-agnostic snapshot, deduplication, diagnostics, and lifecycle logic into `TrackingSourceBase`, allowing `BridgeUdpSource`, `StreamingUdpSource`, and `BridgeTcpSource` to share identical decoding and stale-handling semantics while keeping `UnifiedPicoModule` strictly a network receiver with zero ADB or USB device code.
- Keeping `Bridge.Transport` defaulted to `"Udp"` and `Bridge.Port` defaulted to `null` preserves 100% compatibility with existing `v0.5.0` configs and LAN discovery workflows.

### Notes & Caveats
- Single DLL remains compatible with both **VRCFaceTracking 5.4.5** and **VRCFT 6.0.0.0**.
- TCP mode supports `BridgeSplit` only (`DaemonLegacy536` is rejected/reset on TCP) and pairs with **`PicoFacialBridge v0.9.0+`**. After physically unplugging and replugging the USB cable, re-run `adb -d forward tcp:19030 tcp:19030` if the forward rule disappears; `UnifiedPicoModule` reconnects automatically without restarting VRCFT.
- Verified with `BridgeTcpTests` (7/7), `TongueTests` (47/47), VRCFT 5.4.5 (19/19) and VRCFT 6.0.0.0 (30/30) compatibility checks, live loopback interop against `PicoFacialBridge`'s Java `LoopbackTcp`, and real-headset end-to-end testing by [@Enderingit](https://github.com/Enderingit) on PICO 4 Pro (PICO OS 5.13.7.S, `PicoET-Enhance 2.9.0`, `PICO Connect 10.6.6` wired USB, Steam VRCFT, VRChat: ~90 Hz `X` v2, `drops=0`, including unplug/replug recovery). Long-duration multi-hour stability has not yet been tested.

## [0.5.0] - 2026-12-06

### Features
- **PC-side extended whole-mouth & tongue reception (`MFR1`, Experimental)**: Graduates the `v0.5.0-beta.1` receiver onto `main`, pairing with **`PicoET-Enhance v2.9.0+`**. Receives 50-channel whole-mouth and tongue tracking outputs (including tongue out, left, right, up, down, roll, and finer lip/cheek blendshapes) from `PicoET PC Studio` over IPv4 loopback UDP (`127.0.0.1:45682`, configurable via `Tongue.Enabled` and `Tongue.Port`), while retaining `TJR1` / `TJR2` tongue-only compatibility.
- **Seamless handover with native Bridge tracking**: When `PicoET PC Studio` actively sends `MFR1` frames covering all 33 native mouth channels, the module automatically pauses `PicoFacialBridge` face demand (`PXR_SUB` mask `3 → 1`) while keeping 90 Hz eye tracking uninterrupted; when PC Studio stops or times out, native Bridge face tracking resumes automatically.
- **Partial-channel safety**: If `MFR1` supplies only a subset of channels (such as a 6-channel tongue-only personal model or during a headset native-label dropout), only the active channels are overwritten while native Bridge jaw and lip tracking stays intact.
- **VRCFT 5.4.5 & VRCFT 6 compatible**: Ships as a single DLL preserving the validated VRCFT 6 pupil write-boundary behavior from `v0.4.1`.

### Design Rationale
- **Live routing stays in PC Studio**: Hybrid vs. Model-Only presets and per-channel source switches are controlled directly in `PicoET PC Studio`, so you can adjust routing live without editing module JSON or restarting VRCFaceTracking. Standard `PicoFacialBridge → UnifiedPicoModule` users require no configuration changes.

### Notes & Caveats
- **Experimental feature — feedback & datasets welcome**: Extended whole-mouth and tongue tracking paired with `PicoET-Enhance v2.9.0+` PC Studio is still experimental, and cross-person generalization cannot yet be confirmed. Feedback via [GitHub Issues](https://github.com/WolalaQAQ/PicoET-Enhance/issues) or the community group is warmly welcome—and sharing a recorded dataset captured in PC Studio to help improve cross-user generalization would be deeply appreciated!
- **Pairing & defaults**: `Tongue.Enabled` defaults to `true` on `127.0.0.1:45682`. When `DisableFaceTracking` is `true` (such as PICO eyes + Cymple mouth), no tongue socket is opened and no external mouth channels are written.
- **Legacy config keys tolerated**: `Tongue.MouthMode` and `Tongue.HybridChannels` are no longer needed and are safely ignored if present in existing JSON files.

## [0.4.1] - 2026-11-05

### Features
- Support Steam VRCFT 6.0.0.0 (`3d363792`) with the same DLL used by VRCFT 5.4.5.
- Fix missing pupil measurements being encoded as constriction in VRCFT 6; retain measured values and VRCFT 5's configured neutral diameter.
- Add isolated compatibility checks for both official host versions, including native OSC output and legacy Avatar routing.

### Design Rationale
- Use VRCFT 6's unavailable-measurement sentinel only at the SDK write boundary, keeping source selection, processing and configuration defaults unchanged.
- Keep the 5.4.5 compilation target and use the host's existing OSC sender; no replacement host or SDK is included.

### Notes & Caveats
- Official 5.4.5 and Steam 6 component checks cover loading, channel ownership, input clocks, pupil validity/expiry and actual OSC serialization. Real Cymple/VRCFT 6 mixing and Avatar rendering remain untested.

## [0.4.0] - 2026-10-17

### Features
- Accept BridgeSplit `X` v2 with separate left-eye, right-eye and mouth source clocks, update bits, reception sequences and freshness.
- Report per-group reception, processing and coalescing, plus new versus repeated SDK writes and timing distributions.
- Keep the module process's timer resolution effective when VRCFT runs in the background. In testing this restored the module's consumption rate to about 90 Hz.

### Design Rationale
- Process only groups with a new source sample. Fast eye updates retain mouth output without rerunning mouth smoothing, tongue holds or channel gain.
- Save the module process's Windows timer policy and clear only `IGNORE_TIMER_RESOLUTION` while tracking. On stop or failure, restore only that bit's original control/state settings, preserving other current policy bits. This keeps official VRCFT 5.4.5's timer request effective in the background without changing priorities or CPU throttling. It applies to the module's own sandbox process only; the VRCFT host process is not touched.
- Build against the official VRCFaceTracking release commit `7add148` (the Steam build, assembly 5.4.5.0) instead of a later upstream commit. The module code and its output are identical under both.

### Notes & Caveats
- `X` v1 and existing formats remain supported; `X` v2 requires PicoFacialBridge 0.5.0 or later and PicoET-Enhance 2.3.0 or later. Configuration defaults, expression-derived gaze/eyelids and measured-pupil handling are unchanged.
- Validated on a PICO 4 Pro with official VRCFT 5.4.5 in an 84-second worn Virtual Desktop session (Cymple mouth with PICO eyes), plus eye-only and combined PICO tracking. About 89.7 `X` packets per second arrived with a new eye source each. This was a short session, not a long-duration stability test.
- SDK write counts are not OSC or Avatar refresh rates. The official host passes module output to OSC at roughly 61–78 Hz; the patch described in the PicoET-Enhance README raises that to about 87–88 Hz.

## [0.3.0] - 2026-10-15

### Features
- Decode BridgeSplit `X` v1 packets carrying independent right inner brow and per-eye quality states alongside the standard eye/face shapes.
- Derive gaze from the `EyeLook` shapes and eyelid openness from `1 - EyeBlink` for every sender and packet type, including independent-expression `X` packets.

### Changed
- The 83-byte `E` packet keeps its wire format and now supplies only the measured pupil diameter; its native gaze and openness fields are decoded but not output.
- Existing configurations keep loading after the removed fields below are dropped: they are reported as unknown keys and ignored, and the file is not rewritten.

### Removed
- Remove the native gaze/openness resolution branch and the `AdaptiveGazeFilter` smoothing filter.
- Remove the `EyePolicy`, `OpennessPolicy`, `GazeSmoothing` and `LegacyPerEyeGaze` configuration fields.

### Design Rationale
- Track per-eye cache provenance so an initially invalid X eye cannot inherit prior fused/native or ordinary-expression animation values; later invalid samples hold that eye's own last valid value.
- One expression-driven eye path keeps ordinary and independent packets identical in behavior, and removes a smoothing stage whose parameters were selected only offline.
- Preserve official VRCFT compatibility and separate brow values. Combined-brow averaging remains a host/avatar parameter choice; no host replacement or avatar-specific maximum-copy mode is included.

### Notes & Caveats
- Requires sender support for `X`: PicoFacialBridge 0.4.0 or later, with PicoET-Enhance 2.2.0 or later for independent per-eye expressions. Normal mode still accepts Bridge 0.3.0 or later; older receivers reject `X`. Quality state -1 remains unknown while its supplied data is usable.
- Validated on official VRCFT 5.4.5 with PicoFacialBridge 0.4.0 and PicoET-Enhance 2.2.0: recorded eye images replayed through native eye inference reached the PC, and `E` and dual-channel `X` values matched their source outputs. The replay used about 23.7 Hz recorded images in an accelerated loop, so it verifies inference throughput and delivery, not an original 90 Hz camera sequence.
- Release builds of the module and ConfigTool succeed. Single-eye quality failure (state 0), reference recovery and long live-camera use remain unverified. The Avatar's combined brow parameter averages the two sides; separate left/right brow parameters are needed to see independent values.

## [0.2.0] - 2026-10-11

### Added
- Enable per-eye OneEuro smoothing for native gaze by default, adapting strength to eyelid closure.
- Add `DualLightCutoffHz` and `DualBeta` for independent enhanced-mode light filtering and speed response. Logs show effective parameters and per-eye filter weights.

### Changed
- Default normal gaze to 100/4 Hz, Beta 1 and Blink 0.30/0.60; dual to 250/4 Hz, Beta 8 and Openness 0.80/0.45. Confirmation and eyelid smoothing are 350/150 ms.
- Fresh configurations and omitted fields use the defaults; explicit values are retained. Legacy-module imports continue to disable the added smoothing.

### Fixed
- Fix eyelid jumps caused by temporary Blink fallback when enhanced native openness is invalid. Hold that eye's last valid value instead.
- Select gaze sources by protocol and capability, retaining the last value during invalidity; align automatic source eligibility with this selection.
- Hold the last output across data and connection timeouts by default. Set the new `Stale.NeutralizeOnTimeout` option to `true` to restore timeout neutralization.
- Disable filtering when smoothing configuration validation fails.

## [0.1.2] - 2026-10-10

### Fixed
- Use EyeBlink for eyelid closure in normal mode, fixing partial closure being overridden by native Openness fixed at 1.

### Added
- Add `OpennessPolicy`, defaulting to `Auto`: normal mode uses Blink, while enhanced mode prefers native Openness with Blink fallback. Select `BlendshapeOnly` or `NativePreferred` for a fixed eyelid source policy; gaze remains configured by `EyePolicy`.
- Log the openness source and support independent eyelid policy in automatic source selection and configuration migration.

### Validation
- Module and ConfigTool Release builds pass with no warnings or errors; the default and example configurations pass validation.
- Headset revalidation is pending.

## [0.1.1] - 2026-10-03

### Fixed
- Capture immutable source snapshots before sampling the evaluation clock. A concurrently received frame can no longer appear to arrive in the future, briefly clear facial output, reset temporal postprocessing, or trigger an unnecessary source fallback.
- Use the same snapshots and timestamp for source selection, tracking evaluation and diagnostics.

### Validation
- Module and ConfigTool Release builds pass with no warnings or errors.
- The concurrency fix has not yet been revalidated on a headset or under network scheduling stress.

## [0.1.0] - 2026-10-01

### Added
- Initial independent VRCFaceTracking module targeting VRCFT 5.4.5 / .NET 10.
- BridgeSplit subscriptions, legacy daemon packets, and streaming formats on ports 29765 and 29763, with automatic source selection and optional fallback.
- Native-priority eye tracking, expression mapping, configurable postprocessing, and an offline configuration and migration tool.
