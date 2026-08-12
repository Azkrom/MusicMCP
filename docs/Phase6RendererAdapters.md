# Renderer-adapter and built-in-synth milestone

Status: implemented roadmap Phase 3 native-instrument slice

This milestone removes the remaining hard-coded FluidSynth dependency from application rendering. Tracks now select logical renderer backends, opened once per render job through `IInstrumentRenderer`, and receive block-readable sources through `IInstrumentRendererSession`. The mixer and project arrangement remain backend-independent.

## Project schema 0.2

Schema 0.2 makes `AssetRef` conditional rather than universally required and adds `Preset` plus numeric `Parameters` to render bindings:

```json
{
  "$Schema": "https://musicmcp.local/schema/project-0.2.json",
  "SchemaVersion": "0.2.0",
  "RenderProfiles": [
    {
      "Id": "Profile.Preview",
      "Bindings": [
        {
          "PaletteRef": "Palette.Pad",
          "Backend": "BuiltinSynth",
          "Preset": "WarmPad",
          "Parameters": {
            "CutoffHz": 2400,
            "StereoWidth": 0.72,
            "ReleaseMs": 1400
          }
        }
      ]
    }
  ]
}
```

Schema 0.1 remains directly loadable, valid, and renderable. New projects are created as 0.2. A `BuiltinSynth` binding is rejected in a 0.1 document, while existing FluidSynth bindings retain their original shape and output.

## Renderer contract

`MusicMcp.Renderers.Abstractions` defines:

- `IInstrumentRenderer`, identified by stable backend ID;
- one job-scoped `IInstrumentRendererSession` per active backend;
- `RenderedInstrumentSource`, which returns an `IAudioBlockSource`;
- backend/runtime information and a determinism classification; and
- per-track preset and effective-parameter provenance.

FluidSynth implements the adapter through isolated raw-WAV block sources. The new built-in backend synthesizes directly into requested blocks and does not require an intermediate file or external executable. A mixed project can use both because sessions are opened only for backends actually referenced by note-bearing tracks.

## Built-in synth

The initial native synth is deliberately small and useful for dependency-free previews. Presets are:

| Preset | Character |
| --- | --- |
| `Init` | sine initialization tone |
| `WarmPad` | slow detuned saw/triangle stereo pad |
| `Bass` | filtered square/sine bass |
| `Pluck` | fast-decay saw/pulse pluck |
| `Lead` | detuned pulse/saw lead |

Parameters are `GainDb`, `AttackMs`, `DecayMs`, `Sustain`, `ReleaseMs`, `CutoffHz`, `DetuneCents`, `StereoWidth`, `PulseWidth`, `MasterTuneCents`, and integer `VoiceLimit`. Validation owns the public ranges. Voice phases and stereo placement are derived from the render seed and stable note ID. Voice stealing is bounded and deterministic.

Oscillator, ADSR, and one-pole filter state persist across arbitrary source blocks. Release tails extend the source length but remain capped by the render profile’s maximum tail policy. This synth uses lightweight naive waveforms rather than band-limited oscillators, so it is a capable preview source, not a replacement for a high-end virtual analog instrument.

## Discovery and provenance

The `InstrumentCatalog` MCP tool reports both backends, asset requirements, determinism labels, built-in presets, and supported parameter ranges. Agents therefore do not have to guess strings or inspect implementation code.

Every rendered instrument track adds a manifest entry containing backend, preset/program description, effective-parameter SHA-256, determinism label, and renderer assembly version. FluidSynth executable/version/hash and SoundFont asset hashes remain recorded separately. A built-in-only manifest has `FluidSynth: null` and an empty asset list.

Both backends are labeled `StrictOnPinnedRuntime`: repeated renders on the same pinned runtime must be byte-identical. Cross-runtime and cross-architecture WAV identity is not promised because floating-point transcendental implementations can differ.

## Verification

- 22/22 unit and integration tests pass.
- Built-in source samples are exactly equal when read in 257- and 512-frame blocks.
- Release tails and non-silent output are covered.
- Complete built-in render jobs repeat to the same master SHA-256.
- Two real asset-free fixture renders produced master SHA-256 `c14a2a2854eafcbc4d409f30478b4eb71c3a23d3ff8836c5bb452074081a2051`.
- The refactored FluidSynth adapter reproduced the prior chorus master exactly: `eb179d61fe8823684900f59cb10e70b2169065dcad13e186f6cf3ae1ff094269`.
- MCP smoke verifies `InstrumentCatalog` through the real stdio server.

The runnable fixture is `examples/BuiltinSynth/Project.json` and has no assets.

## Next capability boundary

Incremental instrument rendering and immutable project snapshots are implemented in [Phase7IncrementalRendering.md](Phase7IncrementalRendering.md). Logical articulation mapping and velocity-layer/round-robin sample instruments are implemented in [Phase8LayeredSampler.md](Phase8LayeredSampler.md). MusicXML/DAWproject export prototypes remain. Plugin hosting still remains behind the existing isolation, latency, and recovery gate.
