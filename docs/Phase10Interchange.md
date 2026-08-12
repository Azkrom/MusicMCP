# Renderer-neutral interchange milestone

Status: implemented

Phase 10 adds deterministic MusicXML 4.0 and DAWproject 1.0 export without changing the canonical MusicMCP project format. Both exporters consume the compiled arrangement rather than backend-specific render state, and every conversion returns an aggregated machine-readable loss report.

The implementation follows the official formats: MusicXML uses a `score-partwise` document with a required part list and divisions per quarter; DAWproject uses a ZIP container containing UTF-8 `project.xml` and `metadata.xml`. See the [MusicXML 4.0 structure tutorial](https://www.w3.org/2021/06/musicxml40/tutorial/structure-of-musicxml-files/), [MusicXML divisions reference](https://www.w3.org/2021/06/musicxml40/musicxml-reference/elements/divisions/), and [official DAWproject repository and schemas](https://github.com/bitwig/dawproject).

## Agent API

`InterchangeCapabilities` is read-only and reports supported format names, extensions, versions, preserved concepts, and known limits. Agents should call it when choosing a handoff format instead of guessing what an exporter carries.

`InterchangeExport` takes:

- `ProjectPath` and exact `ExpectedRevision`;
- `OutputPath`, contained by the configured project root;
- `Format`: `MusicXml` or `DawProject`; and
- an optional render `ProfileId`, which resolves drum maps and the compiled arrangement.

The operation never overwrites an existing file. It exports to a unique workspace-contained temporary path, revalidates the project revision, publishes atomically, and returns output SHA-256, byte size, included files, event counts, and losses. A changed project, stale revision, path escape, reparse-point crossing, or output collision fails explicitly.

## MusicXML 4.0

The `.musicxml` exporter produces a deterministic uncompressed partwise score:

- one part for each instrument or drum track;
- exact project PPQ as MusicXML divisions;
- compiled notes after clip expansion, repetition, and transpose;
- stable greedy voice allocation for polyphony;
- rests/forwards and backups for voice timing;
- notes split and tied across measure boundaries;
- tempo directions with playback `sound` values;
- time signatures, treble/bass/percussion clefs, velocity, and track names;
- `Staccato`, `Accent`, `Tenuto`, and `Marcato` notation mappings; and
- sections and project markers as rehearsal directions.

MusicXML is notation-oriented. Audio clips, routing, effects, automation, renderer state, reusable-pattern identity, and semantic drum sound names cannot be faithfully represented by this slice and appear in the loss report. Unknown logical articulations are counted by track rather than silently treated as standard notation.

## DAWproject 1.0

The `.dawproject` exporter writes a deterministic archive containing:

- `project.xml`;
- `metadata.xml`;
- `musicmcp-loss-report.json`; and
- content-addressed arranged WAV assets under `audio/`.

Project XML preserves note and audio tracks, explicit compiled notes, arranged audio clips, clip source offsets/fades, track and bus channels, output destinations, pre/post sends, linear volume, normalized pan, volume/pan automation, tempo/meter automation, and section/marker starts. Audio timelines use seconds so tempo changes do not move media; note and musical metadata timelines use beats.

Archive entries are ordinally sorted and carry the fixed ZIP epoch timestamp, making repeated exports of unchanged inputs byte-identical. Media is streamed into the archive while hashing; a sample that changes during packaging aborts the export. Only assets used by arranged audio clips are embedded.

The embedded loss report records deliberate conversions. Reusable patterns are flattened, renderer bindings and logical articulations are omitted, section extents are reduced to start markers, and MusicMCP insert effects are not yet mapped to DAWproject generic devices. Per-clip gain is reported when nonzero. These are interoperability facts, not validation errors.

## Choosing a handoff

- Use MusicXML for notation, engraving, score review, and editing pitched musical material.
- Use DAWproject for transfer into a supporting DAW when tracks, audio, routing, automation, and arrangement context matter.
- Use MIDI when broad compatibility matters more than production structure.
- Use consolidated stems plus MIDI when exact sound and universal DAW compatibility matter most.

No interchange format becomes canonical. An imported or edited external file should eventually create a new explicit MusicMCP project revision rather than mutating hidden renderer state.

## Verification

- 26/26 unit and integration tests pass.
- MusicXML exports are byte-identical across repeated runs and are inspected for parts, notes, tempo, and loss reporting.
- DAWproject archives are byte-identical across repeated runs and are inspected for deterministic order/timestamps, required XML/report files, embedded media, notes, audio clips, sends, automation, and markers.
- Tests cover atomic publication, output hashes, stale revisions, overwrite rejection, workspace escapes, and temporary-file cleanup.
- The stdio smoke test discovers 24 tools and invokes both interchange capability discovery and revision-bound export.

## Next capability boundary

The next focused milestone should improve audio fidelity without altering project semantics: add a deterministic band-limited resampler, loop crossfades, and measurable aliasing/regression fixtures. Interchange import can follow as a separate trust-boundary project because external DAWproject/MusicXML packages require strict parser, archive, asset, and expansion limits.
