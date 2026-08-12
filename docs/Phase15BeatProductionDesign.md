# Phase 15: Beat Production Design

> Implementation status: Phase 15.1 is implemented. Schema 0.4, compiled event expression, `LayeredSampler` per-hit controls, and the `BeatWrite` MCP mutation are covered by unit and stdio smoke tests. Sections describing Phases 15.2–16 remain the forward design.

## 1. Outcome

Phase 15 turns MusicMCP from a capable deterministic sequencer into a practical beat-production foundation. An agent should be able to author a complete drum groove in one or two calls, use layered samples expressively, create real kick-driven sidechain movement, and receive useful objective feedback without hiding the resulting music in an opaque generator state.

The central rule is:

> Compact beat instructions are authoring inputs. The saved project contains the explicit, deterministic musical events they produced.

Probability, swing, grooves, ratchets, flams, and seeded variation are therefore resolved when a mutation is committed. Rendering never rerolls a beat. The project remains readable, reviewable in Git, directly editable, and independent of the renderer.

## 2. Goals and non-goals

### Goals

- Create common trap, house, boom-bap, pop, and electronic drum patterns with a small number of agent-friendly MCP calls.
- Preserve exact event-level results in the project rather than storing unresolved generative rules.
- Add per-hit expression without coupling composition data to a specific sample or plugin.
- Make layered kits easy to assemble from workspace-local WAV assets.
- Add a real keyed sidechain processing path while keeping memory proportional to block size rather than song length.
- Provide measurable beat and mix feedback while making no claim to judge taste or musical quality.
- Preserve existing schema, project, renderer, and direct-file-edit workflows.

### Non-goals

- A traditional DAW UI or live recording workflow.
- Third-party plugin hosting in the MusicMCP process.
- Automatic sample licensing decisions.
- General-purpose time stretching, slicing, or transient warping.
- An opaque neural beat generator.
- A numerical “good beat” score.

## 3. Existing boundary and required changes

The current `LayeredSampler` already provides velocity layers, articulations, deterministic round robin, choke groups, loops, envelopes, tuning, and per-zone gain and pan. This is the correct rendering base for drums.

Two architectural boundaries need to change:

1. `DrumHit` is currently flattened into an ordinary `CompiledNote` immediately after its logical sound is mapped to a MIDI note. This loses the logical drum identity and leaves no place for per-hit gain, pan, tuning, sample start, or decay.
2. Each effect currently receives only its own stereo block. A sidechain compressor cannot receive a separate key signal, so true kick-to-bass ducking is impossible without changing the block-processing contract.

The project format does not need a renderer-specific redesign. It needs a small renderer-neutral expression model and an explicit keyed-effect route.

```mermaid
flowchart LR
    A["Agent"] --> B["BeatWrite / BeatTransform"]
    B --> C["Deterministic Beat Materializer"]
    C --> D["Explicit DrumHits + Expressions"]
    D --> E["Validator"]
    E --> F["Compiler"]
    F --> G["Compiled Events"]
    G --> H["LayeredSampler Dry Blocks"]
    H --> I["Two-Pass Block Mixer"]
    I --> J["Master + Stems"]
    J --> K["Beat Analysis"]
    K --> A
```

## 4. Schema 0.4

### 4.1 Per-hit expression

Add the following optional properties to `DrumHit`. Their defaults describe the current behavior, so all schema 0.3 projects migrate without a musical change.

| Property | Default | Valid range | Meaning |
|---|---:|---:|---|
| `GainDb` | `0` | `-60..24` | Gain adjustment for this hit |
| `Pan` | `0` | `-1..1` | Per-hit stereo position |
| `TuneCents` | `0` | `-2400..2400` | Pitch adjustment relative to the selected zone |
| `SampleStartOffsetSamples` | `0` | `0..10000000` | Additional source offset after the zone start |
| `DecayMs` | omitted | `0..30000` | Optional per-voice amplitude decay override |

