# Phase 14C: Isolated CLAP discovery, description, and instrument rendering

Phase 14B froze the plugin boundary. Phase 14C exercises that boundary with approved CLAP class instantiation and offline instrument rendering without coupling song data to a plugin file path or worker implementation.

CLAP instrument processing is now enabled for one compiled project track at a time. VST3 enumeration, plugin effects, routing into the complete mixer graph, and project-schema plugin bindings remain later work.

The current minimal host extension surface exposes CLAP thread checking. Plugins that require host GUI, timers, file-descriptor integration, thread pools, or proprietary activation workflows may reject initialization or remain unsuitable for headless rendering.

## Current capabilities

`PluginInspect` remains a static, workspace-contained binary inspection tool. It does not load plugin code.

`PluginScanModule` performs real CLAP factory discovery. It:

- accepts a plugin-root ID configured by the server and a path relative to that root;
- rejects absolute paths, traversal, alternate data streams, and symlink, junction, or reparse-point escapes;
- streams the module SHA-256 before launch and verifies it again after the worker exits;
- starts one disposable worker process for one scan request;
- loads the CLAP module with hardened Windows DLL search flags;
- calls `clap_entry.init`, obtains `clap.plugin-factory`, and enumerates all descriptors;
- returns stable plugin IDs, metadata, feature tags, CLAP ABI versions, and canonical descriptor hashes;
- applies a 1 GiB process-memory limit, a one-process Windows job limit, kill-on-close, bounded IPC, and a hard deadline;
- records successful machine-local module resolution in `.musicmcp/PluginLocations.local.json`.

The production worker is implemented with a small managed ABI bridge in the disposable process. The wire contracts have no dependency on that implementation, so a native C++ worker can replace it without changing MCP requests, lock files, or song projects.

`PluginDescribe` instantiates one exactly approved CLAP class and reports plain-value parameter metadata, current/display values, audio and note ports, opaque state support, latency, tail, and offline-render capability. An optional project-relative output captures the default opaque state atomically.

`PluginTrackRender` compiles all notes on one project track into canonical sample-indexed CLAP note events. It restores an optional hash-pinned state, applies up to 256 explicit plain-value parameter overrides, supplies tempo and meter transport, processes fixed blocks, rejects non-finite output, compensates reported latency, renders a bounded tail, and atomically publishes a 32-bit float WAV with provenance.

## Configuration

Configure the trusted worker and one or more approved roots:

```powershell
dotnet .\Server\MusicMcp.Server.dll `
  --ProjectRoot C:\MusicProjects `
  --PluginWorker .\PluginWorker\MusicMcp.PluginWorker.dll `
  --PluginRoots "Clap=C:\Program Files\Common Files\CLAP;UserClap=C:\Audio\CLAP"
```

The equivalent environment variable is `MUSICMCP_PLUGIN_ROOTS`. Entries use `Id=AbsolutePath` and semicolons. Projects cannot add or widen plugin roots.

Call `PluginHostCapabilities` first. It reports configured root IDs, enabled scan formats, security guarantees, and remaining limits. A scan request then looks like:

```json
{
  "PluginRootId": "Clap",
  "ModulePath": "Surge XT.clap",
  "Format": "Clap",
  "ExpectedSha256": null,
  "TimeoutMilliseconds": 10000
}
```

`Format` currently accepts `Clap` for dynamic scans. Static inspection accepts `Clap` and `Vst3`. The VST3 resolver already understands a direct module or the platform-specific `Contents/x86_64-win`, `Contents/arm64-win`, `Contents/x86_64-linux`, `Contents/aarch64-linux`, or `Contents/MacOS` bundle layout, but VST3 factory enumeration remains disabled until the VST3 SDK bridge is implemented.

## Identity and approval

Discovery never grants render approval. The identity chain is:

```text
Project plugin identity
    -> format + stable plugin/class ID
    -> approved module SHA-256
    -> platform + architecture
    -> canonical descriptor SHA-256
```

The tracked `PluginDependencies.lock.json` stores approvals. A minimal CLAP entry is:

```json
{
  "ProtocolVersion": 1,
  "Plugins": [
    {
      "Identity": {
        "Format": "Clap",
        "PluginId": "com.vendor.instrument",
        "ClassId": null
      },
      "Module": {
        "ModuleSha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
        "DescriptorSha256": "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789",
        "Platform": "Windows",
        "Architecture": "X64"
      },
      "Version": "1.2.3"
    }
  ]
}
```

The untracked `.musicmcp/PluginLocations.local.json` maps an approved module hash to its last resolved local path. Paths are machine state, not portable project identity.

## Render protocol and execution

`MusicMcp.PluginProtocol` defines and dispatches separate envelopes for `ScanModule`, `DescribePlugin`, and `RenderInstrument`. The render contract includes:

- format, plugin/class identity, module and descriptor hashes, platform, and architecture;
- sample rate, block size, seed, state-asset identity, and state hash;
- parameter metadata with explicit `Plain` or `Normalized` value encoding;
- separate sample-indexed transport points;
- structured failure categories;
- reported latency and reported, observed, and rendered tail lengths;
- determinism and worker-protocol provenance.

The binary event stream uses an absolute `Frame` (`uint64`), stable `Sequence` (`uint32`), `Type` (`uint16`), `Flags` (`uint16`), payload size (`uint32`), and bounded payload. Canonical same-frame order is note termination, parameter changes, note initiation, then other events. This prevents ambiguous note-off/note-on and automation ordering.

Typical agent workflow:

```text
PluginScanModule
    -> review identities and hashes
    -> add deliberate PluginDependencies.lock.json approval
    -> PluginDescribe, optionally capture state
    -> PluginTrackRender using exact project revision and track ID
    -> inspect WAV and provenance
```

Latency compensation currently occurs in the standalone track-render adapter by discarding the plugin's reported leading latency. Full multi-track delay compensation belongs in the mixer graph when plugin bindings are added to the project schema.

## Test fixture

`tests/fixtures/ClapProbe` compiles a deterministic Windows x64 CLAP synthesizer during integration testing. It exposes gain metadata, opaque state, stereo and note ports, offline mode, 32 samples of latency, and a 128-sample release tail. Adversarial variants hang, crash, or emit NaN audio. Tests cover lifecycle cleanup, state capture/restore, parameter override, latency compensation, tail accounting, non-finite output rejection, event ordering, hash mismatch, traversal rejection, location mapping, and exact approval.

## Explicit security limits

This is a strong process boundary, not a complete OS sandbox. On Windows x64 it provides a disposable process, restricted job, memory and child-process limits, hard deadline, minimal environment, isolated working directory, bounded output, DLL-search hardening, and project/plugin-root containment. It does not yet block network access or every filesystem write that plugin code may attempt. Only scan, describe, or render plugins the user trusts enough to execute under those disclosed limits.

The design follows the official [CLAP ABI repository](https://github.com/free-audio/clap) and Steinberg's [VST module architecture](https://steinbergmedia.github.io/vst3_dev_portal/pages/Technical%2BDocumentation/VST%2BModule%2BArchitecture/Index.html) and [VST3 bundle format](https://steinbergmedia.github.io/vst3_dev_portal/pages/Technical%2BDocumentation/Locations%2BFormat/Plugin%2BFormat.html).
