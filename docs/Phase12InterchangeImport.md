# Phase 12: Bounded interchange import

`InterchangeImportInspect` and `InterchangeImport` accept project-root-contained MusicXML or DAWproject files. Inspection returns the source SHA-256, counts, format version, and aggregated conversion losses. Import creates one new canonical project atomically and never overwrites an existing file. Generated project IDs are derived from source content, so repeated imports are stable.

MusicXML import supports `score-partwise`, parts, pitched notes, voices/chords, rational timing, velocity, selected articulations, and the first tempo and meter. DAWproject import supports version 1.x beat-based note tracks plus the first tempo and meter. Both bind imported instruments to the asset-free deterministic `BuiltinSynth/Init` preset.

Security bounds include DTD/entity prohibition, a 16 MiB XML limit, 256 tracks, one million notes, a 256 MiB archive limit, 4,096 ZIP entries, 512 MiB expanded data, a 200:1 per-entry compression-ratio limit, duplicate-name rejection, and traversal-name rejection. DAWproject audio extraction, devices, detailed mix state, notation layout, and complete automation maps remain explicit losses rather than silent guesses.