These values express musical performance, not sampler implementation. A future plugin or native drum renderer can interpret the same data.

Probability, swing, ratchet count, flam timing, and groove-template identifiers are deliberately not persisted on `DrumHit`. `BeatWrite` resolves them into ordinary explicit hits.

### 4.2 Compiled event expression

Preserve expression and origin through the compiler:

```csharp
public sealed record CompiledEventExpression(
    double GainDb = 0,
    double Pan = 0,
    double TuneCents = 0,
    long SampleStartOffsetSamples = 0,
    double? DecayMs = null);

public enum CompiledEventKind
{
    Note,
    Drum
}
```

`CompiledNote` gains `EventKind`, nullable `LogicalSound`, and `Expression`. This keeps a unified scheduling path while retaining the information renderers, manifests, diagnostics, and analysis require.

The first implementation applies non-default expression to `LayeredSampler`. Other backends must either explicitly support a field or produce a validation diagnostic; they must not silently discard non-default expression.

### 4.3 Keyed effects

Extend `EffectDefinition` with:

```csharp
public sealed record EffectDefinition
{
    public required string Id { get; init; }
    public required string Type { get; init; }
    public IReadOnlyDictionary<string, double> Parameters { get; init; }
        = new Dictionary<string, double>();
    public string? SidechainSourceRef { get; init; }
    public SidechainTap SidechainTap { get; init; } = SidechainTap.TrackDry;
}

public enum SidechainTap
{
    TrackDry
}
```

Phase 15 permits a track dry signal as a sidechain key. Post-insert, post-fader, bus, and feedback-capable routes are deferred until the mixer has an explicit dependency graph.

### 4.4 Compatibility and canonicalization

- The loader continues accepting schema 0.1 through 0.3.
- Migration to 0.4 fills expression defaults and leaves the audible result unchanged.
- Omitted default fields and explicitly written default fields must produce the same canonical project hash.
- Compiled-track cache keys include event expression and keyed-effect routing.
- Schema generation must reconcile its backend enumeration with the already implemented `WavetableSynth` backend as a Phase 15 prerequisite.

## 5. Beat authoring API

### 5.1 `BeatWrite`

`BeatWrite` is the primary high-level mutation. It expands compact lanes into explicit `DrumHit` values and commits them through the existing revision-checked mutation path.

```csharp
public sealed record BeatWriteRequest(
    string ProjectPath,
    string ExpectedRevision,
    string PatternId,
    BeatWriteMode Mode,
    string StepQ,
    IReadOnlyList<BeatLaneInput> Lanes,
    double SwingPercent = 50,
    string? StartQ = null,
    string? EndQ = null,
    int Seed = 0,
    string IdPrefix = "Beat",
    GrooveInput? Groove = null,
    bool DryRun = false);

public sealed record BeatLaneInput(
    string Sound,
    string Sequence,
    int Velocity = 96,
    int AccentVelocity = 118,
    int GhostVelocity = 55,
    string Articulation = "Default",
    IReadOnlyList<int>? VelocityCycle = null,
    IReadOnlyList<BeatStepOverride>? Overrides = null);

public sealed record BeatStepOverride(
    int Step,
    bool? Enabled = null,
    int? Velocity = null,
    int OffsetTicks = 0,
    int RatchetCount = 1,
    int? FlamTicks = null,
    double Probability = 1,
    double GainDb = 0,
    double Pan = 0,
    double TuneCents = 0,
    long SampleStartOffsetSamples = 0,
    double? DecayMs = null);

public sealed record GrooveInput(
    IReadOnlyList<int> OffsetTicks,
    IReadOnlyList<int>? VelocityDelta = null,
    double Strength = 1);
```

Sequence tokens are intentionally small:

| Token | Meaning |
|---|---|
| `x` | Normal hit |
| `X` | Accent |
| `g` | Ghost hit |
| `-` | Rest |
| whitespace or `|` | Visual separator, ignored |

