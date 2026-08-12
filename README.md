# MusicMCP

MusicMCP is a local-first structured music compiler and agent-controlled rendering service. The engine implements strict project loading, exact arrangement compilation, SoundFont and sample rendering, a deterministic mixer graph, built-in effects, automation, stems, analysis, and CLI commands. The agent-loop milestone adds an official stdio MCP server, safe batch edits, bounded inspection, and persistent render jobs.

## Requirements

- .NET SDK 10.0.201 or a compatible newer 10.0 feature band.
- FluidSynth 2.x for SoundFont rendering. It is not required for projects using only the built-in synth.
- A legally usable SF2/SF3 SoundFont. Copy it to `examples/Phase1/Assets/SoundFonts/Preview.sf2`, or update the example asset path and optional SHA-256.
- FFmpeg is optional and used only for FLAC and EBU-style loudness measurements.

## Build and verify

```powershell
dotnet restore MusicMCP.slnx
dotnet build MusicMCP.slnx --no-restore --disable-build-servers
dotnet build-server shutdown
dotnet run --project tests/MusicMcp.Tests --no-build
dotnet run --project tests/MusicMcp.McpSmoke --no-build --no-restore -- "$PWD"
```

## CLI

```powershell
dotnet run --project src/MusicMcp.Cli -- Inspect examples/Phase1/Project.json
dotnet run --project src/MusicMcp.Cli -- Validate examples/Phase1/Project.json
dotnet run --project src/MusicMcp.Cli -- ExportMidi examples/Phase1/Project.json .build_output/Phase1.mid
dotnet run --project src/MusicMcp.Cli -- Render examples/Phase1/Project.json .build_output/Phase1 --FluidSynth C:\path\to\fluidsynth.exe
dotnet run --project src/MusicMcp.Cli -- Render examples/BuiltinSynth/Project.json .build_output/BuiltinSynth
powershell.exe -NoProfile -ExecutionPolicy Bypass -File examples/LayeredSampler/GenerateAssets.ps1
dotnet run --project src/MusicMcp.Cli -- Render examples/LayeredSampler/Project.json .build_output/LayeredSampler
dotnet run --project src/MusicMcp.Cli -- Analyze .build_output/Phase1/Master.wav --Project examples/Phase1/Project.json
dotnet run --project src/MusicMcp.Cli -- Catalog examples/Phase1/Project.json
dotnet run --project src/MusicMcp.Cli -- InspectAudioAssets examples/LayeredSampler/Project.json --Maximum 8
dotnet run --project src/MusicMcp.Cli -- InspectSfz examples/LayeredSampler/Project.json Instrument.sfz --Maximum 16
dotnet run --project src/MusicMcp.Cli -- ExportInterchange examples/Phase2/Project.json MusicXml .build_output/Phase2.musicxml
dotnet run --project src/MusicMcp.Cli -- ExportInterchange examples/Phase2/Project.json DawProject .build_output/Phase2.dawproject
```

## Phase-two demonstration

Prepare the ignored local assets using a SoundFont you are licensed to use:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File examples\Phase2\GenerateAssets.ps1 `
  -SoundFontPath C:\path\to\your\SoundFont.sf2
```

Render the complete 16-bar song:

```powershell
dotnet run --project src\MusicMcp.Cli -- Render `
  examples\Phase2\Project.json `
  .build_output\Phase2 `
  --FluidSynth C:\path\to\fluidsynth.exe
```

Render only the chorus:

```powershell
dotnet run --project src\MusicMcp.Cli -- Render `
  examples\Phase2\Project.json `
  .build_output\Phase2Chorus `
  --FluidSynth C:\path\to\fluidsynth.exe `
  --Section Section.Chorus
```

Add `--Flac --Ffmpeg C:\path\to\ffmpeg.exe --Loudness` for FLAC and the optional FFmpeg loudness pass. Output directories are immutable: choose a new directory for every render.

The three-minute/16-track scalability fixture can be compiled and estimated without producing nearly a gigabyte of stems:

```powershell
dotnet run --project src\MusicMcp.Cli -- Benchmark examples\Benchmark16\Project.json --Iterations 20
```

Commands and public data properties intentionally use PascalCase. Logs use scoped prefixes such as `[MusicMcp:Renderer]`.

## MCP server

### Install for Codex on Windows

Clone the repository, build it, and publish the two local host processes into the ignored `.musicmcp/Host` directory:

```powershell
git clone https://github.com/gmoddev/MusicMCP.git
Set-Location MusicMCP

dotnet restore MusicMCP.slnx
dotnet build MusicMCP.slnx --configuration Release --no-restore --disable-build-servers
dotnet build-server shutdown
dotnet publish src\MusicMcp.Server --configuration Release --no-build --output .musicmcp\Host\Server
dotnet publish src\MusicMcp.PluginWorker --configuration Release --no-build --output .musicmcp\Host\PluginWorker
```

Register the published STDIO server with Codex. `ProjectRoot` is the filesystem boundary the MCP tools may access. This example restricts it to the cloned repository:

```powershell
$MusicMcpRoot = (Get-Location).Path
$ServerDll = Join-Path $MusicMcpRoot '.musicmcp\Host\Server\MusicMcp.Server.dll'
$WorkerDll = Join-Path $MusicMcpRoot '.musicmcp\Host\PluginWorker\MusicMcp.PluginWorker.dll'
$FluidSynth = (Get-Command fluidsynth -ErrorAction Stop).Source

