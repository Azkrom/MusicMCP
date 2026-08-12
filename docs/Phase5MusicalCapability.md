# Musical-capability milestone

Status: implemented roadmap Phase 3 vertical slice

This milestone expands the agent’s musical vocabulary without changing project schema 0.1 or introducing hidden generative behavior. Chords and imported MIDI become explicit `NoteEvents`; subsequent validation, compilation, MIDI export, rendering, and hashing use those notes normally.

## New MCP tools

### `ChordWrite`

`ChordWrite` accepts 1–1000 chord symbols in one revision-checked call. Supported qualities are major, minor, diminished, augmented, sus2, sus4, 6, minor 6, dominant 7, major 7, minor 7, diminished 7, half-diminished, add9, minor add9, dominant 9, major 9, and minor 9. Sharps, flats, slash bass, inversion, 2–6 voices, MIDI range, close/open spread, and deterministic voice leading are supported.

```json
{
  "Request": {
    "ProjectPath": "Songs/Demo/Project.json",
    "ExpectedRevision": "<revision>",
    "PatternId": "Pattern.Chorus.Chords",
    "Mode": "ReplaceRange",
    "Chords": [
      { "Id": "Chord.1", "Symbol": "Cmaj7", "OffsetQ": "0", "DurationQ": "1", "Velocity": 82 },
      { "Id": "Chord.2", "Symbol": "Am7", "OffsetQ": "1", "DurationQ": "1", "Velocity": 80 },
      { "Id": "Chord.3", "Symbol": "Dm7", "OffsetQ": "2", "DurationQ": "1", "Velocity": 80 },
      { "Id": "Chord.4", "Symbol": "G7/B", "OffsetQ": "3", "DurationQ": "1", "Velocity": 84 }
    ],
    "Voicing": {
      "LowestMidiNote": 48,
      "HighestMidiNote": 76,
      "VoiceCount": 4,
      "Inversion": 0,
      "Spread": "Close",
      "VoiceLeading": true
    }
  }
}
```

Modes are `Append`, `ReplaceAll`, and `ReplaceRange`. Range replacement removes existing notes that overlap the progression’s exact rational-time span. Generated IDs use `<ChordId>.Voice.<N>`, making their origin inspectable without adding renderer-time chord expansion.

### `MusicTransform`

The existing transform tool now supports an exact rational-time selection and a deterministic pipeline:

1. optional pitch inversion around a scientific pitch;
2. semitone transposition;
3. full-strength rational-grid quantization with ties-to-even;
4. seeded per-event timing and velocity humanization;
5. velocity scaling; and
6. bounded repetition with stable `.Repeat.<N>` IDs and optional pattern extension.

Random offsets are derived from `SHA-256(Seed, EventId, Field)`. Results therefore do not depend on event enumeration order and identical calls against identical revisions produce identical project content.

```json
{
  "Request": {
    "ProjectPath": "Songs/Demo/Project.json",
    "ExpectedRevision": "<revision>",
    "PatternId": "Pattern.Bass",
    "StartQ": "4",
    "EndQ": "8",
    "QuantizeGridQ": "1/16",
    "TransposeSemitones": -12,
    "VelocityScale": 0.94,
    "HumanizeTicks": 5,
    "HumanizeVelocity": 3,
    "Seed": 73129,
    "RepeatCount": 2,
    "RepeatEveryQ": "4",
    "ExtendPattern": true
  }
}
```

### `MidiInspect` and `MidiImport`

`MidiInspect` reports physical track index, track name, channel, drum-channel status, note count/range, first program, PPQ, tempo events, and meter events. An agent uses the returned explicit track/channel pair with `MidiImport`; ambiguous selection is rejected instead of guessed.

`MidiImport` imports one stream into one existing pattern in `Append` or `ReplaceAll` mode. Pitch, start, duration, and velocity are converted exactly from source ticks to rational quarter notes. The result includes the source SHA-256 and can expand the pattern to the required duration.

The initial importer intentionally does not merge tempo, meter, controllers, program changes, pitch bend, lyrics, or markers. It returns that omission as a warning. Files must be inside the MCP workspace, cannot cross links/reparse points, are limited to 64 MiB and one million events, and a single import is limited to 100,000 notes. SMPTE time division is rejected.

## CLI

```powershell
dotnet run --project src/MusicMcp.Cli -- InspectMidi path\to\Song.mid
```

Mutation stays on the revision-aware MCP surface; direct project editing plus `ProjectValidate` remains available.

## Verification

- 19/19 unit and integration tests pass.
- Chord voicing is deterministic and range-bounded, including slash bass.
- Selected transforms preserve unselected events and reproduce seeded results exactly.
- Exported Phase1 MIDI round-trips all supported note fields with zero tick loss.
- The MCP smoke scenario creates a project, writes chords, transforms them, exports/inspects MIDI, and imports a selected stream through stdio.

## Still deferred within roadmap Phase 3

- wavetable oscillators and deeper synth modulation;
- MusicXML and DAWproject export prototypes.

Incremental render caching was subsequently implemented in [Phase7IncrementalRendering.md](Phase7IncrementalRendering.md), and logical articulations plus velocity-layer/round-robin sample instruments were implemented in [Phase8LayeredSampler.md](Phase8LayeredSampler.md).

Those are separate capability boundaries and should not be bundled into chord or MIDI semantics.