Example: `x--- x--- x--- x---` is a four-on-the-floor kick lane at a sixteenth-note step size.

#### Exact semantics

- `StepQ` uses exact quarter-note units. With the current convention, `1/4` is a sixteenth note. It must map to an integral project tick or validation fails.
- A short sequence may repeat only when its token count evenly divides the selected range. No silent truncation is allowed.
- `SwingPercent` is `50` for straight timing and approximately `66.667` for triplet swing. It is limited to `50..75`.
- For each pair of steps, the second-step delay is `Round((2 * StepTicks * SwingPercent / 100) - StepTicks)`.
- Groove offsets are exact tick values. `Strength` scales offsets and velocity deltas deterministically.
- `RatchetCount` materializes evenly spaced hits within a step and is limited to `1..8`.
- `FlamTicks` materializes one secondary hit at the requested signed offset. Flam and ratchet cannot be combined in the first implementation.
- Generated events must stay inside the pattern and selected range. Boundary violations are errors rather than silent clamping.
- Output is sorted by offset, logical sound, and stable ID.

#### Deterministic probability

Probability is resolved during the write, using a stable hash of:

```text
Seed + ProjectId + PatternId + LogicalSound + AbsoluteStep + OverrideIdentity
```

The result reports every omitted step. Only realized hits enter the project. Rendering seed changes never alter the pattern.

#### Mutation modes

| Mode | Behavior |
|---|---|
| `Append` | Add generated hits and reject ID collisions |
| `ReplaceAllDrums` | Replace drum hits but preserve pitched notes |
| `ReplaceRange` | Replace drum hits in the selected range only |
| `MergeById` | Replace matching generated IDs and preserve all others |

The result includes the normal mutation result, generated-hit count, probability omissions, replaced-hit count, timing summary, and warnings. `DryRun` returns the exact expansion without changing the project.

### 5.2 Example `BeatWrite` call

```json
{
  "ProjectPath": "BeatDemo/Project.json",
  "ExpectedRevision": "sha256:...",
  "PatternId": "ChorusDrums",
  "Mode": "ReplaceAllDrums",
  "StepQ": "1/4",
  "SwingPercent": 58,
  "Seed": 1842,
  "Lanes": [
    {
      "Sound": "Kick",
      "Sequence": "x--- --x- x--- ---x",
      "Velocity": 110
    },
    {
      "Sound": "Snare",
      "Sequence": "---- X--- ---- X---",
      "Velocity": 112,
      "GhostVelocity": 48,
      "Overrides": [
        { "Step": 7, "Enabled": true, "Velocity": 48, "OffsetTicks": -7 }
      ]
    },
    {
      "Sound": "ClosedHat",
      "Sequence": "xxxxxxxxxxxxxxxx",
      "VelocityCycle": [84, 61, 76, 58],
      "Overrides": [
        { "Step": 14, "RatchetCount": 3, "Probability": 0.85, "Pan": 0.12 }
      ]
    }
  ]
}
```

After this call, the file contains only explicit `DrumHit` records. A reviewer does not need the materializer to understand what will play.

### 5.3 `BeatTransform`

`BeatTransform` applies a bounded list of deterministic operations to existing drum hits selected by pattern, range, and logical sound. Initial operations are:

- `ApplyGroove`
- `VelocityShape`
- `Rotate`
- `Ratchet`
- `Flam`
- `SeededDropout`

Every operation materializes its result and supports `DryRun`. Operations execute in request order. The response includes counts and before/after event hashes so an agent can reason about the mutation without reinspecting the whole project.

This remains a single high-level tool rather than six tiny MCP tools.

### 5.4 `GrooveCatalog`

`GrooveCatalog` is read-only and returns documented built-in templates as exact tick offsets and velocity deltas at a stated PPQ. Names are conveniences, not persistent magic. `BeatWrite` records the resolved offsets in explicit event timing.

