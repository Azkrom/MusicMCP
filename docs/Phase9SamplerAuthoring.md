# Sampler-authoring and SFZ-ingest milestone

Status: implemented

Phase 9 closes the gap between having a capable `LayeredSampler` renderer and authoring its maps efficiently. Agents can inspect declared WAVs, generate many deterministic zones in one mutation, inspect untrusted SFZ input, and atomically import a documented SFZ subset. Imported projects still contain ordinary schema 0.3 assets, parameters, and zones; rendering has no dependency on the original SFZ file.

## MCP tools

| Tool | Purpose | Mutation behavior |
| --- | --- | --- |
| `AudioAssetInspect` | Return exact WAV format, frame count, duration, streamed SHA-256, declared-hash status, and optional objective signal analysis. | Read-only; at most 256 metadata results or 16 signal analyses of at most 600 seconds each. |
| `SamplerMapGenerate` | Create up to 1,024 zones from declared audio assets. Missing key ranges can be divided at deterministic neighboring-root midpoints. | `Replace` or `Merge`; optimistic revision, validation, atomic write, and `DryRun` support. |
| `SfzInspect` | Preview parsed regions, mappings, warnings, and source hash without editing the project. | Read-only and bounded to at most 1,024 returned regions. |
| `SfzImport` | Materialize SFZ regions as content-hashed project assets plus a `LayeredSampler` binding. | `Replace` or `Merge`; optimistic revision, validation, atomic write, and `DryRun` support. |

`AudioAssetInspect` and `SfzInspect` also have CLI equivalents. Mutations remain MCP-first because the tool call carries a project revision and returns structured validation diagnostics.

## Deterministic bulk ranges

`SamplerMapGenerate` groups sources by articulation, velocity range, and round-robin group. Within each group it sorts distinct MIDI root notes and divides missing key ranges at integer midpoints. For roots C3 and C4, for example, C3 ends at F#3 and C4 begins at G3. Explicit low or high pitches override only that side of the generated range. Input order controls stable default IDs (`Zone.Generated.0001`, and so on), while range calculation is root-order based.

The mutation requires every `AssetRef` to name a declared `Audio` asset and every target profile/palette entry to exist. It upgrades the document boundary to schema 0.3 and replaces only the selected render binding; tracks and composition events remain renderer-neutral.

## Supported SFZ subset

The parser supports `<control>`, `<global>`, `<group>`, and `<region>` inheritance and these opcodes:

- paths: `default_path`, `sample`;
- key and velocity: `key`, `lokey`, `hikey`, `pitch_keycenter`, `lovel`, `hivel`;
- articulation: `musicmcp_articulation` and `sw_label`;
- sequencing: `seq_length`, `seq_position`;
- choking: `group`, `off_by`;
- playback: `loop_mode`, `loop_start`, `loop_end`, `offset`, `end`;
- per-zone controls: `volume`, `tune`, `pan`; and
- global envelope projection: `ampeg_attack`, `ampeg_decay`, `ampeg_sustain`, `ampeg_release`.

Pitch values may be MIDI integers or scientific pitch names such as `C4`. SFZ inclusive `end` and `loop_end` offsets become MusicMCP exclusive ends. `volume` remains dB, `tune` remains cents, SFZ pan -100..100 becomes -1..1, envelope seconds become milliseconds, and sustain percentage becomes 0..1. Enclosing `<group>` identity provides a stable round-robin group even when no numeric `group` opcode exists.

Unknown opcodes produce bounded warnings. Differing per-region envelope values warn and project the first value to the current sampler's global envelope. `off_by` is represented as a symmetric choke group and reports that SFZ trigger/release nuances are not preserved.

## Security and resource boundaries

- The SFZ file must be at most 2 MiB and contain at most 1,024 regions.
- SFZ and sample paths are relative to the project file's directory, not the server process directory.
- Includes, macros, and block comments are rejected; the parser never opens paths named by directives.
- Only existing RIFF WAV sample files are accepted in this phase.
- All paths pass through the centralized filesystem boundary, which rejects absolute paths, traversal, symbolic links, junctions, and reparse points.
- SFZ and WAV contents are streamed through SHA-256 and rechecked around inspection to detect changes during import.
- Imported asset IDs use the first 12 hexadecimal characters of the sample SHA-256 under a caller-selected prefix. Existing identical project paths are reused; ID/path/hash collisions fail explicitly.
- Tool results, warnings, selected asset lists, and optional full-file analysis workloads are bounded.

SFZ is treated only as an ingest format. The project JSON remains the canonical, reviewable composition and rendering representation.

## Example MCP interactions

Inspect a map before importing it:

```json
{
  "Request": {
    "ProjectPath": "examples/LayeredSampler/Project.json",
    "SfzPath": "Instrument.sfz",
    "MaximumRegions": 64
  }
}
```

Import against the exact inspected project revision:

```json
{
  "Request": {
    "ProjectPath": "Song/Project.json",
    "ExpectedRevision": "<revision from ProjectInspect>",
    "SfzPath": "Assets/Instruments/Piano.sfz",
    "ProfileId": "Profile.Preview",
    "PaletteRef": "Palette.Piano",
    "Mode": "Replace",
    "DryRun": false
  }
}
```

Generate a map directly without SFZ:

```json
{
  "Request": {
    "ProjectPath": "Song/Project.json",
    "ExpectedRevision": "<revision>",
    "ProfileId": "Profile.Preview",
    "PaletteRef": "Palette.Keys",
    "AutoKeyRanges": true,
    "Mode": "Replace",
    "Sources": [
      { "AssetRef": "Asset.Keys.C3", "RootPitch": "C3" },
      { "AssetRef": "Asset.Keys.C4", "RootPitch": "C4" }
    ]
  }
}
```

The runnable inspection fixture is [the layered-sampler SFZ](../examples/LayeredSampler/Instrument.sfz).

## Verification

- 25/25 unit and integration tests pass.
- Tests cover exact WAV metadata, optional streamed signal analysis, deterministic neighboring-root ranges, bounded SFZ inspection, inherited envelope projection, enclosing-group round robin, existing-asset reuse, render-ready validation, traversal rejection, and include rejection.
- The stdio smoke test discovers 22 MCP tools and exercises both `AudioAssetInspect` and `SfzInspect` through the real server.
- Release builds complete with zero warnings. Build servers are shut down after verification so repeated builds do not accumulate retained `dotnet` worker processes.

## Deliberate limits and next boundary

This is not a complete SFZ 1/2 implementation. Curves, filters, modulators, keyswitch ranges, release samples, multiple loop modes, conditional opcodes, and extension directives are intentionally not approximated silently. FLAC samples and high-quality resampling are also deferred.

Renderer-neutral MusicXML and DAWproject export is implemented in [Phase10Interchange.md](Phase10Interchange.md). A separate audio-quality milestone can now add band-limited resampling and loop crossfades without changing composition files.
