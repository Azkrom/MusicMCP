# Phase Two Implementation

Status: implemented local MVP engine

Phase two extends the phase-one compiler without coupling project data to FluidSynth. `Instrument` and `Drums` tracks compile to renderer-neutral note events; `Audio` tracks compile to exact sample placements; all sources then enter the same explicit mixer graph.

## Render order

```text
project → validate → compile → FluidSynth/sample sources
        → track inserts → pre-fader sends → volume/pan automation
        → post-fader sends → buses → master → dither/WAV
        → optional FLAC → analysis → manifest → atomic publish
```

The mixer validates acyclic bus routing and processes buses in stable topological/ID order. Effects and dither use fixed algorithms and seeds. The render profile bounds effect tails, and every published stem begins at sample zero with the same length as the master.

## Analysis semantics

`Analysis.json` reports measurable engineering characteristics: peak, RMS, crest factor, DC offset, clipped samples, silence spans, stereo balance/correlation/width, spectral centroid and rolloff, six frequency bands, onset density, and section-local metrics. These fields intentionally do not claim that a composition or mix is aesthetically good.

When FFmpeg is explicitly supplied, its `loudnorm` measurement pass adds integrated LUFS, loudness range, true peak, and threshold with the algorithm recorded as `FFmpeg.loudnorm`.

## Current constraints

- Audio clips are unwarped. They may be resampled but are not time-stretched to tempo.
- Automation targets volume and pan in phase two; effect-parameter automation remains reserved.
- Named/bar range rendering applies to audio and analysis. `Song.mid` remains the full project and the manifest reports this.
- Instrument release tails crossing a selected range end are cropped before built-in mixer tails.
- The in-memory mixer is intentionally bounded to `Int32.MaxValue` frames. Streaming long-form rendering is the next scalability gate.
- FLAC and LUFS need an independently installed, explicitly selected FFmpeg executable.

## Scalability gate

`examples/Benchmark16/Project.json` is a 182-second, 16-track, 5,760-note fixture at 48 kHz. On the implementation machine, 20 deterministic compiler passes averaged 7.18 ms. The phase-two estimator reports approximately 2,466 MiB peak memory and 850 MiB of 24-bit master/stem artifacts for a full render.

The original phase-two implementation exceeded the 1,536 MiB guard because it materialized every complete track, bus, stem, and working copy. The subsequent streaming-hardening milestone replaced that execution path. Render memory is now estimated from the configured block size, bus working buffers, and stateful effect storage rather than song duration; artifact disk usage still scales with song length and output count. Named-section renders remain available for workflow speed and smaller artifacts.
