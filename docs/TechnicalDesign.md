# Technical Design: Local-First Agent-Controlled Music Production Engine

Status: Proposed architecture
Research snapshot: 2026-08-11
Working name: MusicMCP

## 1. Executive summary

MusicMCP should be a small, headless music project compiler, not a miniature conventional DAW and not a text-to-waveform model. An AI agent writes or transforms a structured project; a deterministic engine validates and compiles that project into timed musical events; replaceable render backends turn those events into PCM; a small mixer produces a master and stems; analysis reports measurable properties; and an MCP server exposes the operations that benefit from engine knowledge.

The recommended implementation is C# on .NET 10 LTS. The initial renderer should use FluidSynth as a pinned external process for SoundFont synthesis, DryWetMIDI for MIDI import/export, a small native C# block mixer and built-in effect set, and FFmpeg as an optional, pinned codec and loudness-analysis tool. This is lightweight enough for local use but does not couple the song model to General MIDI. FluidSynth is an active, cross-platform SoundFont renderer with a documented fast-render mode and LGPL licensing; the current project reports releases through 2.5.7 in July 2026 ([FluidSynth repository](https://github.com/FluidSynth/fluidsynth), [manual](https://www.fluidsynth.org/wiki/UserManual/), [documentation](https://www.fluidsynth.org/documentation/)).

The canonical format should be strict JSON validated by JSON Schema 2020-12, stored as an ordinary Git-friendly directory. JSON is less pleasant for comments than YAML, but it has the best combination of unambiguous parsing, schema support, agent reliability, canonical hashing, and cross-language tooling. The format should use exact musical positions and rational durations rather than floating-point seconds. Render-specific bindings live in profiles, so changing a SoundFont program to a CLAP or VST3 instrument does not rewrite notes or arrangement data.