codex mcp add MusicMcp -- dotnet $ServerDll `
  --ProjectRoot $MusicMcpRoot `
  --FluidSynth $FluidSynth `
  --PluginWorker $WorkerDll
```

Restart Codex after registration. In Codex CLI, use `codex mcp list` or `/mcp` to verify that `MusicMcp` is active. The Codex desktop app, CLI, and IDE extension share the same local MCP configuration.

To run the server manually for diagnostics:

```powershell
dotnet $ServerDll --ProjectRoot $MusicMcpRoot --FluidSynth $FluidSynth --PluginWorker $WorkerDll
```

FFmpeg is optional. If installed, append `--Ffmpeg (Get-Command ffmpeg).Source` to both the registration and manual-start commands to enable FLAC export and EBU-style loudness analysis.

The server exposes 28 tools: `ProjectCreate`, `ProjectInspect`, `ProjectValidate`, `ProjectApply`, `MusicWrite`, `ChordWrite`, `MusicTransform`, `CatalogSearch`, `AudioAssetInspect`, `InstrumentCatalog`, `SamplerMapGenerate`, `SfzInspect`, `SfzImport`, `InterchangeCapabilities`, `InterchangeExport`, `InterchangeImportInspect`, `InterchangeImport`, `PluginHostCapabilities`, `PluginInspect`, `MidiInspect`, `MidiImport`, `MidiExport`, `RenderStart`, `RenderGet`, `RenderCancel`, `CacheInspect`, `CachePrune`, and `AudioAnalyze`. See [the agent-loop implementation guide](docs/Phase3Implementation.md), [the musical-capability guide](docs/Phase5MusicalCapability.md), [the renderer-adapter guide](docs/Phase6RendererAdapters.md), [the incremental-rendering guide](docs/Phase7IncrementalRendering.md), [the layered-sampler guide](docs/Phase8LayeredSampler.md), [the sampler-authoring guide](docs/Phase9SamplerAuthoring.md), [the interchange guide](docs/Phase10Interchange.md), and the Phase 11–14 guides in `docs/`.

## Implemented phase-two surface

- Instrument and semantic drum tracks through FluidSynth.
- Project-local WAV clips with deterministic linear resampling, fades, placement, and gain.
- Acyclic tracks/sends/buses/master routing with track and bus stems.
- Gain, three-band EQ, low/high-pass, compressor, delay, room reverb, and peak limiter.
- Linear/step volume and pan automation.
- 16/24-bit PCM with seeded TPDF dither or 32-bit float WAV.
- Optional FFmpeg FLAC and loudness measurement.
- Peak/RMS/crest/DC/clipping/silence/stereo/spectral/onset and per-section analysis.
- Full, bar-range, and named-section audio renders.
- Asset catalog inspection and deterministic render manifests.
- Block-streamed source reading, effects, routing, master/stem writing, and analysis with a song-length-independent working-set estimate.
- Centralized project filesystem containment that rejects symbolic-link, junction, and other reparse-point traversal.
- Streaming SHA-256 for SoundFonts, samples, tools, and rendered outputs.
- Deterministic chord materialization with inversions, slash bass, close/open voicing, bounded ranges, and optional voice leading.
- Selection-aware quantize, pitch inversion, transpose, velocity scaling, seeded humanization, and repetition.
- Bounded project-local MIDI inspection and exact note-stream import into patterns.
- Renderer-neutral instrument sessions with FluidSynth and asset-free built-in synth adapters.
- Five deterministic built-in synth presets with ADSR, filtering, detuning, stereo spread, tuning, and bounded polyphony.
- Schema 0.3 logical articulations and sampler zone maps, with direct compatibility for existing schema 0.1 and 0.2 projects.
- Exact project snapshots in immutable render outputs, with snapshot and renderer-binary hashes in manifests.
- Project-local content-addressed instrument caching with verified hits, concurrent single-flight publication, precise invalidation, inspection, and dry-run-safe pruning.
- Block-streamed layered sample instruments with key/velocity zones, articulations, round robins, choke groups, pitch mapping, forward loops, ADSR, and bounded polyphony.
- Bounded WAV inspection, deterministic bulk zone generation, and secure import of a documented SFZ subset into ordinary schema 0.3 sampler maps.
- Deterministic MusicXML 4.0 and DAWproject 1.0 exports with revision-bound atomic publication and explicit machine-readable loss reports.

Current vertical slices include streaming rendering/mixing, deterministic SoundFont and native synthesis, layered sample instruments, secure sampler authoring, MusicXML/DAWproject export and bounded import, band-limited sample-rate conversion, a mip-selected wavetable synth, and an isolated non-loading CLAP/VST3 inspection worker. See `docs/Phase11Resampling.md` through `docs/Phase14PluginWorker.md` for the newest boundaries and deliberate deferrals.

Time stretching, recording, arbitrary imported wavetable assets, complete interchange round-tripping, and actual third-party plugin DSP hosting remain future work. `PluginInspect` performs static discovery in a worker process; it does not load or execute the candidate plugin.
