# Logical-articulation and layered-sampler milestone

Status: implemented

Phase 8 adds schema 0.3 and a renderer-neutral articulation boundary. Notes and drum hits carry a logical `Articulation` name such as `Default`, `Staccato`, or `Pizzicato`. A render profile decides how a backend realizes that name. The first implementation is the deterministic `LayeredSampler` adapter.

## Schema 0.3

`NoteEvent` and `DrumHit` now have an optional `Articulation` property whose default is `Default`. Omitted and explicitly written `Default` values normalize to the same 0.3 composition hash, while legacy 0.1/0.2 revision hashes remain unchanged. `RenderBinding.Sampler.Zones` maps performance conditions to project audio assets. Each zone can define:

- root, low, and high pitches;
- minimum and maximum velocity;
- logical articulation;
- round-robin group and stable index;
- choke group;
- one-shot behavior;
- gain, tuning, and pan;
- source start/end frames; and
- an optional forward loop.

The binding's numeric `Parameters` configure global `GainDb`, ADSR times/level, `ChokeReleaseMs`, and bounded `VoiceLimit`. Old 0.1 and 0.2 documents remain directly loadable. New projects use 0.3.

Validation checks parameter ranges, pitch/velocity ordering, unique zone IDs, audio-asset references, loops, one-shot incompatibilities, and sample-map coverage. An articulation, velocity, or transposed pitch with no matching zone is therefore reported by `ProjectValidate` before a render starts.

## Deterministic selection

For each compiled note, every matching non-round-robin zone is layered. Matching zones with the same `RoundRobinGroup` select exactly one member. Selection advances in stable event order from a seed-derived starting offset, so repeated notes alternate while the same project/profile/runtime repeats exactly.

Round-robin state is local to the track render. It never depends on wall-clock time, thread scheduling, prior previews, or mutable global state. The chosen result is covered by the existing track cache key through compiled note IDs/timing, seed, complete sampler map, renderer binary, runtime identity, and actual sample hashes.

## Block renderer

The sampler implements `IAudioBlockSource` and feeds the streaming mixer directly. It does not allocate whole-song or whole-instrument buffers. Each active voice keeps a 2,048-frame read window over a shared `WavBlockSource`; source frames are fetched on demand and pitch-mapped with deterministic linear interpolation.

Voices support:

- sample-rate conversion and chromatic root-note pitch mapping;
- equal-power zone pan and velocity/gain scaling;
- attack, decay, sustain, release, and fast choke release;
- forward loops for held instruments;
- natural one-shot completion for drums; and
- deterministic envelope-based voice stealing under the configured limit.

When a note starts in a choke group, older voices in that group enter the configured choke release before the new batch is created. Multiple zones started by the same note do not choke one another.

## Assets and provenance

Sampler assets are ordinary project assets with `Kind: "Audio"`. Paths are resolved through the hardened project filesystem, WAV files are read in blocks, declared hashes are enforced, and actual hashes are returned through renderer descriptors. The render manifest therefore records every used sample hash, the sampler implementation hash, the normalized zone/parameter hash, and Phase 7 cache provenance.

`InstrumentCatalog` advertises `LayeredSampler`, its parameters, and capabilities so agents do not need to guess backend strings. The runnable fixture is `examples/LayeredSampler/Project.json`; `GenerateAssets.ps1` creates six small deterministic WAVs without downloads.

## Current limitations

- Sample input is RIFF WAV supported by `WavBlockSource`; FLAC decoding remains a future asset-ingest feature. A documented SFZ subset is available through Phase 9 authoring tools.
- Resampling is linear. A band-limited production-quality resampler can replace it without changing schema 0.3.
- Loops are forward-only and have no crossfade.
- Articulation names are preserved in MusicMCP projects and sampler rendering, but the current Standard MIDI export does not emit keyswitch/controller mappings.
- Release triggers, legato transitions, pedal behavior, mic-position controls, and disk prefetch scheduling are deferred.

## Verification

- 24/24 unit and integration tests pass.
- Sampler output is sample-exact across 257- and 512-frame reads.
- Tests cover schema parsing, render-ready asset validation, unmapped-articulation diagnostics, velocity layers, seeded alternating round robins, looping, one-shots, and choke groups.
- Full renderer/cache integration produces misses on the first render and hits on the second with identical master hashes.
- The example rendered twice with master SHA-256 `ac74e86793132d3f25a07243d59f8cf33fb4e220aab74636acbe0a5dc80cfcec`.

## Next capability boundary

Sampler authoring and SFZ import are implemented in [Phase9SamplerAuthoring.md](Phase9SamplerAuthoring.md). Interchange export and higher-quality resampling remain the next independent capability boundaries.
