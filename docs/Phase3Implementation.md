# Agent-Loop MCP Implementation

This milestone completes the smallest useful agent loop around the phase-two engine. An MCP client can inspect a project, make one revision-checked bulk edit, validate it, start a render, poll an explicit job handle, and analyze the result. The server uses the official Apache-2.0 `ModelContextProtocol` C# SDK 2.0.0 over local stdio.

## Start the server

```powershell
dotnet run --project src\MusicMcp.Server --configuration Release --no-build -- `
  --ProjectRoot C:\path\to\MusicMCP `
  --FluidSynth C:\ProgramData\chocolatey\bin\fluidsynth.exe `
  --Ffmpeg C:\path\to\ffmpeg.exe
```

`--Ffmpeg` is optional. Each tool path is relative to `--ProjectRoot`; absolute paths and `..` escapes are rejected. The same values can be supplied through `MUSICMCP_PROJECT_ROOT`, `MUSICMCP_FLUIDSYNTH`, and `MUSICMCP_FFMPEG`.

## Agent-oriented surface

| Tool | Purpose |
| --- | --- |
| `ProjectCreate` | Create a minimal valid project without overwriting an existing file. |
| `ProjectInspect` | Return revision, diagnostics, structure, and at most 2,000 selected events. |
| `ProjectValidate` | Validate after direct JSON edits, optionally including render readiness. |
| `ProjectApply` | Atomically apply a batch of tempo, pattern, track, mixer, or section operations. |
| `MusicWrite` | Append or replace all explicit notes and drum hits in one pattern. |
| `ChordWrite` | Materialize a chord progression as explicit notes with deterministic voicing. |
| `MusicTransform` | Transform a whole pattern or selection with quantize, inversion, transpose, seeded humanization, scaling, and repetition. |
| `CatalogSearch` | Inspect declared assets, hashes, metadata, sources, and licenses. |
| `InstrumentCatalog` | List renderer backends, built-in presets, parameters, asset requirements, and determinism labels. |
| `MidiInspect` | Inspect selectable MIDI track/channel streams plus tempo and meter metadata. |
| `MidiImport` | Import one selected MIDI note stream into a pattern with source hashing and revision checking. |
| `MidiExport` | Compile and write a new MIDI file inside the workspace. |
| `RenderStart` | Start a render for an exact composition revision and return a job ID. |
| `RenderGet` | Poll or wait up to 30 seconds for a persistent job. |
| `RenderCancel` | Request cancellation of a live job. |
| `AudioAnalyze` | Measure objective audio characteristics and optional FFmpeg loudness. |

The server also publishes `musicmcp://server/info` and the `musicmcp://project/{ProjectPath}/summary` resource template.

## Example interaction

First call `ProjectInspect`:

```json
{
  "ProjectPath": "examples/Phase2/Project.json",
  "PatternId": "Pattern.Keys",
  "MaximumEvents": 64
}
```

Use the returned `Revision` for a bulk transform. Tool methods with complex input have one `Request` object:

```json
{
  "Request": {
    "ProjectPath": "examples/Phase2/Project.json",
    "ExpectedRevision": "31abad94ffac20d4b7a9d43477e7990f3b95bf04028d585825a5449828b39137",
    "PatternId": "Pattern.Keys",
    "TransposeSemitones": 12,
    "VelocityScale": 0.9,
    "DryRun": true
  }
}
```

`DryRun` returns the prospective revision and diagnostics but never writes. To render, inspect again after any committed change and pass its new revision:

```json
{
  "Request": {
    "ProjectPath": "examples/Phase2/Project.json",
    "ExpectedRevision": "CURRENT_REVISION",
    "ProfileId": "Profile.Preview",
    "SectionId": "Section.Chorus",
    "ExportFlac": false,
    "AnalyzeLoudness": false
  }
}
```

Poll with the returned handle:

```json
{
  "JobId": "Render.20260812040112.13a4c12e624d4636b8b1fbacfbf14aba",
  "WaitMilliseconds": 30000
}
```

Completed jobs point to an immutable directory under the project’s `Renders` folder. Job records live under `.musicmcp/Jobs`, are intentionally ignored by Git, and are marked failed on startup if a previous server exited mid-render.

## Safety and consistency

- All input/output paths are canonicalized beneath one configured root.
- Project creation and MIDI export refuse to overwrite existing files; render directories are unique and immutable.
- Every project mutation validates before commit and replaces the JSON from a same-directory temporary file.
- Mutations and render starts require an exact composition hash, preventing lost updates.
- The renderer checks the expected revision against the exact project bytes it loaded, closing the check/load race.
- Tool failures expose sanitized, actionable messages while replacing the absolute workspace path with `<ProjectRoot>`.
- Inspection event counts and render-job waits are bounded.
- MCP stdout carries protocol messages only; diagnostic logs go to stderr.
- Audio analysis reports measurable properties, not a claim that the music is aesthetically good.

## Verification

```powershell
dotnet build MusicMCP.slnx --configuration Release --no-restore
dotnet run --project tests\MusicMcp.Tests --configuration Release --no-build --no-restore
dotnet run --project tests\MusicMcp.McpSmoke --configuration Release --no-build --no-restore -- "$PWD"
dotnet run --project tests\MusicMcp.McpSmoke --configuration Release --no-build --no-restore -- "$PWD" --Render
```

The smoke client uses the official SDK to start the server as a child process, discover tools/resources, read a resource, exercise a revisioned chord/transform/MIDI workflow, and optionally complete an actual FluidSynth render job through MCP.

## Deliberately deferred

The subsequent musical-capability milestone implemented bounded MIDI note import, deterministic chord materialization, selection-based transformations, quantization, and seeded humanization. Sample import/copying, generic JSON Patch, HTTP transport, authentication, and plugin hosting remain explicit later milestones. Direct project-file editing plus `ProjectValidate` is the intended escape hatch for schema features not covered by the coarse operations.