Initial templates should be factual timing presets, not genre promises: `Straight`, `Swing54`, `Swing58`, `Swing62`, `TripletSwing`, and `AlternatingPushPull`.

## 6. Drum-kit authoring

The existing `SamplerMapGenerate` remains the precise low-level authoring operation. Phase 15 adds two agent-oriented operations on top of the same schema and renderer.

### `DrumKitInspect`

Scans a workspace-local directory without mutating the project. It returns WAV metadata, streamed hashes, filename tokens, suggested logical sounds, detected round-robin groups, explicit velocity-layer tokens, and warnings.

Suggestions are never treated as facts. Loudness alone must not be used to infer velocity layers by default.

### `DrumKitBuild`

Atomically declares selected assets, builds a `LayeredSampler` map, assigns stable drum-map notes, and updates one render binding. It supports `DryRun` and optimistic revision checking.

Recommended naming convention:

```text
Kick__hard__rr1.wav
Kick__hard__rr2.wav
Kick__soft__rr1.wav
Snare__default__rr1.wav
ClosedHat__default__rr1.wav
OpenHat__default__rr1.wav
```

The builder uses explicit tokens when available. Closed and open hats share a choke group. Logical sounds receive conventional MIDI notes by default, such as Kick 36, Snare 38, Clap 39, ClosedHat 42, and OpenHat 46, but the resulting project stores the mapping explicitly.

The build report warns when source/license metadata is missing. It does not claim that an asset is legally reusable.

## 7. LayeredSampler changes

At voice creation, combine fixed zone settings and per-event expression:

```text
EffectiveGain = ZoneGain + EventGain
EffectivePan = Clamp(ZonePan + EventPan)
EffectiveTune = ZoneTune + EventTune
EffectiveSourceStart = ZoneSourceStart + EventSampleStartOffset
EffectiveDecay = EventDecay when present, otherwise configured envelope decay
```

Effective values are validated for finite ranges and valid source bounds. Per-event expression participates in the track cache and manifest hashes. Round robin, velocity-layer choice, choke behavior, seek resets, and seeded determinism remain unchanged.

Per-hit filters, pitch envelopes, and sample reversal are deferred until the expression model has real use cases and renderer-neutral semantics.

## 8. Two-pass mixer and real sidechain

### 8.1 Block contract

Change the effect processor contract from receiving only its own block to receiving an immutable processing context:

```csharp
public sealed record AudioProcessContext(
    int SampleRate,
    long BlockStartSample,
    int SampleCount,
    IReadOnlyDictionary<string, StereoBlockView> SidechainSources);
```

The effect still mutates only its destination spans. A keyed processor reads its source through `AudioProcessContext`.

### 8.2 Execution order

For each audio block:

1. Render every track into a reusable dry-track block.
2. Expose those dry blocks as read-only keyed sources.
3. Process track inserts, faders, stems, and sends.
4. Accumulate bus inputs.
5. Process bus inserts and the master path.
6. Write the block to output encoders.

This retains streaming behavior. The additional working memory is proportional to `(TrackCount + BusCount) * BlockSize`, not song length. Sixty-four stereo tracks at a 512-sample block require roughly 256 KiB for the extra dry blocks.

Restricting the first sidechain tap to `TrackDry` also prevents routing cycles. More taps require an explicit acyclic dependency graph and are not silently approximated.

### 8.3 Initial effects

`Builtin.SidechainCompressor`:

| Parameter | Range |
|---|---:|
| `ThresholdDb` | `-60..0` |
| `Ratio` | `1..40` |
| `AttackMs` | `0.01..200` |
| `ReleaseMs` | `5..2000` |
| `KneeDb` | `0..24` |
| `MakeupDb` | `-24..24` |
| `Mix` | `0..1` |
| `SidechainHighPassHz` | `20..500` |

`Builtin.SoftClipper`:

