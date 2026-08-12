# Phase 16 design: offline plugin effects and routed mix graph

Status: **Validated for implementation**

Phase 16 adds approved VST3 and CLAP audio effects to track, bus, and master insert chains while retaining MusicMCP's local-first, deterministic-project, disposable-worker, and bounded-memory architecture. It does not add real-time playback, plugin editor windows, arbitrary sidechains, feedback routing, or surround processing.

## 1. Outcome

After this phase, an agent can:

- scan and describe headless audio-effect plugins;
- save and restore hash-pinned effect state;
- process a WAV through one approved effect as a diagnostic operation;
- place approved plugin effects in serial track, bus, and master insert chains;
- combine built-in and plugin effects in declared order;
- use the existing pre-fader sends, post-fader sends, bus outputs, stems, and master output with plugin-processed audio;
- automate approved plugin parameters with sample-indexed project automation;
- render without holding whole-song audio buffers in memory;
- receive structured topology, latency, restart, timeout, crash, non-finite output, and unsupported-parameter failures;
- record effect identities, state, parameters, implementation hashes, latency, tails, and output hashes in render provenance.

## 2. Fixed scope

The initial audio-effect profile requires:

- one active main mono or stereo audio input;
- one active main mono or stereo audio output;
- 32-bit floating-point offline processing;
- stable latency and topology for the operation;
- no required UI, helper process, external transport, or sidechain;
- no required secondary input, output, or event bus.

The host may deactivate optional sidechains, auxiliary inputs, secondary outputs, and event buses. A plugin is rejected only when successful processing requires an unsupported bus to remain active.

Mono input is duplicated when a stereo upstream source feeds a mono-only effect. Mono output is duplicated into the stereo MusicMCP graph. Stereo is the canonical internal routing shape. More complex layouts are rejected rather than guessed.

## 3. Why the mixer cannot call a new worker for each block

The existing streaming mixer invokes in-process `IAudioBlockProcessor` objects for each block. Plugin instruments and all third-party code instead run in a disposable process with one bounded request and response.

Starting a worker for every block would:

- reset effect state on every block;
- break compressors, reverbs, delays, filters, oversampling, and parameter smoothing;
- make latency and tails incorrect;
- create thousands of processes for an ordinary song;
- recreate the process-accumulation problem already fixed in earlier phases.

Phase 16 therefore uses an offline file graph. Each plugin worker stays alive for one complete effect operation, reads and writes audio in bounded blocks, and exits. This preserves continuous plugin state and worker isolation without whole-song memory buffers.

## 4. Runtime architecture

```mermaid
flowchart LR
    Sources["Instrument and audio sources"] --> TrackInput["Track source WAV"]
    TrackInput --> TrackChain["Track insert chain"]
    TrackChain --> TrackPre["Track pre-fader tap"]
    TrackPre --> TrackFader["Track fader and pan"]
    TrackFader --> TrackStem["Aligned track stem"]
    TrackPre --> PreSend["Pre-fader sends"]
    TrackStem --> PostSend["Post-fader sends and output"]
    PreSend --> BusInput["Streamed bus sum"]
    PostSend --> BusInput
    BusInput --> BusChain["Bus insert chain"]
    BusChain --> BusFader["Bus fader and pan"]
    BusFader --> BusStem["Aligned bus stem"]
    BusStem --> Downstream["Downstream bus or master"]
    Downstream --> MasterChain["Master insert chain"]
    MasterChain --> Master["Master WAV"]
    TrackChain --> Worker["Disposable plugin worker"]
    BusChain --> Worker
    MasterChain --> Worker
    Worker --> Adapter{"CLAP or VST3 adapter"}
```

All graph files live in the unpublished render job directory. The completed directory is atomically published only after validation, rendering, analysis, and manifest creation succeed.

## 5. Project schema 0.6

Extend `EffectDefinition` rather than creating a separate routing format:

```json
{
  "Id": "Effect.DrumGlue",
  "Type": "Plugin",
  "Bypass": false,
  "Mix": 1.0,
  "Plugin": {
    "Format": "Vst3",
    "PluginId": "00112233445566778899AABBCCDDEEFF",
    "ClassId": "00112233445566778899AABBCCDDEEFF",
    "PackageSha256": "...",
    "BinarySha256": "...",
    "PackageManifestFormat": "MusicMcpPluginPackageManifestV1",
    "DescriptorFormat": "MusicMcpPluginDescriptorV1",
    "DescriptorSha256": "...",
    "StateAssetRef": "Asset.DrumGlueState",
    "Parameters": {
      "42": 0.65
    }
  }
}
```

