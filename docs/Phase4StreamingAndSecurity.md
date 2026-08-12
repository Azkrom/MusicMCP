# Streaming and filesystem-hardening milestone

This milestone removes the whole-song-buffer execution path from production rendering without changing the project model or `RenderPlan`.

## Render execution

`RenderService` now assembles `IAudioBlockSource` objects and passes them to `StreamingMixer`. For each configured block, the mixer:

1. reads or synthesizes the source block;
2. runs stateful track inserts;
3. applies pre-fader sends, volume/pan automation, and post-fader sends;
4. routes through buses in topological order;
5. runs stateful bus effects; and
6. writes aligned track stems, bus stems, and the master through `StreamingWavWriter`.

Filter histories, compressor envelopes, delay lines, reverb lines, limiter gain, automation cursors, and dither RNG state persist across blocks. A regression test renders the same graph with 257- and 512-frame blocks and requires byte-identical 24-bit WAV files.

FluidSynth remains an isolated external renderer. Its per-track raw WAV files are consumed from disk in blocks and deleted after mixing; they are no longer loaded into managed whole-song arrays. Sample clips are read, resampled, faded, and placed on demand. Analysis uses bounded multi-pass WAV reads, including FFT and onset passes.

The old `StereoMixer`, buffered WAV helpers, and buffered analyzer overload remain only as compatibility/test utilities. The application, CLI, and MCP server use the streaming path.

## Resource behavior

The estimated render working set depends on block size, bus buffers, and effect state, not duration. The 16-track, three-minute benchmark currently estimates about 8 MiB of managed streaming working storage; its 24-bit master and stem artifacts still require about 850 MiB on disk. RIFF WAV outputs remain limited to less than 4 GiB per file.

## Filesystem boundary

`WorkspaceFileSystem` is the single path-containment implementation used by project operations, render assets, validation, and catalog inspection. It:

- requires project-controlled paths to be relative;
- canonicalizes and checks lexical containment;
- walks existing path segments and rejects symbolic links, junctions, and all other reparse points;
- supports revalidation immediately before sensitive reads, writes, and atomic moves; and
- prevents independent services from maintaining subtly different prefix checks.

This intentionally conservative policy rejects even a link whose target is inside the workspace. It is easier to audit and avoids platform-specific link-resolution races. It narrows time-of-check/time-of-use exposure through revalidation, though filesystem mutation by another privileged process cannot be made fully race-free with ordinary path-based .NET APIs.

SHA-256 calculation for SoundFonts, samples, executables, and outputs now operates on streams. Project JSON is still read as one bounded document because canonical parsing and composition hashing require the complete structured document.

## Verification

- solution build: zero warnings and errors;
- unit/integration harness: 16/16 passing;
- block-size determinism and master/stem/bus alignment covered;
- buffered and streaming analysis metrics compared;
- duration-independent resource estimate covered;
- traversal and reparse-point rejection covered (link creation is skipped on hosts that prohibit it);
- two real Phase2 FluidSynth renders produced the same master SHA-256.