| Parameter | Range |
|---|---:|
| `DriveDb` | `0..36` |
| `CeilingDb` | `-12..0` |
| `Mix` | `0..1` |

The clipper is a deterministic, bounded MVP processor. It does not claim alias-free analog modeling. Oversampling can be added later as a render-quality option without changing project composition data.

A transient shaper and fuller saturator belong in Phase 15.4 after keyed processing is proven block-size deterministic.

## 9. Beat analysis

Add `BeatAnalyze` as an objective report over a render and, when available, its stems:

- onset density overall and by low, mid, and high frequency bands;
- peak, RMS, crest factor, clipping, and headroom by section;
- low-band stereo correlation and mono-compatibility warning;
- kick/bass envelope overlap when explicitly identified stems exist;
- drum-event timing distribution and velocity spread from project data;
- silence and suspiciously inactive lanes.

Kick/bass overlap is a measurement of simultaneous energy, not a declaration that the mix is bad. Onset counts do not measure groove quality. Reports must use language such as “measured,” “detected,” and “may indicate,” never a taste score.

## 10. 808 and monophonic bass path

A convincing 808 workflow follows the beat core as Phase 16 rather than complicating the first schema change. The recommended renderer is a dedicated asset-free `MonoBassSynth`, because monophonic priority, legato, and glide differ fundamentally from the existing polyphonic synth path.

Initial parameters:

- waveform: sine through triangle;
- attack and release;
- glide time and legato enable;
- pitch-envelope depth and time;
- drive and output gain;
- low-pass cutoff;
- one-voice priority behavior.

Overlapping notes signal legato glide in the first version, so existing `NoteEvent` data can express slides without another schema addition. A later explicit note-expression model can add transition-specific slide control if overlapping-note semantics prove insufficient.

Generic `MusicWrite` can author bass notes. A dedicated `BassLineWrite` should be added only if agent traces show repeated high-friction workflows that cannot be solved cleanly with batch note writes.

## 11. Security and resource limits

All new operations use the existing hardened workspace service and revision-checked atomic mutation path.

Required limits:

- at most 64 lanes per `BeatWrite`;
- at most 4,096 steps per lane;
- at most 100,000 generated hits per call;
- ratchet count at most 8;
- finite numeric values only;
- exact rational and tick conversion with overflow checks;
- configured limits for inspected files, total asset bytes, decoded duration, and WAV channels;
- streamed asset hashing;
- no symlink, junction, or reparse-point escape;
- no unrestricted globs or paths outside the project root;
- sidechain references must resolve to an existing track and a supported tap;
- no self-key route in the initial sidechain implementation;
- cancellation and timeout checks throughout kit inspection, materialization, render, and analysis.

`DryRun` observes the same validation and resource limits as a committing call.

## 12. MCP surface after Phase 15

Add these high-level tools:

| Tool | Kind | Purpose |
|---|---|---|
| `BeatWrite` | Mutation | Expand compact lanes into explicit drum hits |
| `BeatTransform` | Mutation | Apply deterministic groove and variation operations in bulk |
| `GrooveCatalog` | Read-only | Discover exact built-in groove templates |
| `DrumKitInspect` | Read-only | Inspect and classify workspace-local drum samples |
| `DrumKitBuild` | Mutation | Build a layered kit and binding atomically |
| `BeatAnalyze` | Read-only/compute | Report objective beat and mix measurements |

Existing `MusicWrite`, `MusicTransform`, `SamplerMapGenerate`, render, validation, catalog, and inspection tools remain available. Direct project-file editing remains a first-class workflow.

## 13. Delivery plan

### Phase 15.0 — Contract prerequisites

- Reconcile generated schema backend values with the renderer catalog, including `WavetableSynth`.
- Add schema 0.4 migration and canonical-default tests.
- Define compiled event expression and capability diagnostics.

Exit criterion: old projects load and hash canonically; unsupported expression cannot be silently ignored.

