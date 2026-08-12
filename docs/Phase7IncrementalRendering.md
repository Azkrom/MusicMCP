# Incremental rendering and immutable-snapshot milestone

Status: implemented

Phase 7 adds a project-local, content-addressed cache at `.musicmcp/Cache/Instrument` and places an exact `ProjectSnapshot.json` in every immutable render output. The cache sits between renderer sessions and the streaming mixer. It stores renderer output as stereo 32-bit-float WAV, so cached and uncached paths feed identical samples into track inserts, faders, sends, buses, and the master.

## Cache boundary

An entry represents the dry instrument source for one compiled track. Its SHA-256 key covers:

- cache format version;
- framework, operating-system, and process-architecture identity for pinned-runtime determinism;
- renderer assembly version and binary SHA-256;
- external renderer version and executable SHA-256, when present;
- determinism classification;
- sample rate, project seed, PPQ, song length, tempo map, and meter map;
- track identity, kind, render binding, normalized parameters, and drum map;
- all compiled note IDs, pitches, velocities, tick/sample positions, and durations;
- effective renderer-parameter provenance; and
- IDs and actual SHA-256 values of renderer assets such as SoundFonts.

Track volume, pan, inserts, sends, bus processing, output bit depth, render block size, and selected preview range are deliberately excluded. Those operations occur downstream, so mixer-only edits and section previews reuse cached synthesis. A note, preset, seed, tempo, renderer binary, executable, or asset-content change produces a different key.

Sample/audio-clip playback is already inexpensive and block-streamed, so Phase 7 caches instrument rendering only. A later chunk graph can add sample decoding and post-effect nodes without changing the project schema.

## Publication and integrity

The first process for a key acquires an exclusive per-key file lock. It renders into uniquely named temporary files, streams blocks to float WAV, hashes the completed audio, and publishes audio before metadata. Waiters recheck the entry after acquiring the lock, which gives a single render per key across concurrent jobs in one or multiple processes.

Cache hits verify the audio SHA-256 and WAV dimensions before use. Incomplete or corrupt derived entries are discarded and rebuilt. Cache paths are derived only from validated 64-character hashes. Cache traversal uses the same hardened workspace filesystem rules as project and asset access and rejects reparse-point shards or files.

Entries are immutable after publication. `CacheInspect` reports bounded keys, backends, track IDs, sizes, creation timestamps, hashes, integrity state, and full entry/byte totals. `CachePrune` removes oldest derived entries until a size target is met; it defaults to `DryRun: true`, bounds its returned key list, locks each selected key, and never targets project sources or render outputs.

## Render snapshots and manifests

Every render output contains `ProjectSnapshot.json`, copied byte-for-byte from the project data loaded for that job. `RenderManifest.json` records the snapshot path and SHA-256, which equals `ProjectFileSha256`, while `ProjectHash` remains the normalized composition revision used for optimistic concurrency.

The manifest now also records:

- per-track `Hit`, `Miss`, or `Bypassed` cache status;
- cache keys and cached-audio hashes;
- hit/miss/bypass totals; and
- each renderer implementation binary SHA-256 in addition to its version and effective parameter hash.

Use `CacheMode: "Bypass"` on `RenderStart`, or `--NoCache` on the CLI, for a diagnostic uncached render. The default is `Use`.

## Verification

- 23 unit/integration tests cover cache single-flight behavior, renderer-binary and asset invalidation, note-level invalidation, mixer-only reuse, exact source snapshots, and dry-run/actual pruning.
- A three-track built-in project produces three misses on its first render and three hits on its second.
- A mixer-only change reuses all three entries while changing the master output.
- A one-note velocity change invalidates only the affected track.
- The full release build, formatter check, and 18-tool MCP stdio smoke test pass.

## Next capability boundary

Renderer-neutral articulations and a deterministic layered sampler are implemented in [Phase8LayeredSampler.md](Phase8LayeredSampler.md). Their zone maps, parameters, renderer implementation, runtime, and sample hashes flow through the Phase 7 cache-key boundary.