Rules:

- `Type` is `Plugin` exactly when `Plugin` is present.
- Built-in effects reject `Plugin`.
- Plugin effects reject the built-in `Parameters` property; their static values live in `Plugin.Parameters`.
- `Bypass` defaults to `false`.
- `Mix` defaults to `1` and is constrained to `0..1`.
- A bypassed plugin remains validated and hash-pinned but is not loaded during rendering.
- Effect IDs remain unique within their insert chain.
- Plugin state remains a project asset with `Kind: PluginState`.
- Installation paths and root IDs never enter the project.

Schema 0.5 projects migrate mechanically to 0.6 with unchanged behavior.

## 6. Automation

Plugin-specific parameter automation is profile-specific and uses:

```text
Track.Keys/Mixer/Inserts/Effect.Filter/PluginParameter/42
Bus.Drums/Mixer/Inserts/Effect.Glue/PluginParameter/7
Bus.Master/Mixer/Inserts/Effect.Limiter/PluginParameter/11
```

The compiler produces sample-indexed `ParameterValue` events. Linear lanes are materialized at block boundaries and original points; step lanes retain explicit points. VST3 values are normalized `0..1`. CLAP values use the plugin's plain parameter domain. Values are finite and bounded by the described parameter metadata during diagnostic operations; project-only validation can enforce only format-level bounds without loading plugin code.

Automation is part of the effect-stage cache/provenance hash. Unknown effects, malformed IDs, and automation targeting a built-in or bypassed effect are rejected.

## 7. Worker protocol

Add `RenderEffect` without changing the existing protocol-v2 hash domains:

```text
PluginRenderEffectRequest
  identity and complete package identity
  input/output paths and expected input hash
  sample rate, block size, seed
  input frame count and maximum additional tail
  static parameters and parameter event stream
  state reference and path
  transport points

PluginRenderEffectResponse
  output hash, frame count, peak
  latency and tail provenance
  compatibility and restart observations
```

The operation is additive to protocol v2. Existing approvals do not change because descriptor/package canonicalization and identity semantics do not change.

The worker validates input WAV structure, sample rate, channel count, frame count, and SHA-256 before plugin loading. It streams input and output. Output publication remains host-side after worker exit, package revalidation, and output-hash verification.

## 8. VST3 effect lifecycle

The VST3 bridge follows:

1. load the exact approved bundle and processor class;
2. initialize component/controller and synchronize state;
3. restore optional `.vstpreset`;
4. apply static normalized parameters;
5. select one supported main input and main output;
6. deactivate optional sidechains, secondary outputs, and event buses;
7. set offline mode and float32 processing;
8. activate component and start processing;
9. submit input audio, transport, and parameter queues in bounded blocks;
10. process additional zero input within the remaining global tail budget;
11. compensate the reported latency by discarding the leading delayed output;
12. reject latency, I/O, reload, routing, parameter-ID mapping, MIDI-mapping, unknown, or non-finite changes that invalidate the render;
13. stop, deactivate, disconnect, release, unload, and exit.

The bridge reports optional input buses but does not treat their existence as incompatibility. It rejects only a plugin that fails with the supported active topology.

## 9. CLAP effect lifecycle

The CLAP host:

1. validates the exact module/package hash;
2. instantiates the selected plugin;
3. restores optional opaque state;
4. selects one main mono/stereo audio input and output;
5. enables offline mode when supported;
6. activates once for the complete file;
7. sends transport, plain parameter values, parameter automation, and continuous audio blocks;
8. compensates reported latency and processes a bounded tail;
9. rejects unsupported required topology, malformed output, non-finite samples, crash, or timeout;
10. stops, deactivates, destroys, unloads, and exits.

Optional audio inputs and outputs are not synonymous with unsupported. The initial profile uses only the main supported pair.

## 10. Offline routing graph

The application compiles current tracks, sends, buses, output routes, and insert order into a DAG. Bus cycles remain invalid.

Execution order:

1. stream each combined track source into a job-local float WAV;
2. process its serial insert chain in declaration order;
3. expose the post-insert pre-fader tap;
4. create pre-fader send contributions;
5. apply volume/pan automation and write the track stem;
6. create post-fader send and output contributions;
7. process buses in stable topological order;
8. stream-sum each bus's contributions;
9. process bus inserts, fader, sends, stem, and output;
10. process the master inserts and publish the master;
11. pad shorter stems and bus stems to the final master length.

Every sum and file transform uses the configured block size. Intermediate file names derive from safe internal sequence numbers, not project-controlled paths.

## 11. Latency compensation

Each plugin operation compensates its own stable reported latency before returning audio. Therefore every graph edge remains aligned to input frame zero, and summing points do not need a second graph-wide delay line in the initial offline architecture.

This is equivalent to graph delay compensation for a feed-forward offline graph because each serial node returns a time-aligned result. It also keeps wet and dry routes aligned. The response and manifest still record the raw reported latency for diagnosis.

A latency change during processing is a hard failure. A later real-time graph would require explicit cumulative path latency; this phase does not claim real-time semantics.

## 12. Tails and output length

- The profile's `MaximumTailSeconds` is the global additional-tail budget.
- Each stage receives at most the remaining frames before `base length + maximum tail`.
- Built-in and plugin stages process zero input to release their state.
- Serial effects may consume the shared budget but cannot extend it repeatedly.
- Parallel bus contributions are summed to the longest bounded contribution.
- All stems are padded to final master length for alignment.
- Infinite or unknown tails terminate at the global limit and report `MaximumTailReached`.

## 13. Caching and provenance

The existing instrument-source cache remains unchanged. Phase 16 adds an effect-stage descriptor containing:

- input audio SHA-256;
- effect identity and complete package identity;
- state SHA-256;
- static parameters and automation;
- sample rate, block size, seed, transport, mix, and bypass;
- worker and bridge implementation hashes.

The first vertical slice may rerun effect stages while preserving the descriptor and provenance boundary. Persistent effect-stage cache storage can then be enabled without changing project files or routing semantics.

The render manifest adds ordered effect entries for each track/bus/master channel, including compatibility, latency, tail, state, parameters, and implementation hashes.

## 14. MCP surface

Retain the existing high-level tools and add only one diagnostic operation:

| Tool | Purpose |
|---|---|
| `PluginDescribe` | Reports instrument/effect topology and compatible profiles |
| `PluginEffectRender` | Processes one project-contained WAV through one exactly approved plugin effect |
| `ProjectApply` | Adds/removes/reorders effects and edits routing in atomic batches |
| `ProjectInspect` | Returns insert chains, sends, bus edges, and plugin identities |
| `ProjectValidate` | Validates graph, bindings, state assets, automation, and render readiness |
| `RenderStart` | Executes the complete offline graph |

No tool call is required per audio block or automation point.

## 15. Security boundaries

- No project-controlled absolute plugin paths.
- Exact approval covers identity, descriptor, binary, complete package, platform, and architecture.
- Package and binary hashes are checked before and after every operation.
- Input audio and state hashes are checked before plugin loading.
- All plugin code runs outside the MCP server.
- Workers retain timeout, process-count, memory, and kill-on-close limits.
- Worker stdout remains one bounded structured response.
- Plugin output is job-local until finite audio, size, frame count, and hash checks pass.
- Intermediate files never overwrite project assets.
- Reparse points remain rejected in workspaces and plugin packages.
- Network and arbitrary filesystem access are still disclosed limitations of the current OS worker boundary; this phase does not silently claim a stronger sandbox.

## 16. Cross-platform behavior

Windows x64 is implemented and certified first. CLAP remains structurally portable. Each VST3 platform requires its own compiled bridge, package conventions, worker tests, and compatibility matrix. Project bindings remain portable when the same identity/package approval exists locally.

## 17. Deliberately deferred

- sidechain inputs;
- more than one active input or output bus;
- surround and ambisonic layouts;
- VST3 audio effects that require event input;
- plugin-generated events;
- feedback routing;
- live monitoring or recording;
- plugin editor windows;
- sample-accurate bypass automation;
- dynamic plugin insertion/removal during a render;
- persistent cross-render plugin processes;
- real-time shared-memory block transport;
- effect-stage persistent cache eviction UI.

## 18. Validated issues and resolutions