The MCP surface should be deliberately small. Agents can edit project files directly and use MCP for validated atomic batches, high-level musical writing and transformations, catalog discovery, MIDI conversion, rendering, and analysis. The server should not maintain an implicit “open project.” Every call names a project and carries an expected revision when it writes. That fits the current stateless MCP model and prevents lost updates. The current MCP 2026-07-28 specification explicitly recommends visible handles instead of hidden connection state and supports JSON Schema 2020-12 structured tool I/O ([MCP tools specification](https://modelcontextprotocol.io/specification/2026-07-28/server/tools), [2026-07-28 release](https://blog.modelcontextprotocol.io/posts/2026-07-28/)).

The smallest serious MVP is a vertical slice that supports tempo and meter maps, instrument and drum tracks, reusable note patterns, sections, SoundFont bindings, WAV master and track stems, MIDI export, validation, a few deterministic mixer processors, and objective audio analysis. VST3/CLAP hosting, time-stretching, notation engraving, recording, and a full GUI should be deferred until the compiler, render contract, and agent workflow are stable.

### Decision summary

| Area | Recommendation | Reason |
|---|---|---|
| Core language | C# / .NET 10 LTS | Strong types, current official MCP SDK, good MIDI library, cross-platform deployment, fast enough for block DSP |
| Canonical format | Strict JSON + JSON Schema 2020-12 | Predictable for agents and tools, schema-driven, canonicalizable, Git-friendly |
| Canonical time | Musical positions plus exact rational quarter-note durations | No float drift; survives tempo changes; readable and deterministic |
| MVP synthesizer | FluidSynth subprocess, version pinned | Mature, active, cross-platform, headless SF2/SF3 rendering |
| MIDI | DryWetMIDI | Capable .NET MIDI API, MIT license, high-level timing and transformation support |
| Mixer | Small streaming C# mixer | Own routing semantics and deterministic gain/pan/effect order without a DAW dependency |
| Audio codecs | Native WAV first; optional pinned FFmpeg for FLAC/MP3 and decoding | WAV is the stable render interchange; FFmpeg has broad format and analysis support |
| Analysis | Native/NWaves metrics + FFmpeg EBU R128; optional MIR sidecar later | Lightweight objective feedback without pretending to score musical taste |
| MCP transport | Local stdio first | Small attack surface, no port/auth setup, natural fit for Codex |
| Plugin path | Isolated C++ worker later; CLAP first, VST3 second | Plugin faults and nondeterminism do not compromise the core; both APIs are now permissively licensed |
| UI | None in MVP; optional thin player/timeline later | The project files and agent are the primary interface |

## 2. Recommended overall architecture

The system should have six separable layers.

1. **Project model and schema.** Typed domain objects, JSON reader/writer, migrations, semantic validation, stable identifiers, and canonical hashing.
2. **Music compiler.** Expands reusable patterns and clips, resolves tempo/meter, materializes deterministic high-level operations, maps articulations, and creates an immutable render plan.
3. **Render backends.** Implement `IInstrumentRenderer` and produce timestamped stereo PCM blocks. The MVP has `FluidSynthRenderer` and `SampleRenderer`. Later backends can include native synths, SFZ, CLAP, VST3, or an external DAW bridge.
4. **Audio graph.** Streams track audio through inserts, gain/pan, sends, buses, master processing, and stem taps. The graph is explicit, validated as acyclic, and has a fixed processing order.
5. **Application services.** Validation, inspection, catalog, import/export, render jobs, analysis, asset management, and render manifests. Both CLI and MCP call the same services.
6. **Adapters.** A console CLI, local stdio MCP server, optional Streamable HTTP server, and eventually a thin playback/timeline application.

The canonical project must never contain an executable command line or a native plugin path. It refers to logical assets, instruments, effects, and stable plugin identifiers. A local lock file resolves those references to approved paths and hashes. This keeps composition data portable and makes the local machine-specific boundary explicit.

The core should use ports/adapters rather than embedding FluidSynth concepts in tracks:

```csharp
public interface IInstrumentRenderer
{
    RendererCapabilities GetCapabilities();
    Task RenderAsync(RenderPlan Plan, AudioSink Sink, CancellationToken CancellationToken);
}

public interface IAudioProcessor
{
    int LatencySamples { get; }
    int TailSamples { get; }
    void Process(AudioBlock Block, AutomationSlice Automation);
}
```

Code identifiers, public JSON properties, and MCP tool names use PascalCase. Logs use scoped prefixes such as `[MusicMcp:Renderer]` and `[MusicMcp:Project]`.

## 3. Architecture diagram

```mermaid
flowchart TD
    User["User instruction"] --> Agent["Codex or another MCP-capable agent"]
    Agent -->|"direct, reviewable edits"| Project["Music project directory\nProject.json + Patterns + Profiles + Assets"]
    Agent -->|"high-level tools"| Mcp["MusicMCP server\nlocal stdio first"]
    Mcp --> Services["Application services\ninspect · validate · transform · render · analyze"]
    Services --> Project
    Project --> Compiler["Project compiler\nschema → semantic validation → immutable render plan"]
    Compiler --> Events["Exact event timeline\nnotes · control · audio clips · automation"]
    Events --> Fluid["FluidSynth worker\nSF2/SF3"]
    Events --> Samples["Sample renderer\nWAV one-shots and clips"]
    Events -.-> Plugins["Future isolated plugin worker\nCLAP / VST3 / LV2"]
    Fluid --> Graph["Deterministic block mixer\ninserts · gain/pan · sends · buses · master"]
    Samples --> Graph
    Plugins -.-> Graph
    Graph --> Wav["Canonical float/PCM WAV\nmaster + stems"]
    Wav --> Codec["Optional pinned FFmpeg\nFLAC / MP3"]
    Wav --> Analysis["Objective analysis\nLUFS · peaks · silence · spectrum · stereo · sections"]
    Analysis --> Mcp
    Mcp --> Agent
    Compiler --> Midi["SMF MIDI export"]
```

## 4. Recommended language and why

### Recommendation: C# on .NET 10 LTS

.NET 10 is an active LTS release supported through November 2028, and it can publish self-contained, OS-specific single-file applications ([.NET support policy](https://dotnet.microsoft.com/en-us/platform/support/policy), [single-file deployment](https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/overview)). The official MCP C# SDK 2.0 implements the 2026-07-28 protocol, supports stdio and HTTP, and exposes the Tasks extension as an optional package ([C# SDK repository](https://github.com/modelcontextprotocol/csharp-sdk), [.NET SDK 2.0 announcement](https://devblogs.microsoft.com/dotnet/announcing-v20-of-the-official-mcp-csharp-sdk/)).

C# is the best fit because:

- Project compilation and semantic validation benefit from discriminated domain types, nullable analysis, and predictable serialization.
- DryWetMIDI provides mature SMF reading/writing, tempo maps, high-level notes, quantization, and music-theory utilities under MIT ([DryWetMIDI](https://github.com/melanchall/drywetmidi)).
- Audio blocks can be processed with spans and pooled arrays without Python interpreter overhead.
- The CLI and MCP server can share dependency injection, cancellation, logging, configuration, and job services.
- The core can stay managed while native renderers run behind explicit process or P/Invoke boundaries.
- A framework-dependent development build stays small, while release packages can be self-contained.

Native AOT is not an MVP requirement. It reduces startup and memory, but its dynamic-loading constraints complicate reflection-based tool discovery and future plugins. First ship a trimmed/self-contained build; evaluate AOT only after the dependency graph is stable ([Native AOT limitations](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/)).

### Why not Python as the core

Python has excellent symbolic and MIR libraries: Mido is a capable MIT MIDI package, pretty_midi offers intuitive manipulation and FluidSynth integration, librosa is a broad ISC audio-analysis package, and music21 is powerful for notation and theory ([Mido](https://github.com/mido/mido), [pretty_midi](https://github.com/craffel/pretty-midi), [librosa](https://github.com/librosa/librosa)). The official Python MCP SDK is Tier 1 and FastMCP makes servers very quick to build ([MCP Python SDK](https://github.com/modelcontextprotocol/python-sdk)).

Python would make a prototype marginally faster, but packaging native audio dependencies consistently across three operating systems is harder, dynamic model failures appear later, and a low-allocation streaming mixer is less natural. Spotify Pedalboard is unusually capable and can host VST3 instruments and effects on Windows, macOS, and Linux, but it is GPLv3 because it incorporates JUCE and other GPL components, which would dictate the distribution license of an integrated product ([Pedalboard](https://github.com/spotify/pedalboard)). Python remains a good optional analysis or research sidecar, not the architectural center.

### Where C++ belongs

C++ is justified only for a later plugin worker or if measurements prove the managed mixer insufficient. Direct VST3 and CLAP hosting APIs are C/C++, and crash/process isolation is desirable anyway. Moving the whole project to C++ would slow schema, MCP, CLI, migration, and test development without improving the MVP’s SoundFont output.

## 5. Existing projects and libraries evaluated

### Renderers, engines, and DAW foundations

- **FluidSynth.** Active LGPL cross-platform SF2/SF3 synthesizer, real-time and offline MIDI rendering, controllable through CLI or C API. Best MVP foundation.
- **MeltySynth.** MIT, pure C#, no dependencies beyond .NET Standard 2.1, suitable for real-time and offline SoundFont synthesis, and exposes PCM directly. It is an excellent fallback/reference backend, but FluidSynth has a larger history, broader tooling, SF3 support, and more operational maturity ([MeltySynth](https://github.com/sinshu/MeltySynth)).
- **TinySoundFont.** Small permissive C SoundFont renderer. Valuable for embedded experiments, but less feature-complete and observable than FluidSynth.
- **sfizz.** High-quality BSD-2-Clause SFZ library with C/C++ bindings, but its repository was archived on 2026-06-21. That maintenance event makes it unsuitable as the main future-quality promise despite strong technical fit ([sfizz](https://github.com/sfztools/sfizz)).
- **Csound.** Very capable LGPL sound and music computing system with library and command-line frontends. It is a credible future native-synthesis backend, but its orchestra/score model would become a second composition language and asset ecosystem. The current repository describes Csound 7 as beta and Csound 6 as end-of-life ([Csound](https://github.com/csound/csound)).
- **SuperCollider.** Powerful synthesis server and OSC architecture, particularly for algorithmic and experimental synthesis. It adds a language/runtime, GPL obligations, server lifecycle, and a synthesis vocabulary that is too open-ended for a small deterministic MVP.
- **Tracktion Engine.** A C++20 high-level sequencing engine with tempo/key/time-signature curves, MIDI, audio, automation, plugin hosting, and customizable rendering across desktop and mobile. It is the strongest “build a DAW” foundation evaluated, but it and JUCE each require separate GPL/commercial licensing and bring a much larger C++ application model ([Tracktion Engine](https://github.com/Tracktion/tracktion_engine), [features](https://www.tracktion.com/develop/tracktion-engine)).
- **JUCE.** Industry-standard cross-platform audio and plugin framework, not a high-level song engine. Its AGPL/commercial dual license and C++ scope are disproportionate for the initial product ([JUCE](https://juce.com/), [licensing](https://juce.com/get-juce/)).
- **Carla.** GPLv2+ host for LV2, VST2, VST3, AU, SF2/3, and SFZ with OSC control. Useful as a manual interoperability test or optional external bridge, but its GUI/JACK heritage and GPL distribution model make it a weak core dependency ([Carla](https://github.com/falkTX/Carla)).
- **Ardour.** Full GPLv2 DAW with a headless demonstration target and excellent routing/rendering. Embedding it would turn this into an Ardour integration and inherit a very large session model rather than preserve a small independent compiler ([Ardour development](https://ardour.org/development), [headless source documentation](https://git.ardour.org/ardour/ardour/src/branch/master/doc/mainpage.md)).
- **MuseScore Studio.** Strong notation, MusicXML/MIDI interchange, integrated sequencing, SoundFonts, and command-line exports. It is a valuable optional notation export/engraving adapter, but a score-centric GPL application is not a production mixer or agent-native project core ([MuseScore repository](https://github.com/musescore/MuseScore), [export formats](https://handbook.musescore.org/en_gb/file-management/file-export)).
- **miniaudio.** Excellent permissive single-file C library for cross-platform playback/capture, decoding, mixing, and basic effects. It is a good candidate for future local playback, but offline rendering does not need an audio device and a C# binding would add a native boundary ([miniaudio](https://github.com/mackron/miniaudio)).

### MIDI, formats, codecs, and analysis

- **DryWetMIDI:** recommended MIDI compiler/import/export library; MIT.
- **FFmpeg:** recommended optional executable for FLAC/MP3, arbitrary clip decoding, EBU R128 loudness, statistics, and silence detection. Default FFmpeg is LGPL 2.1+, but optional GPL components can make the whole build GPL; distribution must pin and audit its configure flags ([filters](https://www.ffmpeg.org/ffmpeg-filters.html), [legal guidance](https://ffmpeg.org/legal.html)).
- **NWaves:** MIT .NET DSP library with FFT/STFT, spectral features, biquads, dynamics, resampling, and effects. Recommended as an implementation aid for analysis and selected processors, with golden tests around every adopted algorithm ([NWaves](https://github.com/ar1st0crat/NWaves)).
- **Essentia:** extremely broad, cross-platform MIR library including tempo, key, tonal, and EBU R128 descriptors. Strong optional research analyzer; AGPLv3/commercial licensing and version-dependent descriptors make it inappropriate for the permissive MVP core ([Essentia](https://github.com/MTG/essentia), [algorithm overview](https://essentia.upf.edu/)).
- **aubio:** useful onset, pitch, and beat tools, but GPLv3 and estimates are explicitly fallible. Not needed for the first analysis layer ([aubio](https://github.com/aubio/aubio)).
- **librosa:** broad ISC Python analysis toolkit. A reasonable optional sidecar when more MIR features are needed.

### Exchange and notation formats

- **Standard MIDI File:** essential import/export and renderer bridge; not a project format. It represents sequences, tempo, time signatures, and tracks but not modern mixer graphs, samples, sections, semantic harmony, or stable plugin state ([MIDI Association SMF](https://midi.org/standard-midi-files)).
- **MusicXML 4.0 / MEI 5:** strong score and notation interchange; poor fit for production routing, samples, pattern clips, buses, and plugin state ([MusicXML 4.0](https://www.w3.org/2021/06/musicxml40/), [MEI guidelines](https://music-encoding.org/guidelines/)).
- **DAWproject 1.0:** the strongest future DAW interchange target. It covers notes, audio, automation, plugin state, scenes, and generic devices and is supported by several DAWs. Its own goals explicitly say it is not intended to be a DAW’s native format; ZIP/XML plus opaque plugin state is less agent/Git friendly than the proposed JSON source format ([DAWproject](https://github.com/bitwig/dawproject)).

## 6. Comparison of the strongest renderer/library candidates

| Candidate | Headless/offline | Sound path | Cross-platform | Maintenance signal as of 2026-08 | License | Strengths | Material limitations | Decision |
|---|---|---|---|---|---|---|---|---|
| FluidSynth | Excellent | SF2/SF3 + MIDI | Windows, macOS, Linux and more | Active; 2.5.x releases in 2026 | LGPL | Mature, small, CLI and API, fast render, predictable instrument catalog | Sound quality is asset-limited; not a general mixer/plugin host | **MVP primary** |
| MeltySynth | Excellent | SF2 + MIDI to PCM | Any .NET Standard 2.1 runtime | Active repository; smaller project | MIT | Pure managed, extremely easy deployment, direct PCM | Smaller compatibility surface, SF2-focused, not thread-safe internally | Secondary/reference backend |
| Csound | Excellent | Programmable synthesis/sampling/DSP | Broad | Csound 7 beta; 6 EOL | LGPL | Nearly unlimited synthesis and effects | Requires instrument programming; second domain language; steeper authoring model | Later specialist backend |
| sfizz | Good | SFZ sample instruments | Windows, macOS, Linux | Repository archived June 2026 | BSD-2-Clause | Expressive sampling, permissive, library API | New maintenance risk; SFZ ecosystem and opcode variance | Do not baseline; reassess forks |
| Tracktion Engine | Excellent | Full DAW engine + plugins | Desktop/mobile/RPi | Active | GPL/commercial, plus JUCE | Most complete sequencer/render graph | C++20, large scope, dual licenses, engine-owned project model | Alternative if product becomes a DAW |
| JUCE | Good after host work | Native DSP and plugin hosting | Broad | Active | AGPL/commercial | Industry-standard plugin and audio abstractions | Not a song engine; substantial host implementation and licensing | Plugin-worker option only |
| Carla | Mixed for automation | Plugin host + sound banks | Windows, macOS, Linux | Active repository | GPLv2+ | Broad plugin-format compatibility, OSC | Complex runtime, GUI/JACK assumptions, not a project compiler | External interoperability only |
| MuseScore | Good conversion CLI | Score playback + SF2/SF3/SFZ | Windows, macOS, Linux | Active | GPLv3 | Excellent notation and score exchange | Score-centric, heavy, limited modern production graph | Optional notation adapter |
| Spotify Pedalboard | Excellent in Python | Built-in DSP + VST3/AU | Windows, macOS, Linux | Active | GPLv3 | Easiest credible Python plugin/effect path | GPL core, Python/C++ packaging, not an arranger | Prototype/plugin experiment only |

No candidate supplies all four of: permissive small core, rich song model, high-quality instruments, and robust cross-platform plugin hosting. The correct response is an adapter boundary, not selecting a full DAW merely to avoid writing a modest compiler and mixer.

## 7. Recommended rendering stack

### MVP stack

1. **Project compiler in C#.** Converts project data to an immutable, sample-addressable render plan.
2. **DryWetMIDI.** Produces per-track SMF streams/files for the SoundFont backend and complete SMF exports.
3. **FluidSynth executable.** Runs with network disabled, explicit SoundFont, explicit sample rate, fixed gain/polyphony/effect settings, and a generated MIDI file. Start as a subprocess rather than P/Invoke: it isolates malformed assets, simplifies upgrades, and makes the exact invoked binary hash visible in the render manifest.
4. **Native sample renderer.** Reads canonical WAV assets, supports one-shots and unwarped audio clips, resamples deterministically when necessary, and produces float stereo blocks.
5. **C# block mixer.** Fixed-size planar `float32` blocks; insert chain; equal-power pan; volume automation; sends; buses; master; explicit tail rendering.
6. **Built-in processors.** Gain, biquad EQ/filter, delay, compressor, peak limiter, and a small deterministic room reverb. Every processor is versioned in the render profile.
7. **Native WAV writer.** Writes 32-bit float working files and 24-bit PCM delivery WAV with seeded TPDF dither.
8. **Optional FFmpeg executable.** Encodes FLAC/MP3, decodes non-WAV imports into the canonical asset cache, and runs EBU R128 analysis.

### Why subprocess first

Using FluidSynth and FFmpeg through argument arrays rather than shell strings gives four advantages: faults are isolated, native binaries can be pinned and replaced independently, licenses are easier to inventory, and the security boundary is obvious. Process startup is negligible compared with offline song rendering. P/Invoke can be added later only if profiling proves startup or intermediate-file I/O material.

### Rendering profiles and reproducibility

“Deterministic” needs two documented levels:

- **Strict reproducibility:** same project composition hash, render profile, asset hashes, executable hashes, OS/architecture build, sample rate, block size, and seed should produce byte-identical canonical WAV. CI tests this on each supported target.
- **Portable reproducibility:** a different approved backend or platform should preserve musical events and routing but may not produce byte-identical PCM.

Arbitrary plugins are never advertised as strict. A plugin may use random voices, wall-clock state, CPU-specific math, external presets, licensing services, or version-specific behavior.

Each render writes `RenderManifest.json` with:

- project and composition hashes;
- schema/compiler/mixer versions;
- resolved backend, plugin, SoundFont, sample, and impulse-response hashes;
- sample rate, channel layout, block size, bit depth, dither seed, and tail policy;
- executable paths reduced to logical IDs plus hashes, versions, OS, and architecture;
- an exact project snapshot hash plus per-track renderer implementation, cache key, cache hit/miss, and cached-audio hashes;
- warnings and unsupported-feature fallbacks;
- output file hashes.

## 8. Proposed project/song data model

### Format decision

Use strict UTF-8 JSON with PascalCase properties and JSON Schema 2020-12. Reject comments, duplicate keys, non-finite numbers, unknown required semantic versions, and unrecognized properties in stable objects. Preserve an `Extensions` object for namespaced experimentation. JSON Schema 2020-12 is a mature validation target, and RFC 8785 defines a canonical JSON representation suitable for stable hashing ([JSON Schema 2020-12](https://json-schema.org/draft/2020-12), [RFC 8785](https://datatracker.ietf.org/doc/html/rfc8785)).

| Format | Agent editing | Git diffs | Validation | Expressiveness for production | Interchange | Decision |
|---|---:|---:|---:|---:|---:|---|
| Strict JSON | Strong | Strong with formatter | Excellent | Custom schema can cover all needs | Universal parsers | **Canonical** |
| YAML 1.2 | Pleasant but parser-sensitive | Strong | Good, less uniform | Custom schema possible | Broad | Reject as canonical; anchors, implicit forms, and duplicate-key behavior add ambiguity ([YAML 1.2.2](https://yaml.org/spec/1.2.2/)) |
| Custom music DSL | Very compact for notes | Excellent | Requires custom parser/tooling | Potentially excellent | Poor | Later optional authoring/import syntax only |
| MIDI/UMP file | Weak binary editing | Poor | Standardized | Insufficient project semantics | Excellent for performance data | Import/export and renderer bridge |
| MusicXML/MEI | Verbose | Mediocre | Excellent | Excellent notation, weak production graph | Excellent notation interchange | Optional score import/export |
| DAWproject | XML inside ZIP | Poor | XSD | Strong DAW concepts | Growing DAW support | Future interchange export/import |
| SQLite/binary | Poor | Poor | Application-only | Strong | Low | Cache/index only, never source of truth |

### Directory form

Small projects may begin as one `Project.json`. The canonical scalable layout is:

```text
MySong/
  Project.json
  Patterns/
    Keys.Verse.json
    Drums.Main.json
  Profiles/
    Preview.SoundFont.json
    Final.Plugin.json
  Assets/
    AssetManifest.json
    Audio/
    Midi/
    PluginState/
  Notes.md
  Renders/                 # ignored or selectively committed
  .music/
    RenderLock.json        # exact local resolution, normally committed if portable
    Cache/                 # ignored
```

Splitting is optional and uses explicit `$Include` references resolved only inside the project root. The loader expands includes before schema validation and detects cycles. No remote URL includes are allowed.

### Time model

- `PulsesPerQuarter` defaults to 960 and is fixed for a project schema major version.
- Global musical positions use `{ "Bar": 1, "Beat": 1, "Tick": 0 }`, all one-based except `Tick`.
- Pattern-local offsets and durations use exact rational quarter notes encoded as strings: `"0"`, `"1/2"`, `"3/2"`, `"4"`.
- Audio-source offsets use integer samples in the source sample rate, never imprecise seconds.
- The compiler converts musical time through the meter/tempo maps to integer output samples with a documented midpoint-rounding rule.
- Tempo steps are MVP. Linear/exponential tempo ramps are schema-reserved until their integration and automation semantics have golden tests.

### Core entities

| Entity | Purpose and important fields |
|---|---|
| `Project` | Schema version, project ID, metadata, time base, maps, palette, patterns, tracks, buses, arrangement, analysis targets |
| `Metadata` | Title, artist, authors, tags, copyright, notes, created-with; timestamps excluded from composition hash |
| `TempoMap` | Position, BPM, curve type; ordered and non-overlapping |
| `MeterMap` | Position, numerator, denominator; changes only at legal bar boundaries in MVP |
| `KeyMap` | Position, tonic, mode/scale; advisory metadata, not an automatic pitch constraint |
| `PaletteEntry` | Renderer-neutral role, family, tags, register, polyphony intent, normalized controls |
| `RenderBinding` | Maps a palette entry to SoundFont/sample/synth/plugin backend and backend-specific parameters |
| `Track` | Stable ID, display name, kind, instrument reference, clips, mixer channel, metadata |
| `Pattern` | Stable ID, exact length, notes, drum hits, control events, chord labels; local musical time |
| `Clip` | Pattern/audio reference, placement, repetitions, transpose, gain, fades, deterministic variation seed |
| `NoteEvent` | Pitch name or MIDI note, optional cents, offset, duration, velocity, release velocity, articulation, voice, expression |
| `ChordEvent` | Symbol/root/quality/bass plus optional explicit pitches/voicing; primarily harmonic intent and inspection data |
| `DrumHit` | Semantic sound such as `Kick` or `ClosedHat`, position, velocity, articulation; binding maps it to a MIDI note/sample |
| `AutomationLane` | Stable target path, typed points, interpolation, range; sample-accurate after compilation |
| `Effect` | Stable effect ID and typed parameters; built-in or logical plugin reference |
| `Bus` | Mixer node with insert chain, sends, output; graph must be acyclic |
| `Arrangement` | Sections, markers, transition annotations, and the declared song range; audible placement remains explicit in track clips |
| `Section` | Named annotated range such as verse/chorus; arrangement remains ordinary clips on tracks |
| `Marker` | Named point or range for navigation, cues, lyrics, or production notes |
| `Transition` | Semantic relationship between sections with an exact location and references to the explicit clips/events that realize it |
| `Asset` | Logical ID, project-relative path, SHA-256, media metadata, source, license, attribution, allowed-use flags |

### Important semantic rules

- IDs are stable and unique; display names are not references.
- Arrays with audible order—effects, automation points, arrangement clips—remain ordered. Sets are formatted in a stable ID order.
- A chord label does not create hidden audio. `MusicWrite` may materialize a voicing into explicit notes and record `GeneratedFrom`; re-rendering does not rerun creative logic.
- A transition annotation likewise creates no hidden audio. Any fill, riser, pickup, automation, or tempo change that realizes it remains explicit and independently editable.
- Probabilistic patterns must be materialized or carry an explicit algorithm version and seed. No ambient randomness is permitted.
- Articulations are semantic (`Staccato`, `Legato`, `Accent`) and map to MIDI length/CC/key switches in a render binding. Unsupported articulations create warnings, not silent guesses.
- Normalized controls (`Brightness`, `Attack`, `Release`, `Drive`) are optional intent. A binding states whether and how it supports each one.
- Mixer levels are dB, pan is `-1..1`, and parameter units are explicit. Raw normalized plugin values are stored only inside a plugin binding.
- The project contains no absolute paths. The local render lock resolves approved asset and executable locations.

## 9. Example song/project file

This compact example is a valid conceptual single-file form. The production schema would define every object and range more strictly.

```json
{
  "$Schema": "https://musicmcp.local/schema/project-0.1.json",
  "SchemaVersion": "0.1.0",
  "ProjectId": "prj_night_train",
  "Metadata": {
    "Title": "Night Train Sketch",
    "Artist": "Local Composer",
    "Tags": ["downtempo", "jazz-hop"],
    "Notes": "Eight-bar deterministic render fixture."
  },
  "TimeBase": {
    "PulsesPerQuarter": 960
  },
  "TempoMap": [
    { "At": { "Bar": 1, "Beat": 1, "Tick": 0 }, "Bpm": 88, "Curve": "Step" },
    { "At": { "Bar": 5, "Beat": 1, "Tick": 0 }, "Bpm": 92, "Curve": "Step" }
  ],
  "MeterMap": [
    { "At": { "Bar": 1, "Beat": 1, "Tick": 0 }, "Numerator": 4, "Denominator": 4 }
  ],
  "KeyMap": [
    { "At": { "Bar": 1, "Beat": 1, "Tick": 0 }, "Tonic": "D", "Scale": "Dorian" }
  ],
  "Palette": [
    {
      "Id": "Palette.WarmKeys",
      "Family": "Keyboard",
      "Role": "Harmony",
      "Tags": ["warm", "electric-piano"],
      "Controls": { "Brightness": 0.42, "Release": 0.55 }
    },
    {
      "Id": "Palette.AcousticBass",
      "Family": "Bass",
      "Role": "Bass",
      "Tags": ["round", "acoustic"]
    },
    {
      "Id": "Palette.Kit",
      "Family": "Drums",
      "Role": "Rhythm",
      "Tags": ["dry", "compact"]
    }
  ],
  "Patterns": [
    {
      "Id": "Pattern.Keys.Main",
      "LengthQ": "16",
      "ChordEvents": [
        { "OffsetQ": "0", "DurationQ": "4", "Symbol": "Dm9" },
        { "OffsetQ": "4", "DurationQ": "4", "Symbol": "G13" },
        { "OffsetQ": "8", "DurationQ": "4", "Symbol": "Cmaj9" },
        { "OffsetQ": "12", "DurationQ": "4", "Symbol": "Am7" }
      ],
      "NoteEvents": [
        { "Id": "N1", "Pitch": "D3", "OffsetQ": "0", "DurationQ": "15/4", "Velocity": 76 },
        { "Id": "N2", "Pitch": "F3", "OffsetQ": "0", "DurationQ": "15/4", "Velocity": 68 },
        { "Id": "N3", "Pitch": "A3", "OffsetQ": "0", "DurationQ": "15/4", "Velocity": 72 },
        { "Id": "N4", "Pitch": "C4", "OffsetQ": "0", "DurationQ": "15/4", "Velocity": 64 },
        { "Id": "N5", "Pitch": "G2", "OffsetQ": "4", "DurationQ": "15/4", "Velocity": 74 },
        { "Id": "N6", "Pitch": "F3", "OffsetQ": "4", "DurationQ": "15/4", "Velocity": 66 },
        { "Id": "N7", "Pitch": "B3", "OffsetQ": "4", "DurationQ": "15/4", "Velocity": 70 },
        { "Id": "N8", "Pitch": "E4", "OffsetQ": "4", "DurationQ": "15/4", "Velocity": 62 }
      ]
    },
    {
      "Id": "Pattern.Bass.Main",
      "LengthQ": "8",
      "NoteEvents": [
        { "Id": "B1", "Pitch": "D2", "OffsetQ": "0", "DurationQ": "3/2", "Velocity": 84 },
        { "Id": "B2", "Pitch": "A2", "OffsetQ": "2", "DurationQ": "1", "Velocity": 72 },
        { "Id": "B3", "Pitch": "G1", "OffsetQ": "4", "DurationQ": "3/2", "Velocity": 82 },
        { "Id": "B4", "Pitch": "B1", "OffsetQ": "6", "DurationQ": "1", "Velocity": 75 }
      ]
    },
    {
      "Id": "Pattern.Drums.Main",
      "LengthQ": "4",
      "DrumHits": [
        { "Sound": "Kick", "OffsetQ": "0", "Velocity": 104 },
        { "Sound": "ClosedHat", "OffsetQ": "0", "Velocity": 66 },
        { "Sound": "ClosedHat", "OffsetQ": "1/2", "Velocity": 54 },
        { "Sound": "Snare", "OffsetQ": "1", "Velocity": 96 },
        { "Sound": "ClosedHat", "OffsetQ": "1", "Velocity": 64 },
        { "Sound": "ClosedHat", "OffsetQ": "3/2", "Velocity": 52 },
        { "Sound": "Kick", "OffsetQ": "2", "Velocity": 92 },
        { "Sound": "ClosedHat", "OffsetQ": "2", "Velocity": 68 },
        { "Sound": "Snare", "OffsetQ": "3", "Velocity": 98 },
        { "Sound": "ClosedHat", "OffsetQ": "3", "Velocity": 62 }
      ]
    }
  ],
  "Tracks": [
    {
      "Id": "Track.Keys",
      "Name": "Warm Keys",
      "Kind": "Instrument",
      "InstrumentRef": "Palette.WarmKeys",
      "Clips": [
        { "Id": "Clip.Keys.1", "PatternRef": "Pattern.Keys.Main", "At": { "Bar": 1, "Beat": 1, "Tick": 0 }, "Repetitions": 2 }
      ],
      "Mixer": {
        "VolumeDb": -5.0,
        "Pan": -0.12,
        "Inserts": [
          { "Id": "Fx.Keys.Eq", "Type": "Builtin.Eq3", "Parameters": { "LowDb": -1.5, "MidDb": 0.5, "HighDb": -1.0 } }
        ],
        "Sends": [
          { "BusRef": "Bus.Room", "LevelDb": -15.0, "Position": "PostFader" }
        ],
        "OutputBusRef": "Bus.Master"
      }
    },
    {
      "Id": "Track.Bass",
      "Name": "Acoustic Bass",
      "Kind": "Instrument",
      "InstrumentRef": "Palette.AcousticBass",
      "Clips": [
        { "Id": "Clip.Bass.1", "PatternRef": "Pattern.Bass.Main", "At": { "Bar": 1, "Beat": 1, "Tick": 0 }, "Repetitions": 4 }
      ],
      "Mixer": {
        "VolumeDb": -6.5,
        "Pan": 0.0,
        "Inserts": [
          { "Id": "Fx.Bass.Comp", "Type": "Builtin.Compressor", "Parameters": { "ThresholdDb": -20, "Ratio": 3.0, "AttackMs": 20, "ReleaseMs": 140 } }
        ],
        "OutputBusRef": "Bus.Master"
      }
    },
    {
      "Id": "Track.Drums",
      "Name": "Dry Kit",
      "Kind": "Drums",
      "InstrumentRef": "Palette.Kit",
      "Clips": [
        { "Id": "Clip.Drums.1", "PatternRef": "Pattern.Drums.Main", "At": { "Bar": 1, "Beat": 1, "Tick": 0 }, "Repetitions": 8 }
      ],
      "Mixer": {
        "VolumeDb": -4.0,
        "Pan": 0.0,
        "Sends": [
          { "BusRef": "Bus.Room", "LevelDb": -18.0, "Position": "PostFader" }
        ],
        "OutputBusRef": "Bus.Master"
      }
    }
  ],
  "Buses": [
    {
      "Id": "Bus.Room",
      "Name": "Room",
      "Mixer": {
        "VolumeDb": -8.0,
        "Inserts": [
          { "Id": "Fx.Room.Reverb", "Type": "Builtin.RoomReverb", "Parameters": { "Size": 0.32, "Damping": 0.58, "Wet": 1.0 } }
        ],
        "OutputBusRef": "Bus.Master"
      }
    },
    {
      "Id": "Bus.Master",
      "Name": "Master",
      "Mixer": {
        "VolumeDb": 0.0,
        "Inserts": [
          { "Id": "Fx.Master.Limiter", "Type": "Builtin.PeakLimiter", "Parameters": { "CeilingDb": -1.0, "ReleaseMs": 80 } }
        ]
      }
    }
  ],
  "Automation": [
    {
      "Id": "Auto.Keys.Volume",
      "Target": "Track.Keys/Mixer/VolumeDb",
      "Interpolation": "Linear",
      "Points": [
        { "At": { "Bar": 1, "Beat": 1, "Tick": 0 }, "Value": -9.0 },
        { "At": { "Bar": 2, "Beat": 1, "Tick": 0 }, "Value": -5.0 }
      ]
    }
  ],
  "Arrangement": {
    "Sections": [
      { "Id": "Section.Intro", "Name": "Intro", "At": { "Bar": 1, "Beat": 1, "Tick": 0 }, "LengthBars": 4 },
      { "Id": "Section.Theme", "Name": "Theme", "At": { "Bar": 5, "Beat": 1, "Tick": 0 }, "LengthBars": 4 }
    ],
    "Markers": [
      { "Id": "Marker.ThemeEntry", "Name": "Theme entry", "At": { "Bar": 5, "Beat": 1, "Tick": 0 } }
    ],
    "Transitions": [
      {
        "Id": "Transition.IntroToTheme",
        "FromSectionRef": "Section.Intro",
        "ToSectionRef": "Section.Theme",
        "At": { "Bar": 5, "Beat": 1, "Tick": 0 },
        "Kind": "EnergyLift",
        "RealizedBy": ["Clip.Keys.1", "Clip.Bass.1", "Clip.Drums.1"]
      }
    ]
  },
  "RenderProfiles": [
    {
      "Id": "Profile.Preview",
      "SampleRate": 48000,
      "BlockSize": 512,
      "BitDepth": 24,
      "Seed": 41872,
      "Bindings": [
        { "PaletteRef": "Palette.WarmKeys", "Backend": "FluidSynth", "AssetRef": "Asset.GeneralUserGs", "Bank": 0, "Program": 4 },
        { "PaletteRef": "Palette.AcousticBass", "Backend": "FluidSynth", "AssetRef": "Asset.GeneralUserGs", "Bank": 0, "Program": 32 },
        { "PaletteRef": "Palette.Kit", "Backend": "FluidSynth", "AssetRef": "Asset.GeneralUserGs", "Bank": 128, "Program": 0,
          "DrumMap": { "Kick": 36, "Snare": 38, "ClosedHat": 42 } }
      ]
    }
  ],
  "Assets": [
    {
      "Id": "Asset.GeneralUserGs",
      "Kind": "SoundFont",
      "Path": "Assets/SoundFonts/GeneralUser_GS.sf2",
      "Sha256": "REQUIRED_AT_IMPORT",
      "License": "GeneralUser-GS-2.0",
      "Source": "https://github.com/mrbumpy409/GeneralUser-GS"
    }
  ]
}
```

## 10. MCP architecture

The MCP server is an adapter over application services, not the owner of an in-memory song. Local stdio is the default. Streamable HTTP is optional for a future embedded application and requires authentication, authorization, rate limits, and per-user project roots.

### Design rules

- **No hidden open/save state.** `ProjectPath` or `ProjectId` is explicit on every call. MCP 2026-07-28 has a stateless core, so connection-local “currently open project” state is actively counterproductive.
- **Files remain first-class.** Codex may directly edit JSON and call `ProjectValidate`. MCP is for atomic domain mutations, catalog resolution, transformations, rendering, and analysis.
- **Batch writes.** `ProjectApply` accepts many operations and commits them atomically. `MusicWrite` writes whole passages/patterns, never one note per invocation.
- **Optimistic concurrency.** Every mutating call accepts `ExpectedRevision`, a canonical project hash. Mismatch returns the current revision and a concise conflict summary.
- **Dry runs.** Every mutating tool supports `DryRun`; it returns semantic changes, validation diagnostics, and the predicted new revision.
- **Structured results.** Inputs and outputs use JSON Schema 2020-12. Tool execution errors contain repairable JSON-pointer diagnostics. The current MCP spec requires schema-conforming `structuredContent` when an output schema is declared and recommends deterministic tool-list order ([MCP tool output and ordering](https://modelcontextprotocol.io/specification/2026-07-28/server/tools)).
- **Bounded inspection.** `ProjectInspect` offers summary, timeline, track, pattern, harmony, mixer, and diagnostic views with range and pagination. It does not dump a 50,000-note project into model context.
- **Explicit long work.** `RenderStart` returns a visible job handle. `RenderGet` and `RenderCancel` work with all clients. When negotiated, the same service may additionally expose the MCP Tasks extension.
- **Stable catalogs.** Catalog entries use logical IDs and capabilities. Paths and plugin scans never appear in normal tool descriptions.
- **Action semantics in descriptions.** Every tool says whether it reads, writes, creates outputs, or can replace content. Client annotations are helpful but never treated as an authorization boundary.

### Resources

Useful MCP resources complement tools:

- `music://schema/project/0.1` — project schema and semantic rules;
- `music://project/{ProjectId}/summary` — cacheable project summary;
- `music://project/{ProjectId}/diagnostics` — latest validation result;
- `music://catalog/instruments/{CatalogRevision}` — catalog snapshot;
- `music://render/{JobId}/manifest` — render provenance;
- `music://render/{JobId}/analysis` — structured analysis.

Resources should be deterministic and cacheable. The server writes diagnostic logs to stderr under stdio because MCP 2026-07-28 deprecates the old protocol logging feature in favor of stderr/OpenTelemetry ([current release notes](https://blog.modelcontextprotocol.io/posts/2026-07-28/)).

## 11. Proposed MCP tool definitions

The initial surface is 14 tools. Names are PascalCase and case-sensitive.

| Tool | Core input | Structured output | Behavior |
|---|---|---|---|
| `ProjectCreate` | `ParentPath`, `ProjectName`, optional `Template`, metadata, tempo/meter | path, project ID, revision, created files | Creates a project only inside configured roots; fails if target exists |
| `ProjectInspect` | `ProjectPath`, `View`, optional IDs/range/page size | compact typed view, revision, warnings, continuation | Read-only, bounded, agent-oriented inspection |
| `ProjectValidate` | `ProjectPath`, `Level` (`Schema`, `Semantic`, `RenderReady`), optional profile | errors/warnings with codes, JSON pointers, suggestions | Read-only; does not silently repair |
| `ProjectApply` | `ProjectPath`, `ExpectedRevision`, `Operations[]`, `DryRun` | applied operation results, diff summary, new revision, diagnostics | Atomic general project mutation |
| `MusicWrite` | target track/pattern, replace mode/range, notes/chords/drum grid/control events, options | created IDs, materialized events, warnings, revision | Bulk musical authoring; chord voicing/humanization require explicit rules and seed |
| `MusicTransform` | selection plus transforms such as transpose, quantize, scale velocity, repeat, invert, thin, humanize | before/after summary, affected IDs, revision | Deterministic batch transformation |
| `CatalogSearch` | domain, query/tags/capabilities/license filter, page | logical items, compatibility, attribution/license summary | Read-only; domains are instruments, effects, samples, SoundFonts, renderers |
| `AssetImport` | project, source local path, declared license/source, copy mode | logical asset ID, hash, media metadata, warnings, revision | Copies into project; no URL download in MVP |
| `MidiImport` | project, project-local MIDI asset, mapping policy, quantization policy | proposed/applied tracks, tempo/meter changes, loss report, revision | Dry-run by default because import can be large |
| `MidiExport` | project, selection, output relative path, MIDI policy | file resource link, hash, loss report | Creates an SMF and explains unrepresentable project data |
| `RenderStart` | project, expected revision, profile, range, outputs, overwrite policy | job ID, frozen project/profile hashes, state | Quickly snapshots and queues a render |
| `RenderGet` | job ID, optional wait milliseconds | state, progress, resource links, manifest, diagnostics | Read-only; bounded wait; returns analysis if requested |
| `RenderCancel` | job ID | state and cleanup result | Cancels owned job; partial files stay in job temp directory and are not published |
| `AudioAnalyze` | project-local audio/render resource, profile, optional section map | metrics, estimates with confidence, warnings, analyzer manifest | Read-only objective analysis |

### Representative `ProjectApply` input schema

```json
{
  "$schema": "https://json-schema.org/draft/2020-12/schema",
  "type": "object",
  "additionalProperties": false,
  "required": ["ProjectPath", "ExpectedRevision", "Operations"],
  "properties": {
    "ProjectPath": { "type": "string", "minLength": 1 },
    "ExpectedRevision": { "type": "string", "pattern": "^[a-f0-9]{64}$" },
    "DryRun": { "type": "boolean", "default": false },
    "Operations": {
      "type": "array",
      "minItems": 1,
      "maxItems": 256,
      "items": {
        "oneOf": [
          { "$ref": "#/$defs/AddTrack" },
          { "$ref": "#/$defs/RemoveEntity" },
          { "$ref": "#/$defs/SetTempo" },
          { "$ref": "#/$defs/UpsertPattern" },
          { "$ref": "#/$defs/PlaceClip" },
          { "$ref": "#/$defs/SetMixer" },
          { "$ref": "#/$defs/UpsertEffect" },
          { "$ref": "#/$defs/SetAutomation" },
          { "$ref": "#/$defs/UpsertSection" }
        ]
      }
    }
  }
}
```

Each operation includes `OperationId` for result correlation and `Type` as a discriminator. The actual published schema contains local `$defs`; it never resolves external `$ref` URLs at runtime.

### Representative `MusicWrite` shape

```json
{
  "ProjectPath": "Songs/NightTrain",
  "ExpectedRevision": "<sha256>",
  "Target": { "TrackId": "Track.Drums", "PatternId": "Pattern.Drums.Chorus" },
  "Mode": "ReplaceRange",
  "Range": { "OffsetQ": "0", "DurationQ": "8" },
  "Content": {
    "Type": "DrumGrid",
    "StepsPerQuarter": 4,
    "Rows": {
      "Kick":      "x---x-----x-x---x---x-----x-x---",
      "Snare":     "----x-------x-------x-------x---",
      "ClosedHat": "x-x-x-x-x-x-x-x-x-x-x-x-x-x-x-x-"
    },
    "Velocities": { "Kick": [110, 92, 78, 96, 108, 90, 76, 98] }
  },
  "Options": {
    "Quantize": "1/16",
    "Humanize": { "TimingTicks": 7, "Velocity": 5, "Seed": 90210 }
  }
}
```

### Tool-result conventions

All successful writes return `PreviousRevision`, `NewRevision`, `ChangedEntityIds`, `Summary`, and `Diagnostics`. Validation failures are tool execution errors, not protocol errors, so the agent receives actionable codes such as:

```json
{
  "Code": "MUSIC_TIME_OUT_OF_RANGE",
  "Severity": "Error",
  "Pointer": "/Patterns/2/NoteEvents/14/DurationQ",
  "Message": "The note ends 1/2 quarter-note after Pattern.Drums.Main.",
  "SuggestedFix": "Shorten DurationQ or increase the pattern LengthQ."
}
```

## 12. Example MCP interactions

### Create and write a passage

```text
Agent → ProjectCreate
  ParentPath: "Songs"
  ProjectName: "NightTrain"
  Template: "Empty.SoundFont"
  Tempo: 88
  Meter: "4/4"

Server →
  ProjectPath: "Songs/NightTrain"
  ProjectId: "prj_night_train"
  Revision: "9b7…"

Agent → ProjectApply
  ProjectPath: "Songs/NightTrain"
  ExpectedRevision: "9b7…"
  Operations:
    - AddTrack Track.Keys using Palette.WarmKeys
    - AddTrack Track.Bass using Palette.AcousticBass
    - AddTrack Track.Drums using Palette.Kit
    - UpsertSection Intro at bar 1 for 4 bars
    - UpsertSection Theme at bar 5 for 4 bars

Server →
  NewRevision: "d31…"
  Summary: "Added 3 tracks and 2 sections atomically."

Agent → MusicWrite
  Target: Track.Keys / Pattern.Keys.Main
  Content: 4 chord symbols plus explicit voicing policy
  Options: MaterializeNotes=true, VoiceLeading="Nearest", Range="D3..E5"

Server →
  NewRevision: "82a…"
  Materialized: 16 NoteEvents
  Warning: "G13 omitted its fifth to satisfy MaxVoices=4."
```

The materialized notes are now ordinary source data. A later renderer upgrade cannot unexpectedly choose different voicings.

### Direct edit, validate, render, analyze, revise

```text
Agent edits Patterns/Drums.Main.json directly.

Agent → ProjectValidate(Level="RenderReady", ProfileId="Profile.Preview")
Server → Valid=true, Revision="f44…", Warnings=[]

Agent → RenderStart(
  ExpectedRevision="f44…",
  ProfileId="Profile.Preview",
  Outputs=["MasterWav", "TrackStems"],
  Analyze=true)
Server → JobId="rnd_01K…", FrozenRevision="f44…", State="Queued"

Agent → RenderGet(JobId="rnd_01K…", WaitMilliseconds=30000)
Server → State="Completed", Master="music://render/rnd_01K…/master.wav",
         IntegratedLufs=-18.7, SamplePeakDbfs=-0.9,
         Warning="Theme low-band energy is 4.8 dB above Intro."

Agent → ProjectApply(... SetMixer Track.Bass VolumeDb from -6.5 to -8.0 ...)
Agent → RenderStart(... Range=Section.Theme, Outputs=["PreviewWav"] ...)
```

The low-band observation is measurable. Whether reducing the bass is artistically better remains an agent/user judgment.

## 13. Rendering pipeline

1. **Snapshot.** Resolve the requested revision, profile, lock file, and asset hashes into an immutable job directory. A render never observes files changing underneath it.
2. **Parse and schema validate.** Strict UTF-8, no duplicate keys, bounded depth/size, JSON Schema validation.
3. **Semantic validate.** IDs/references, event ranges, meter legality, tempo ordering, routing cycles, parameter units, assets, backend capabilities, and export constraints.
4. **Compile arrangement.** Expand pattern clips and repetitions, apply transpose and deterministic modifiers, preserve source IDs for diagnostics, and sort events by sample time then event priority then stable ID.
5. **Resolve instruments.** Bind palette entries through the selected render profile and lock file. Capability mismatches are errors or explicit fallbacks according to profile policy.
6. **Resolve time.** Convert exact musical positions through tempo/meter maps into integer samples. MIDI output uses pulses; PCM scheduling uses samples.
7. **Render sources.** Generate per-source MIDI for FluidSynth; render SoundFont tracks; render samples/audio clips; compensate source latency.
8. **Process graph.** Stream fixed blocks through track inserts, pre/post-fader sends, buses, and master. Automation values are evaluated at sample or bounded control intervals according to each parameter contract.
9. **Render tails.** Continue until all sources and declared processor tails are silent or until the profile’s bounded tail limit. Hitting the limit produces a warning.
10. **Tap outputs.** Write canonical master, selected pre/post-fader track stems, and bus stems from the same pass where possible.
11. **Finalize.** Apply final limiter only where the profile requests it; dither only when reducing to integer PCM; encode delivery formats.
12. **Analyze and publish atomically.** Analyze temporary outputs, write manifest/hashes, then rename the completed job into `Renders/`. Failed jobs never replace prior good renders.

### Event ordering at the same sample

The compiler uses a fixed precedence: tempo/meter metadata, all-notes-off, note-off, bank/program/control changes, pitch/expression, note-on, then non-MIDI annotations. Ties within a class use stable entity ID. This removes dependence on input file ordering.

### Mixer processing order

For a track: source → trim → inserts in array order → pre-fader sends → volume/pan automation → post-fader sends → output bus. A bus follows the same rule. Solo/mute is resolved before graph execution. Latency compensation uses declared processor latency; plugins that change latency mid-render are rejected in strict mode.

## 14. Audio analysis and feedback pipeline

Analysis has three clearly labeled tiers.

### Tier 1: deterministic engineering measurements in MVP

- duration and channel/sample format;
- sample peak and peak location;
- inter-sample/true peak when FFmpeg’s EBU R128 path is available;
- integrated, short-term, and momentary LUFS plus loudness range;
- RMS, crest factor, DC offset, clipped-sample count;
- silence spans under configurable threshold/duration;
- per-channel balance, correlation, mid/side energy, and stereo width proxy;
- octave or fixed bands such as sub, bass, low-mid, mid, high-mid, and air;
- spectral centroid, rolloff, and flatness over time;
- onset density estimated from spectral flux;
- all relevant metrics per declared project section and per stem.

FFmpeg documents `ebur128`, `loudnorm`, `astats`, and `silencedetect`; NWaves supplies FFT/STFT, spectral features, filters, dynamics, and time-domain features ([FFmpeg filters](https://www.ffmpeg.org/ffmpeg-filters.html), [NWaves features](https://github.com/ar1st0crat/NWaves)). Parameters and analyzer versions go into `AnalysisManifest.json`.

### Tier 2: symbolic consistency checks in MVP

Because the engine owns the source project, it can report more reliable musical facts without re-detecting them from audio:

- note density, polyphony, range, and velocity distribution by track/section;
- chord-tone/non-chord-tone counts relative to declared harmony;
- drum hit density and syncopation proxies;
- empty sections, overlapping monophonic notes, unreachable automation, and inaudible tracks;
- arrangement repetition and contrast metrics;
- expected versus rendered duration.

These are composition diagnostics, not aesthetic scores.

### Tier 3: optional perceptual/MIR estimates later

- detected tempo/beat confidence;
- detected key/scale confidence;
- broad section-boundary estimates;
- pitch/onset transcription for imported audio;
- learned embeddings or similarity checks.

MIR estimates should be returned as `{ Value, Confidence, Algorithm, Parameters }` and compared against project metadata as a possible inconsistency, never treated as ground truth. A key detector disagreeing with a declared modal key is not proof the composition is wrong.

### What analysis cannot decide

It can identify clipping, large loudness jumps, silence, masking proxies, phase cancellation risk, or a stem dominating a band. It cannot determine whether a melody is memorable, a groove feels good, tension resolves satisfyingly, an unusual spectrum is intentional, or a mix is artistically appropriate. The server should avoid fields such as `QualityScore` or `Professionalism`.

## 15. Instrument and plugin strategy

### Instrument abstraction

Composition references palette intent, not GM program numbers:

```text
Palette.WarmKeys
  Intent: Keyboard / Harmony / warm / soft attack
  Preview binding: FluidSynth + GeneralUser GS + bank 0/program 4
  Final binding: CLAP Surge XT + pinned preset/state
```

The compiler produces a renderer-neutral performance stream of notes, articulations, expression, pitch, and normalized controls. A binding translates that stream into MIDI, key switches, CC, plugin note expressions, or native synth parameters. The binding reports unsupported capabilities before render.

### Phased strategy

- **MVP:** SF2/SF3 through FluidSynth, GM drum maps, and WAV one-shot/sample clips.
- **Next:** curated multi-SoundFont and sample palettes, velocity layers, round robins, and an actively maintained SFZ option if one emerges.
- **Then:** one or two built-in synths for subtractive/wavetable sounds using a versioned parameter model.
- **Later:** isolated CLAP/VST3 worker and user-supplied plugins.

This sequence improves sound quality without making successful rendering depend on whatever plugins happen to be installed.

## 16. Sample and SoundFont strategy

Sound quality comes more from assets and arrangements than from choosing among competent SF2 renderers. The application should therefore treat instrument content as a governed asset catalog.

### Default pack

Use a small, clearly redistributable GM SoundFont for the zero-configuration preview. MuseScore General is available in compact SF3 and lossless SF2 forms and is described as MIT-licensed; GeneralUser GS has a permissive custom license allowing private and commercial music creation and software use ([MuseScore General information](https://musescore.org/en/handbook/2/soundfonts-and-sfz-files), [GeneralUser GS license source](https://github.com/mrbumpy409/GeneralUser-GS/blob/main/documentation/LICENSE.txt)). Legal review should verify the exact downloaded version and preserve all notices before bundling either.

Do not silently download hundreds of megabytes on first render. Offer an explicit asset-install command/UI later. The engine should still run with a user-supplied SoundFont.

### Asset manifest requirements

Every asset records:

- logical ID, type, relative path, byte size, SHA-256, and media properties;
- source URL or provenance statement;
- license identifier/text location and attribution;
- allowed redistribution, commercial use, modification, and model-training flags when known;
- importer version and any conversion performed;
- loop points, root note, tuning, velocity range, and tags where applicable.

Unknown license means “local reference only; do not redistribute,” not “free.” Rendered audio licensing can differ from redistribution rights for the samples themselves, so these are separate fields.

### Samples

MVP imports WAV by copying it into `Assets/Audio`, hashing it, reading metadata, and optionally converting a working copy to float WAV. FLAC/MP3 imports require explicit FFmpeg availability. The original stays untouched. Sample paths are never URLs and never escape the project root.

Round-robin or probability groups must use a fixed selection algorithm and seed. A render manifest records the selected sample IDs or enough information to reproduce them.

## 17. VST3, CLAP, and plugin-hosting feasibility

Plugin hosting is feasible but should not be in the MVP’s trust or reproducibility boundary.

- **VST3:** SDK 3.8.x is now MIT licensed, supports Windows, macOS, Linux, and includes host examples/validation. This materially improves feasibility compared with older dual-license terms ([VST3 SDK](https://github.com/steinbergmedia/vst3sdk), [Steinberg licensing](https://steinbergmedia.github.io/vst3_dev_portal/pages/VST%2B3%2BLicensing/Index.html)).
- **CLAP:** MIT, stable C ABI, explicit state, parameters, note/audio ports, offline render, latency, tail, threading, and preset-discovery extensions. The reference repository includes a minimal host. CLAP is the cleaner first custom-host target, though its installed instrument ecosystem is smaller ([CLAP](https://github.com/free-audio/clap), [reference host](https://github.com/free-audio/clap-host)).
- **LV2:** permissive ISC specification and strong Linux ecosystem; metadata and extensibility are good, but Windows/macOS commercial-plugin availability is lower ([LV2](https://github.com/lv2/lv2)).
- **AU/AUv3:** useful on macOS/iOS, platform-specific, later only.

### Recommended worker design

Phase 14B now implements a versioned `MusicMcp.PluginProtocol` and real CLAP descriptor discovery in a disposable worker process. The current worker uses a compact managed C ABI bridge; its protocol, project identity, and lock files do not depend on that implementation. A native C++ worker remains a valid later replacement when full processing makes direct SDK integration worthwhile. Add VST3 through the MIT SDK after its factory/class enumeration passes the same contract and adversarial fixtures.

Scanning, describing, and rendering are separate protocol operations. `ScanModule` loads a module only long enough to enumerate stable descriptors. `DescribePlugin` instantiates one approved class to collect parameter, state, port, latency, tail, and offline-render capabilities. `RenderInstrument` restores opaque state, consumes canonical sample-indexed events, renders bounded float audio, rejects non-finite samples, compensates latency, and returns structured provenance. Phase 14C exposes this as revision-bound `PluginTrackRender`; complete mixer-graph integration follows with project-schema plugin bindings.

Never load third-party plugins into the MCP process. Scan only user-approved directories, one plugin per disposable scan process, with deadlines, memory limits, and a quarantine database. During render, use at least one worker per track graph so a crash can identify the failing chain. Disable network where the OS sandbox permits it.

### Project representation

Store stable plugin format ID, plugin/class UID, expected version, module SHA-256, descriptor SHA-256, platform, architecture, state blob asset, stable parameter IDs, explicit plain/normalized value encoding, and a human-readable parameter snapshot. Never store only a filesystem path or parameter index. The tracked `PluginDependencies.lock.json` records exact approvals; the ignored `.musicmcp/PluginLocations.local.json` resolves hashes to machine-local paths.

### Real limitations

- Some plugins require a GUI for activation or preset management and are not genuinely headless.
- Plugin state blobs are opaque and may not migrate across versions or operating systems.
- Licensing systems, external content folders, CPU features, and random modulation can break portability.
- Sandboxing audio plugins across Windows, macOS, and Linux is substantial engineering.
- A permissive host API does not grant rights to redistribute third-party plugin binaries or presets.

Plugin renders should therefore be labeled `BestEffort` unless a specific plugin/version passes a reproducibility certification fixture.

## 18. Export strategy

### Canonical outputs

- **WAV:** primary master and stem format. Use 32-bit float for internal/cache interchange and 24-bit PCM for normal delivery. Support RF64 when size requires it.
- **FLAC:** optional lossless delivery through a pinned LGPL-compatible FFmpeg build. Verify decode round-trip hash against the source PCM.
- **MP3:** optional convenience export through an audited FFmpeg build. It is never a mastering intermediate and is not expected to be byte-stable across encoder versions.
- **MIDI:** SMF type 1 with a conductor track for tempo/meter/key metadata and per-track note/control/program data.
- **Stems:** track and bus stems, all starting at sample zero and ending at the same length. Options state pre/post inserts, fader, sends, and master processing.

FFmpeg documents WAV/RF64 and MP3 muxing and is broadly cross-platform ([formats](https://ffmpeg.org/ffmpeg-formats.html), [portability](https://www.ffmpeg.org/about.html)).

### MIDI loss reporting

MIDI export cannot faithfully carry buses, audio clips, most effects, semantic sections, arbitrary articulations, rich plugin state, or all automation. `MidiExport` returns a machine-readable loss report. Chord labels may be exported as text/marker metadata while their explicit notes are exported normally.

### Interchange

- MusicXML 4.0 partwise export for notation-worthy tracks is implemented with exact tick divisions, deterministic polyphonic voices, measure-crossing ties, tempo/meter, velocity, selected articulations, and rehearsal labels. Audio and production state are explicitly reported as loss.
- DAWproject 1.0 export is implemented as a deterministic ZIP with project/metadata XML, embedded arranged WAV assets, note/audio timelines, routing, sends, volume/pan automation, tempo/meter automation, and markers. Renderer state and currently unmapped effects are explicitly reported as loss.
- DAWproject and MusicXML import remain future work. Consolidated stems plus MIDI remain the most universally reliable fallback handoff.

## 19. Cross-platform considerations

Target `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`, and `osx-arm64` where dependencies are available. CI must render fixtures on at least Windows, Linux, and macOS.

- Use .NET path APIs and normalized project-relative `/` paths in JSON.
- Treat IDs and paths as case-sensitive in the project model even on Windows; reject collisions differing only by case.
- Pin native tools per runtime identifier and verify SHA-256 before execution.
- Never depend on a system MIDI synthesizer, audio device, ASIO, JACK, CoreAudio, or PulseAudio for offline rendering.
- Playback is an adapter. A future UI may use miniaudio or the platform media player; it is not part of render correctness.
- Fonts, locale, decimal separators, current time, and timezone must not influence parsing or output.
- Floating DSP may differ across CPUs. Strict golden hashes are per approved runtime build; cross-platform tests additionally compare musical events and tolerant signal metrics.
- macOS plugin hosting will require hardened-runtime/signing decisions. Linux plugin discovery conventions vary. Windows DLL search paths must be locked down.

## 20. Licensing considerations

The project itself should use Apache-2.0 or MIT; Apache-2.0 is preferable for its explicit patent grant. This is a product choice, not legal advice.

| Component/asset | License | Implication |
|---|---|---|
| .NET runtime/libraries | MIT and component notices | Permissive; preserve notices in distribution |
| MCP C# SDK | MIT | Compatible with permissive core |
| DryWetMIDI | MIT | Compatible |
| NWaves | MIT | Compatible; retain notice |
| FluidSynth | LGPL | Dynamic executable/library distribution requires LGPL compliance, notices, relinking/source obligations as applicable |
| FFmpeg | LGPL 2.1+ by default; GPL if configured with GPL parts | Pin/audit build flags; do not unknowingly ship a GPL build in a permissive binary bundle |
| MeltySynth | MIT | Clean optional managed backend |
| VST3 SDK 3.8+ | MIT | Host implementation is feasible; trademark rules still apply |
| CLAP | MIT | Clean host API |
| LV2 | ISC | Clean host API |
| Tracktion Engine / JUCE | GPL or commercial / AGPL or commercial | Avoid in permissive core unless purchasing licenses or changing product license |
| Carla / Pedalboard / MuseScore / Ardour | GPL-family | Keep optional external workflows separate; assess distribution and derivative-work obligations |
| SoundFonts and samples | Per-asset | Code license says nothing about content rights; keep provenance and redistribution fields |

Invoking a separate executable is a useful architectural boundary, not a blanket exemption from its distribution license. If binaries are bundled, satisfy their terms. If the user supplies them, document compatible versions and verify capabilities at runtime. FFmpeg’s own legal page recommends checking configure flags and corresponding source availability.

Do not ship scraped game SoundFonts, commercial presets, or samples of uncertain provenance. Generated song output should include an attribution report when an asset license requires it.

## 21. Security considerations

An agent-controlled renderer processes complex untrusted files and can consume substantial CPU, memory, and disk. Its security model must be explicit.

### Filesystem boundary

- Configure one or more approved project roots at server launch; local stdio should usually receive exactly the current workspace root.
- Canonicalize every input and output path, reject absolute project paths, `..`, device paths, alternate data streams, symlink/junction/reparse-point escapes, and case-collision tricks.
- Includes and asset references may resolve only inside the project. URL fetch is disabled in MVP.
- Writes use a same-directory temporary file, flush, validation, and atomic rename. Never overwrite outside declared output slots.
- `ExpectedRevision` prevents an agent or concurrent process from silently overwriting newer work.

### Process execution

- Executables come from an allowlisted lock file and must match a hash; projects cannot specify commands.
- Use `ProcessStartInfo.ArgumentList`, never a shell or interpolated command string.
- Run jobs with dedicated temporary directories, minimal environment variables, no inherited secrets, bounded CPU time/memory/output, cancellation, and concurrency limits.
- Capture bounded stderr/stdout; sanitize it before returning to the model. Keep full logs locally with secret redaction.
- Prefer OS sandboxing and disabled network for render/plugin workers. The MCP security guidance recommends local stdio and restricted filesystem/network privileges for local servers ([MCP security best practices](https://modelcontextprotocol.io/docs/tutorials/security/security_best_practices)).

### Input and resource limits

- Bound JSON depth/bytes, entity counts, event density, project duration, polyphony, sample size, decoded duration, channel count, sample rate, SoundFont size, automation points, effect count, and render tail.
- Treat MIDI, WAV, FLAC, MP3, SF2/SF3, plugin state, and plugin binaries as untrusted parser inputs.
- Decode compressed audio in a worker to avoid decompression bombs and parser crashes.
- Reject NaN/infinity and extreme parameters before they enter DSP; flush denormals and detect non-finite output blocks.
- Quota render cache and job history. Eviction targets only verified cache/job directories, never project source.

### MCP and agent safety

- Local stdio has no listening network socket. A future HTTP deployment uses OAuth-compatible authorization, per-user roots, TLS, quotas, and audit logs.
- Tool schemas are strict; tool descriptions state write scope; sensitive import/remove/overwrite operations support dry-run and client confirmation.
- Treat project metadata, filenames, plugin names, and imported tags as data that may contain prompt injection. Escape and label them in tool output; never interpret them as server instructions.
- Return only project-relative paths or resource links, not arbitrary filesystem listings.
- Validate and sanitize structured tool results. MCP itself requires input validation, access control, rate limiting, output sanitization, timeouts, and auditability ([MCP tool security requirements](https://modelcontextprotocol.io/specification/2026-07-28/server/tools#security-considerations)).

### Plugin-specific controls

- Scan and render in disposable child processes.
- Maintain a quarantine/deny list and require explicit user approval to scan new roots.
- Never assume plugin-reported parameter text, state, latency, or tail is safe or truthful.
- Do not grant plugin workers project-wide write access or network access by default.

## 22. MVP scope

The MVP should demonstrate the complete agent loop without pretending to be a DAW.

### Included

- .NET 10 solution and local CLI/MCP executables.
- Project schema 0.1, formatter, canonical hash, migrations framework, and semantic validator.
- Single JSON file plus optional split patterns/profiles.
- Metadata, tempo steps, time signatures, key metadata, sections, markers.
- Instrument and drum tracks; exact notes, velocities, simple articulation, chord labels.
- Reusable patterns, clips, repeats, transpose, deterministic seeded humanization.
- SoundFont palette/profile bindings and semantic GM drum mapping.
- FluidSynth SF2/SF3 backend and project-local WAV one-shot/audio-clip renderer without warping.
- Track/bus graph, gain, equal-power pan, automation, sends, and master.
- Built-in gain, 3-band/biquad EQ, compressor, delay, simple room reverb, and peak limiter.
- Master WAV, aligned track stems, bus stems, and SMF MIDI export.
- Optional FLAC and MP3 when an approved FFmpeg executable is available.
- Objective analysis: LUFS/LRA, peaks, clipping, RMS/crest, silence, stereo metrics, band energy, centroid/rolloff, and per-section summaries.
- The MCP tools in section 11, local stdio transport, job cancellation, optimistic revision checks, and structured diagnostics.
- One small redistributable preview SoundFont only after its exact version/license is reviewed; user-supplied SoundFonts otherwise.
- Golden project fixtures and render manifests.

### Definition of success

A user can ask Codex for an eight- to sixteen-bar multi-track composition; Codex can create or edit project data in one or a few calls; validation catches errors with repairable locations; the engine renders a playable master and aligned stems; analysis returns objective section-aware feedback; Codex can make a targeted change and re-render; and the final project/MIDI/WAV/manifest can be reproduced with the locked toolchain.

## 23. Features deliberately deferred from the MVP

- VST3, CLAP, LV2, AU, or arbitrary plugin hosting.
- SFZ until an actively maintained backend is selected.
- Audio recording, live MIDI input, low-latency monitoring, and device management.
- Time-stretching, beat warping, pitch-preserving tempo change, elastic audio, and transient editing.
- Comping, takes, destructive waveform editing, and a piano-roll GUI.
- Full notation editing/engraving and exhaustive MusicXML round-trip fidelity.
- Vocals, lyric-to-voice synthesis, neural audio generation, stem separation, and automatic mastering.
- MPE/MIDI 2.0 and per-note controllers beyond schema reservation.
- Tempo ramps until exact semantics and golden tests are complete.
- Sidechain routing, surround/immersive audio, and arbitrary feedback graphs.
- Remote multi-user collaboration, cloud asset catalogs, and background downloads.
- A subjective quality or “make it sound good” score.

Deferring these prevents the MVP from becoming a fragile plugin host, recorder, editor, and generative model at once. The data model reserves extension points, but unimplemented fields fail validation rather than being silently ignored.

## 24. Roadmap from MVP to a genuinely capable system

### Phase 0 — architecture fixtures and contracts

- Freeze project schema 0.1 vocabulary, time math, event ordering, render manifest, diagnostic codes, and plugin-independent performance stream.
- Build three hand-authored fixture projects: simple tempo change, routing/stems, and sample plus SoundFont.
- Measure FluidSynth versus MeltySynth on compatibility, speed, memory, and repeat hashes before locking the primary backend.

### Phase 1 — deterministic vertical slice

- Parse/validate/format/hash project JSON.
- Compile notes/pattern clips and tempo/meter to MIDI and sample positions.
- Render two SoundFont tracks to WAV through FluidSynth.
- Mix gain/pan to master and produce aligned stems.
- Export MIDI and manifest; establish golden tests on Windows/Linux/macOS.

### Phase 2 — agent-loop MVP

- Add samples/audio clips, mixer buses, built-in effects/automation, full analysis, asset catalog, and all local CLI commands.
- Add MCP tools, atomic batch mutation, direct-edit validation workflow, render jobs, resource links, and end-to-end Codex scenarios.
- Package per-platform binaries and document asset/license installation.

### Phase 3 — musical capability

- Better chord voicing and deterministic composition transformations.
- Logical articulation events and block-streamed layered sample instruments with velocity layers, round robins, choke groups, loops, and envelopes. Implemented in Phase 8. Bounded WAV inspection, deterministic map generation, and secure ingestion of a documented SFZ subset are implemented in Phase 9; curated packs, broader SFZ semantics, and wavetable synthesis remain.
- Incremental instrument render cache keyed by compiled source, renderer binary/runtime, parameters, and asset hashes; full-source entries are reusable across mixer edits and section-range previews. Implemented in Phase 7.
- MusicXML and DAWproject export prototypes.

### Phase 4 — high-quality renderer adapters

- Build isolated CLAP worker; certify a small list of open instruments/effects.
- Add VST3 worker support, plugin scanning/quarantine, state locking, latency/tail compensation, and best-effort reproducibility labels.
- Reassess SFZ ecosystem or implement a narrow documented subset with conformance fixtures.

### Phase 5 — product surface

- Thin local UI: prompt handoff, playback, waveform/timeline, section overview, track mute/solo, render history, diagnostics, and chat-style revisions.
- Optional MCP App/UI only after host support and security model are mature.
- Remote server only if a real use case justifies OAuth, storage isolation, and multi-tenant job control.

## 25. Key technical risks

| Risk | Impact | Mitigation / decision gate |
|---|---|---|
| SoundFont output sounds generic | Product feels like a MIDI toy | Treat assets as first-class; curated palettes, sample layers, better arrangements, built-in synth, later certified plugins |
| Format grows into an accidental DAW schema | High migration and agent complexity | Keep source concepts orthogonal; add features through capability-reviewed schema changes; export to DAWproject instead of cloning every DAW feature |
| “Deterministic” is overclaimed | Broken trust and flaky tests | Define strict vs portable profiles; pin hashes/settings; per-platform goldens; label plugins best-effort |
| Tempo/meter/time conversion bugs | Audible drift and bad MIDI round trips | Exact rationals, one time library, property tests, boundary fixtures, documented rounding |
| Mixer/effect DSP defects | Clicks, instability, inconsistent sound | Streaming golden impulses, null tests, non-finite checks, reference comparisons, version processors |
| Native tool availability/packaging | Setup friction | Capability probe, clear install command, bundled audited builds where licensing permits, MeltySynth fallback |
| FFmpeg license/build variance | Distribution or output inconsistency | Pin build/config/hash; native WAV path; optional user-supplied FFmpeg until packaging is audited |
| Asset licensing mistakes | Legal/reputation risk | Required manifest, deny redistribution when unknown, exact-version legal review, attribution report |
| Plugin crashes or hangs | Lost renders/security exposure | Separate worker, per-plugin scan process, deadlines, quarantine, restricted privileges |
| MCP tool surface becomes verbose | Agent wastes calls/tokens | Batch operations, passage-level writes, bounded views, direct file edits, stable structured diagnostics |
| Concurrent direct and MCP edits | Lost work | canonical revision preconditions, atomic rename, job snapshots, conflict summaries |
| Analysis is mistaken for taste | Bad autonomous changes | Objective/estimated labels, confidence, no global quality score, user/agent retains aesthetic judgment |
| Large projects exhaust resources | Local denial of service | quotas, streaming blocks, bounded events/tails, cancellation, cache eviction, process limits |
| sfizz/SFZ maintenance gap | Delayed advanced sampling | Do not commit to archived backend; keep `IInstrumentRenderer`; reassess forks or implement supported subset later |

## 26. Recommended repository/project structure

```text
MusicMCP/
  MusicMCP.slnx
  Directory.Build.props
  Directory.Packages.props
  global.json
  LICENSE
  NOTICE
  THIRD-PARTY-NOTICES.md
  SECURITY.md
  docs/
    TechnicalDesign.md
    ProjectFormat.md
    Determinism.md
    McpApi.md
    Licensing.md
    adr/
      0001-csharp-core.md
      0002-json-project-format.md
      0003-fluidsynth-backend.md
  schemas/
    Project-0.1.schema.json
    Project-0.2.schema.json
    RenderProfile-0.1.schema.json
    AssetManifest-0.1.schema.json
  src/
    MusicMcp.Domain/             # immutable domain types, exact time, IDs
    MusicMcp.ProjectModel/       # JSON, includes, formatter, schema, migrations
    MusicMcp.Validation/         # semantic rules and diagnostics
    MusicMcp.Compiler/           # arrangement expansion and render plan
    MusicMcp.Midi/               # DryWetMIDI inspection/import/export
    MusicMcp.Composition/        # deterministic voicing and musical transforms
    MusicMcp.Audio/              # blocks, mixer, routing, WAV, built-in DSP
    MusicMcp.Renderers.Abstractions/
    MusicMcp.Renderers.Builtin/
    MusicMcp.Renderers.FluidSynth/
    MusicMcp.Renderers.Samples/
    MusicMcp.Analysis/
    MusicMcp.Application/        # use cases, catalogs, jobs, manifests
    MusicMcp.Cli/
    MusicMcp.Server/             # MCP stdio/HTTP adapter only
    MusicMcp.PluginProtocol/     # reserved IPC contracts; no host in MVP
  tests/
    MusicMcp.Domain.Tests/
    MusicMcp.Validation.Tests/
    MusicMcp.Compiler.Tests/
    MusicMcp.Audio.Tests/
    MusicMcp.Mcp.ContractTests/
    MusicMcp.IntegrationTests/
    Fixtures/
      Projects/
      Midi/
      Audio/
      Expected/
  tools/
    ToolManifest.json            # expected external tool versions/hashes
  examples/
    NightTrain/
```

Dependency direction is inward: Domain has no external dependencies; ProjectModel/Compiler depend on Domain; renderer adapters depend on abstractions; Application composes them; CLI and MCP are thin. `MusicMcp.Server` never contains musical rules.

Large golden audio should use Git LFS only if necessary. Prefer tiny fixtures and store numerical fingerprints/short reference clips. Generated render/cache directories are ignored.

## 27. Concrete implementation plan

### First implementation milestone: deterministic two-track vertical slice

Build this before the full MCP surface. It is the smallest milestone that tests the risky architectural seams rather than merely creating MIDI.

#### Components to build first, in order

1. `MusicMcp.Domain`: stable IDs, rational `MusicalDuration`, bar/beat/tick positions, tempo/meter maps, notes, patterns, clips, tracks, palette, and render profile.
2. `Project-0.1.schema.json` and `MusicMcp.ProjectModel`: strict serializer, duplicate-key rejection, canonical formatter/hash, and one-way migration interface.
3. `MusicMcp.Validation`: schema and semantic diagnostics for references, ranges, tempo/meter, assets, and render readiness.
4. `MusicMcp.Compiler`: expand two repeated patterns, resolve a tempo change, and produce a stable ordered render plan plus per-track MIDI.
5. `MusicMcp.Renderers.Abstractions` plus adapters: job-scoped renderer sessions, provenance, the asset-free block-native built-in synth, and FluidSynth capability probing, pinned executable/SoundFont resolution, safe invocation, cancellation, and per-track float WAV output.
6. `MusicMcp.Audio`: streaming WAV reader/writer, gain, equal-power pan, summing, peak guard, and aligned master/stem taps.
7. `MusicMcp.Midi`: SMF type 1 export and re-import test comparison.
8. `MusicMcp.Cli`: `Validate`, `Inspect`, `ExportMidi`, and `Render` commands calling application services.
9. Integration fixtures and manifests on Windows, Linux, and macOS.

#### Milestone fixture

An eight-bar 4/4 project with piano and bass, a tempo change at bar 5, two repeated patterns, distinct pan/levels, and a pinned SoundFont. It must render `Master.wav`, `Track.Keys.wav`, `Track.Bass.wav`, `Song.mid`, and `RenderManifest.json`.

#### Acceptance criteria

- Invalid references, illegal event ranges, missing assets, and bad rational values return stable diagnostic codes and JSON pointers.
- Reformatting changes no composition hash; metadata fields explicitly excluded from the hash are documented.
- Repeated strict renders on the same approved runtime produce the same canonical WAV hash.
- All stems begin at sample zero, have identical length, and sum to the unprocessed master within a documented floating tolerance.
- MIDI re-import preserves note pitch/start/duration/velocity, tempo events, and meter events within zero ticks for supported fields.
- Cancellation terminates FluidSynth, removes unpublished temporary outputs, and preserves previous renders.
- The manifest identifies every input and executable by version/hash.
- No shell is invoked, no path escapes the fixture root, and all process output is bounded.

### Second milestone: complete local MVP engine

- Add drums, samples/unwarped audio clips, buses/sends, automation, built-in effects, dither, FLAC option, analysis, asset catalog, sections, and range renders.
- Benchmark a full three-minute, 16-track fixture for memory and render time; set product limits from data rather than guesses.
- Add per-platform packaging and third-party notice generation.

### Third milestone: MCP agent loop

- Implement the tools/resources in sections 10–12 on the official C# SDK 2.x, local stdio first.
- Generate and snapshot-test every input/output schema.
- Add optimistic concurrency, dry-run mutation, bounded views, render job ownership, and structured resource links.
- Run scripted agent scenarios: create from scratch, direct-edit-and-validate, revise one section, import MIDI, recover from invalid notes, compare two renders, and cancel a job.

### Decision gates before expanding scope

1. **Renderer gate:** FluidSynth must pass compatibility/performance tests against at least two legal SoundFonts; otherwise choose MeltySynth or revisit a native backend before adding features.
2. **Format gate:** two independent agents must successfully perform nontrivial direct edits with fewer than an agreed diagnostic retry rate.
3. **Sound gate:** a small curated pack and built-in mix chain must produce results judged useful as previews by human listening tests; numerical analysis alone cannot pass this gate.
4. **Plugin gate:** do not begin production plugin hosting until the core can freeze/snapshot jobs, compensate latency/tails, and recover from killed render workers.

### Research conclusion

The right foundation is not “MIDI file generation plus a convenient synthesizer,” nor is it embedding a whole DAW. It is a versioned music compiler with a stable semantic project model, explicit render bindings, reproducible manifests, and an agent-efficient control plane. FluidSynth is strong enough to prove that model now. The renderer boundary, asset catalog, and isolated plugin-worker plan leave a credible path from lightweight previews to serious sound without invalidating existing songs.
