# MusicMCP

MusicMCP is a local-first music composition and rendering engine designed for AI agents. An agent edits structured song data and calls high-level MCP tools; MusicMCP deterministically compiles the project into audio, MIDI, stems, interchange files, and measurable analysis.

It is not a traditional DAW and the AI does not generate raw audio. Songs remain human-readable, Git-friendly project files while renderers can improve independently.

## What you can do

- Ask Codex to create or revise complete structured songs.
- Render WAV masters, tracks, buses, and stems locally.
- Use FluidSynth with SF2/SF3 SoundFonts, built-in synths, or layered WAV samples.
- Write notes, chords, drums, sections, tempo changes, automation, effects, sends, and mixer settings.
- Import and export MIDI, MusicXML, and DAWproject data within documented preservation limits.
- Inspect loudness, peaks, clipping, silence, stereo balance, spectrum, onset density, and sections.
- Keep exact project, asset, renderer, tool, and output hashes in render manifests.

## Fastest setup: Windows release

### 1. Install prerequisites

Required:

- [.NET 10 Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)
- Codex desktop, CLI, or IDE extension

Optional:

- [FluidSynth](https://www.fluidsynth.org/) for SoundFont instruments
- [FFmpeg](https://ffmpeg.org/) for FLAC export and EBU-style loudness analysis

The built-in and wavetable synths work without FluidSynth or a SoundFont.

### 2. Download and extract MusicMCP

Download the Windows framework-dependent ZIP from the [latest release](https://github.com/gmoddev/MusicMCP/releases/latest), then extract it to a stable folder such as `C:\Tools\MusicMCP`.

The extracted directory contains:

```text
MusicMCP/
  Server/
  PluginWorker/
  Cli/
  examples/
  schemas/
  docs/
```

### 3. Choose a music workspace

MusicMCP intentionally restricts every project and asset path to one configured root. Create a directory for agent-controlled music projects:

```powershell
New-Item -ItemType Directory -Force C:\MusicProjects
```

Do not use your home directory or an entire drive as the root.

### 4. Register the MCP server with Codex

Open PowerShell in the extracted MusicMCP directory:

```powershell
$MusicMcpHome = (Get-Location).Path
$ProjectRoot = 'C:\MusicProjects'
$ServerDll = Join-Path $MusicMcpHome 'Server\MusicMcp.Server.dll'
$WorkerDll = Join-Path $MusicMcpHome 'PluginWorker\MusicMcp.PluginWorker.dll'

$ServerArgs = @(
  $ServerDll,
  '--ProjectRoot', $ProjectRoot,
  '--PluginWorker', $WorkerDll
)

# Optional: enable real CLAP discovery from explicit, trusted roots.
# $ServerArgs += @('--PluginRoots', 'Clap=C:\Program Files\Common Files\CLAP;UserClap=C:\Audio\CLAP')

$FluidSynth = Get-Command fluidsynth -ErrorAction SilentlyContinue
if ($FluidSynth) {
  $ServerArgs += @('--FluidSynth', $FluidSynth.Source)
}

$Ffmpeg = Get-Command ffmpeg -ErrorAction SilentlyContinue
if ($Ffmpeg) {
  $ServerArgs += @('--Ffmpeg', $Ffmpeg.Source)
}

codex mcp add MusicMcp -- dotnet @ServerArgs
```

Restart Codex after registration. Codex desktop, CLI, and the IDE extension share the same MCP configuration. In Codex CLI, run `codex mcp list` or use `/mcp` to verify that `MusicMcp` is active.

If `codex mcp add` is unavailable, add the equivalent entry to `~/.codex/config.toml`:

```toml
[mcp_servers.MusicMcp]
command = "dotnet"
args = [
  "C:\\Tools\\MusicMCP\\Server\\MusicMcp.Server.dll",
  "--ProjectRoot", "C:\\MusicProjects",
  "--PluginWorker", "C:\\Tools\\MusicMCP\\PluginWorker\\MusicMcp.PluginWorker.dll",
  "--PluginRoots", "Clap=C:\\Program Files\\Common Files\\CLAP",
  "--FluidSynth", "C:\\path\\to\\fluidsynth.exe"
]
startup_timeout_sec = 30
tool_timeout_sec = 300
enabled = true
```

Remove the final `--FluidSynth` pair when FluidSynth is not installed.

## First project with Codex

After restarting Codex, try:

> Use the MusicMcp tools to create `FirstSong/Project.json` inside the configured project root. Make a 16-bar instrumental with intro, verse, chorus, and outro using only WavetableSynth instruments. Validate it, render a preview, analyze the result, and tell me where the master WAV was written.

A typical agent workflow is:

```text
Create or inspect project
        ↓
Write notes, chords, drums, and arrangement
        ↓
Validate render bindings and assets
        ↓
Start render and wait on the explicit job ID
        ↓
Inspect objective audio analysis
        ↓
Revise composition or mix and render again
```

The analysis reports measurable characteristics; it does not pretend to determine whether music is artistically good.

## Manual server check

To confirm that the published server starts correctly, run it directly. It should wait silently for MCP messages until you press Ctrl+C.

```powershell
dotnet .\Server\MusicMcp.Server.dll `
  --ProjectRoot C:\MusicProjects `
  --PluginWorker .\PluginWorker\MusicMcp.PluginWorker.dll
```

Add `--FluidSynth C:\path\to\fluidsynth.exe` and `--Ffmpeg C:\path\to\ffmpeg.exe` when installed.

Add `--PluginRoots "Clap=C:\Program Files\Common Files\CLAP"` to enable isolated CLAP discovery. Plugin roots are separate from `ProjectRoot`; only trusted roots configured at server launch are accepted.

## SoundFonts and samples

MusicMCP never bundles third-party instrument content.

- For an asset-free start, ask the agent to use `BuiltinSynth` or `WavetableSynth`.
- For SoundFont rendering, install FluidSynth and place a legally usable `.sf2` or `.sf3` file inside the configured project root.
- For layered instruments, place WAV samples inside the project and use sampler-map or bounded SFZ import tools.
- Declare asset source and license metadata in the project whenever practical.

Paths outside the configured project root, `..` traversal, and symbolic-link/junction escapes are rejected.

## CLAP instruments

MusicMCP can locate, describe, and render approved CLAP instruments in disposable worker processes.

1. Configure one or more trusted plugin roots with `--PluginRoots` as shown above.
2. Restart Codex and call `PluginHostCapabilities` to see the exact root IDs and security limits.
3. Call `PluginScanModule` with a configured root ID and root-relative `.clap` path.
4. Review the returned module hash, stable plugin IDs, descriptor hashes, architecture, and metadata.
5. Add only deliberately approved identities to the tracked `PluginDependencies.lock.json`.
6. Call `PluginDescribe` to inspect parameters, ports, state, latency, and tail, optionally capturing an opaque state file.
7. Call `PluginTrackRender` with an exact project revision and track ID to create an immutable float WAV.

A plugin operation executes third-party code in a disposable, resource-limited worker. Discovery never grants approval. Machine paths are stored only in the ignored `.musicmcp/PluginLocations.local.json`; portable approvals contain identity and hashes. See [Phase 14C plugin hosting](docs/Phase14PluginWorker.md).

## Making beats

`BeatWrite` creates many explicit drum hits from compact lanes in one atomic call. The step size uses quarter-note units, so `1/4` means a sixteenth note. Sequence tokens are `x` for a normal hit, `X` for an accent, `g` for a ghost hit, and `-` for a rest.

Ask Codex for something like:

> Inspect my project revision, then use BeatWrite to replace the drums in `Pattern.Chorus`. Use sixteenth-note steps, a four-on-the-floor Kick lane, Snare accents on beats two and four, alternating ClosedHat velocities, 58% swing, and a three-hit ratchet near the end. Validate the project and render a preview.

Swing, seeded probability, flams, ratchets, and groove offsets are materialized into ordinary `DrumHits` when the call commits. Rerendering never rerolls the pattern. Schema 0.4 also supports per-hit gain, pan, tuning, sample-start offset, and decay; the `LayeredSampler` backend renders those controls.

## Main MCP capabilities

The server exposes 29 high-level tools, grouped roughly as follows:

- Project: create, inspect, validate, and apply atomic batch edits.
- Composition: compact deterministic beat materialization, bulk notes/drums, chord materialization, and deterministic transforms.
- Instruments/assets: catalogs, audio inspection, sampler-map generation, and bounded SFZ import.
- Interchange: MIDI, MusicXML, and DAWproject inspection/import/export.
- Rendering: persistent start/get/cancel jobs, immutable outputs, stems, and cache management.
- Analysis: peak, RMS, loudness-related, spectral, stereo, silence, onset, and section measurements.
- Plugins: isolated static CLAP/VST3 inspection and capability reporting.

`PluginInspect` does not load or execute third-party plugin DSP. Actual CLAP/VST3 hosting remains future work.

## CLI usage

The release includes a standalone CLI for diagnostics and non-agent workflows:

```powershell
dotnet .\Cli\MusicMcp.Cli.dll Inspect C:\MusicProjects\FirstSong\Project.json
dotnet .\Cli\MusicMcp.Cli.dll Validate C:\MusicProjects\FirstSong\Project.json
dotnet .\Cli\MusicMcp.Cli.dll Render C:\MusicProjects\FirstSong\Project.json C:\MusicProjects\FirstSong\Renders\Preview
dotnet .\Cli\MusicMcp.Cli.dll Analyze C:\MusicProjects\FirstSong\Renders\Preview\Master.wav --Project C:\MusicProjects\FirstSong\Project.json
```

Run the CLI without arguments to see the complete command list.

## Build from source

Source builds require the .NET 10 SDK:

```powershell
git clone https://github.com/gmoddev/MusicMCP.git
Set-Location MusicMCP

dotnet restore MusicMCP.slnx
dotnet build MusicMCP.slnx --configuration Release --no-restore --disable-build-servers
dotnet build-server shutdown
dotnet run --project tests\MusicMcp.Tests --configuration Release --no-build
dotnet run --project tests\MusicMcp.McpSmoke --configuration Release --no-build -- "$PWD"
```

Publish local MCP host binaries:

```powershell
dotnet publish src\MusicMcp.Server --configuration Release --no-build --output .musicmcp\Host\Server
dotnet publish src\MusicMcp.PluginWorker --configuration Release --no-build --output .musicmcp\Host\PluginWorker
dotnet publish src\MusicMcp.Cli --configuration Release --no-build --output .musicmcp\Host\Cli
dotnet build-server shutdown
```

Register the resulting DLLs using the same `codex mcp add` structure shown above.

## Troubleshooting

### Codex does not show MusicMcp

- Restart Codex after changing MCP configuration.
- Check `codex mcp list` or `/mcp`.
- Confirm every DLL path in `config.toml` exists.
- Run the manual server check and inspect stderr.

### SoundFont projects fail to render

- Confirm `fluidsynth --version` works.
- Verify the configured executable path.
- Keep the SoundFont inside the project root and declare it as a project asset.
- Confirm its optional SHA-256 matches the file.

### A path is rejected

All MCP project and asset paths must resolve inside `ProjectRoot`. Move the file into that workspace rather than widening the root to a home directory or drive.

### A render output directory already exists

Render outputs are immutable by design. Choose a new output directory or let the agent start a new render job.

### Build-related dotnet processes remain

```powershell
dotnet build-server shutdown
```

Running MusicMCP server processes are expected while Codex is connected; compiler/MSBuild server processes are not required after a build completes.

## Architecture and format documentation

- [Technical design](docs/TechnicalDesign.md)
- [Streaming renderer and filesystem security](docs/Phase4StreamingAndSecurity.md)
- [Musical composition capabilities](docs/Phase5MusicalCapability.md)
- [Renderer adapters](docs/Phase6RendererAdapters.md)
- [Layered sampler](docs/Phase8LayeredSampler.md)
- [Sampler authoring](docs/Phase9SamplerAuthoring.md)
- [MusicXML and DAWproject interchange](docs/Phase10Interchange.md)
- [Band-limited resampling](docs/Phase11Resampling.md)
- [Bounded interchange import](docs/Phase12InterchangeImport.md)
- [Wavetable synth](docs/Phase13WavetableSynth.md)
- [Isolated plugin worker](docs/Phase14PluginWorker.md)
- [Beat production design](docs/Phase15BeatProductionDesign.md)

## Current limitations

- No recording or live audio input.
- No time stretching.
- No complete lossless round-trip for every MusicXML or DAWproject concept.
- CLAP rendering currently handles one instrument track with no audio inputs and one mono/stereo output; plugin effects and complete mixer-graph integration are deferred.
- VST3 bundle resolution exists, but VST3 class enumeration and rendering are deferred.
- Numerical analysis cannot judge subjective musical quality.

## License

MusicMCP is released under the [MIT License](LICENSE). You may use, modify, publish, and redistribute the software, including commercially, provided copies or substantial portions retain the copyright and license notice.

The MIT License applies to MusicMCP's code and documentation. SoundFonts, samples, imported assets, optional external tools, and music made with them may have separate terms; review and preserve those licenses and attribution requirements independently.