### 18.1 Worker lifetime versus block mixer

Issue: the mixer is block-streamed, but a disposable worker cannot be recreated for each block without losing DSP state.

Resolution: use a disk-backed DAG and one worker per complete effect stage. Memory remains proportional to block size; disk use is bounded and estimated.

### 18.2 Bus effects cannot be post-processed after the old mixer

Issue: processing a rendered bus stem after the existing mixer would not affect downstream buses or master output.

Resolution: compile routing into explicit contribution, bus-sum, insert, fader, and downstream stages. Plugin-processed bus audio is routed before downstream sums.

### 18.3 Parallel latency alignment

Issue: wet/dry routes comb-filter when one branch retains plugin latency.

Resolution: every offline plugin stage removes its stable leading latency before returning audio. Uncompensated plugin audio never enters the graph.

### 18.4 Tail multiplication

Issue: giving every serial plugin the full tail allowance could extend a song by the limit for every effect.

Resolution: all nodes share one absolute end frame, `base length + MaximumTailSamples`.

### 18.5 Partial renders and effect history

Issue: starting a section render at the section boundary resets compressor, delay, reverb, and plugin history, so it cannot equal the same range cut from a full render.

Resolution: Phase 16 rejects partial renders when plugin effects are active. A later pre-roll/checkpoint-state design can enable them without pretending the result is equivalent.

### 18.6 Stems with different effect tails

Issue: track and bus stages naturally produce different lengths.

Resolution: write bounded variable-length intermediates, determine master length, then zero-pad all published stems to that exact length.

### 18.7 Optional buses

Issue: rejecting any plugin that advertises an audio input or auxiliary output excludes ordinary effects and instruments.

Resolution: activate one supported main pair, deactivate optional buses, and reject only plugins that cannot process that topology.

### 18.8 Automation portability

Issue: numeric plugin parameter IDs are not renderer-neutral.

Resolution: plugin parameter automation is explicitly profile/effect-specific. Musical controls such as sustain and expression retain their separate semantic targets.

### 18.9 Cache correctness

Issue: mixer-only or automation changes could reuse stale processed audio.

Resolution: effect descriptors include exact input audio, routing-relevant settings, plugin identity, state, parameters, automation, runtime, and implementation hashes.

### 18.10 Failure publication

Issue: a crash after some bus or stem files are written could expose a partial render.

Resolution: every artifact stays in the job directory and the output directory is moved into place only after all operations and checks succeed.

## 19. Implementation milestones

### Phase 16A: contracts and standalone effects

- schema 0.6 effect binding;
- validation and migration;
- `RenderEffect` protocol;
- VST3 and CLAP main input/output processing;
- standalone `PluginEffectRender` service/tool;
- effect compatibility descriptions;
- latency, tail, state, parameters, and output validation.

Gate: an approved deterministic effect processes a fixture WAV twice with finite, repeatable output and no residual worker.

### Phase 16B: routed project integration

- disk-backed routing DAG;
- serial mixed built-in/plugin chains;
- track, bus, and master plugin inserts;
- pre/post sends and bus output routing;
- aligned stems;
- global tail bound;
- partial-render rejection;
- render manifest effect provenance.

Gate: a project with a track plugin effect, send bus plugin effect, master plugin effect, and built-in effects renders aligned master, track stems, and bus stems.

### Phase 16C: parameter automation and hardening

- plugin parameter event payloads;
- profile-specific automation validation;
- CLAP plain and VST3 normalized queues;
- restart/latency mutation rejection;
- malformed, hanging, crashing, non-finite, topology, tail, and path fixtures;
- disk and worker resource estimates.

Gate: automated tests cover the graph, worker failures, cache descriptors, automation, cleanup, and unchanged legacy renders.

### Phase 16D: compatibility and release gate

- at least one certified VST3 and one certified CLAP audio effect on Windows x64;
- repeated stateful renders;
- track, bus, and master matrix entries;
- setup/troubleshooting documentation;
- packaged native bridge and worker.

Gate: no high-severity correctness or containment issue remains. Unsupported plugins stay explicit compatibility results, not silent degradation.

## 20. Implementation checkpoint

The repository is checkpointed after this validated design and before schema, protocol, worker, renderer, mixer, or MCP implementation changes. The checkpoint provides a clean rollback point to the complete Phase 15 instrument host.