### Phase 15.1 — First vertical slice

- Add per-hit expression to `DrumHit`, compiler output, validation, and `LayeredSampler` voices.
- Implement `BeatWrite` with lanes, accents, ghosts, swing, probability, ratchets, overrides, range replacement, and dry-run.
- Add the MCP tool and update schemas, examples, smoke tests, and manifest/cache coverage.

Exit criterion: one MCP call creates and renders a deterministic, expressive multi-lane beat; reopening and rerendering produces the same project and audio hashes on a pinned runtime.

### Phase 15.2 — Groove and kit workflow

- Implement `BeatTransform` and `GrooveCatalog`.
- Implement `DrumKitInspect` and `DrumKitBuild` on top of existing sampler maps.
- Add license/source warnings and inspection limits.

Exit criterion: an agent can inspect a local sample folder, preview the mapping, build a layered/choked kit, and apply a reviewable groove without manual zone authoring.

### Phase 15.3 — Keyed mixer

- Introduce dry-track block storage and `AudioProcessContext`.
- Add sidechain routing validation and compilation.
- Implement `Builtin.SidechainCompressor` and `Builtin.SoftClipper`.

Exit criterion: a house bass track can be audibly ducked by a kick track, deterministically across supported block sizes, while memory remains independent of song duration.

### Phase 15.4 — Production feedback and tone shaping

- Add transient shaper and saturator after DSP acceptance tests are defined.
- Implement `BeatAnalyze` with stem-aware kick/bass measurements.
- Ship three copyright-clean example projects and rendered fixtures.

Exit criterion: the example projects demonstrate distinct beat workflows and return useful, carefully worded objective reports.

### Phase 16 — 808 bass

- Implement `MonoBassSynth` with overlap-driven legato glide.
- Add pitch envelope, drive, and deterministic voice-priority tests.
- Add a trap example using hat ratchets and an 808 slide.

## 14. Acceptance matrix

| Demonstration | Required capabilities |
|---|---|
| Trap, 140 BPM half-time | hat velocity cycle, deterministic ratchet/probability, layered drums; 808 slide in Phase 16 |
| House, 124 BPM | four-on-floor kick, offbeat hats, kick-keyed bass compressor |
| Boom-bap, 92 BPM | 56–62% swing, ghost snare, round robin, layered velocities, soft clipping |

Automated coverage must include:

- exact materialized events from a known lane request;
- same seed producing the same project hash;
- a different seed changing only seeded decisions;
- omitted defaults hashing identically to explicit defaults;
- ratchet, flam, swing, and range boundary failures;
- stable IDs and mutation conflict behavior;
- per-hit sampler expression across seek and block-size changes;
- sidechain output independent of track iteration order;
- block-size deterministic sidechain state;
- invalid or cyclic route rejection;
- resource-limit and workspace-escape rejection;
- working memory that does not scale with song duration.

## 15. Deliberately deferred

- Sample slicing, beat detection, and transient-aware time stretching.
- Post-fader and bus sidechain keys.
- Arbitrary feedback routing.
- Per-hit filters, reversal, and granular playback.
- Plugin-based drum instruments or effects in the main process.
- Live pads, recording, and low-latency monitoring.
- A large named genre-pattern library.
- Subjective mix or composition scoring.

## 16. First implementation milestone

Build Phase 15.1 first. It is the smallest slice that materially improves beat creation while proving the most important contracts:

1. schema 0.4 remains renderer-neutral;
2. compact agent instructions become explicit deterministic events;
3. event expression survives validation, compilation, caching, and manifests;
4. the current sampler can use that expression without a new audio engine;
5. old projects and direct file editing remain fully supported.

Do not begin with sidechain DSP or an 808 synth. Those are valuable, but `BeatWrite` plus per-hit expression immediately improves every drum renderer and establishes the data boundary the later mixer and bass work depend on.
