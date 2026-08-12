# VST3 compatibility matrix

VST3 compatibility attaches to an exact package hash, worker/protocol version, operating system, and architecture. `Certified` means the complete state, controls, repeatability, and cleanup checklist passed. `Compatible` means core scan, describe, and render work, with optional or certification checks still missing. `Unsupported` is an expected result for a plugin outside the headless profile. `Failed` means the plugin or host behaved incorrectly and requires investigation.

MusicMCP does not yet enable VST3 by default. The broad release gate requires at least three independent real Windows x64 instruments and representative audio effects to be `Certified`.

## Current evidence

| Package/class | Exact identity | Platform | Classification | Verified | Missing before certification |
|---|---|---|---|---|---|
| Steinberg SDK MDA, `mda Piano` | package `6a96539ef630df3c03aba5de21ffb2b1e8330c6625ea22ccc3383677da120838`; class `5653544D4441706D6461207069616E6F`; version `3.8.1.0` | Windows x64 | `Compatible` fixture | Complete-package scan, descriptor, buses, parameters, initialized state capture, preset restore, static parameter render, sustain through `IMidiMapping`, finite stereo output, latency/tail reporting, standalone render, mixed `RenderStart`, stems, manifest, analysis, identical repeated track hashes, and no residual plugin worker | It is an SDK fixture, not an independent real instrument. The remaining semantic controls and Steinberg validator evidence are not yet recorded. |
| Steinberg SDK MDA, `mda Delay` | package `6a96539ef630df3c03aba5de21ffb2b1e8330c6625ea22ccc3383677da120838`; class `5653546D6461796D64612064656C6179`; version `3.8.1.0` | Windows x64 | `Compatible` fixture | Complete-package scan, main stereo input/output topology, static parameters, sample-indexed VST3 parameter automation, master-bus insertion, wet/dry mix, finite output, manifest provenance, cleanup, and identical repeated master hashes | It is an SDK fixture, not an independent effect. State restore, nonzero latency/tail, track/send-bus placement, malformed restart behavior, and third-party compatibility remain to be certified. |
| Steinberg SDK MDA, `mda EPiano`, `mda DX10`, `mda JX10` | Same package; individual class IDs returned by scan | Windows x64 | Not assessed | Factory enumeration and deterministic descriptor generation | Describe, state, render, controls, repetition, and cleanup |

The fixture package is never redistributed by MusicMCP. Evidence paths produced during local testing are intentionally ignored and are not part of the repository.

## Certification checklist

For each candidate, record:

- exact package, module, descriptor, worker, and bridge hashes;
- plugin name/version, platform, architecture, and licensing mechanism;
- scan and repeated describe results;
- initialized-state capture, restored-state capture, and restored note render;
- each declared semantic control, including an explicit unsupported result when absent;
- latency, tail, restart observations, finite-output check, and peak;
- two repeated render hashes, noting when a plugin is best-effort rather than bit-identical;
- timeout/crash behavior and confirmation that no worker remains after every operation;
- optional capabilities that prevent `Certified` status.
