# Phase 15 design: playable VST3 instruments and project-integrated plugins

Status: **Implemented headless subset; real-plugin certification gate remains open**

Implementation outcome: protocol v2, complete-package fingerprints, schema 0.5 plugin bindings, state capture/restore, static parameters, semantic performance controls, standalone rendering, and normal `RenderStart` integration are implemented. The compatibility spike selected the SDK-backed C++ bridge described below. The implementation has passed the Steinberg SDK MDA fixture through scan, describe, state, standalone render, and a mixed project render. It remains opt-in until three independent real Windows x64 instruments reach `Certified` status.

Phase 15 makes approved VST3 instruments playable in headless renders and makes both VST3 and the existing CLAP host usable through normal project render profiles. It does not turn MusicMCP into a general DAW plugin host.

The first supported shape is deliberately narrow:

- one instrument class per track;
- no audio input bus required to be active;
- one main mono or stereo audio output;
- one main event input;
- optional audio inputs, secondary audio outputs, and secondary event buses allowed when they can remain inactive;
- 32-bit floating-point offline processing;
- notes, velocity, transport, static parameters, and common performance controllers;
- project-local, hash-pinned plugin state;
- Windows x64 first;
- no plugin editor window;
- no plugin effects in the MVP.

This is enough for piano, sampler, orchestral, bass, drum, and synthesizer instruments that support headless VST3 operation. It deliberately does not promise compatibility with plugins that require an editor, helper process, network licensing, a proprietary preset browser, unsupported bus layouts, or real-time device access.

## 1. Decision summary

The recommended design is:

1. Load a small Steinberg-SDK-backed C++ bridge only inside the existing disposable .NET plugin worker.
2. Keep the existing `ScanModule`, `DescribePlugin`, and `RenderInstrument` protocol operations and extend them to `Vst3`.
3. Bump the internal plugin protocol to version 2 for package identity, portable ports, state encoding, and controller events.
4. Store VST3 state as a standard `.vstpreset` asset containing component and controller state.
5. Add a format-neutral `Plugin` render binding to project schema 0.5.
6. Add a disk-backed `PluginInstrumentRenderer` so CLAP and VST3 participate in `RenderStart`, stems, caching, analysis, and manifests.
7. Extend existing automation lanes with renderer-neutral performance targets such as sustain and expression.
8. Gate the implementation behind a compatibility spike before building project-schema integration.

The official VST3 SDK is currently in the 3.8 line and is MIT licensed. The native bridge build pins the exact tested SDK revision. End users of a packaged release receive the compiled bridge beside the worker and do not need the SDK, CMake, or a compiler.

Primary references:

- [Official VST3 SDK](https://github.com/steinbergmedia/vst3sdk)
- [Official VST3 C API](https://github.com/steinbergmedia/vst3_c_api)
- [VST3 module loading](https://steinbergmedia.github.io/vst3_dev_portal/pages/Technical%2BDocumentation/VST%2BModule%2BArchitecture/Loading.html)
- [VST3 audio processor lifecycle](https://steinbergmedia.github.io/vst3_dev_portal/pages/Technical%2BDocumentation/Workflow%2BDiagrams/Audio%2BProcessor%2BCall%2BSequence.html)
- [VST3 persistence](https://steinbergmedia.github.io/vst3_dev_portal/pages/FAQ/Persistence.html)
- [VST3 preset format](https://steinbergmedia.github.io/vst3_dev_portal/pages/Technical%2BDocumentation/Locations%2BFormat/Preset%2BFormat.html)
- [VST3 bundle format](https://steinbergmedia.github.io/vst3_dev_portal/pages/Technical%2BDocumentation/Locations%2BFormat/Plugin%2BFormat.html)
- [VST3 test host and validator](https://steinbergmedia.github.io/vst3_dev_portal/pages/What%2Bis%2Bthe%2BVST%2B3%2BSDK/Plug-in%2BTest%2BHost.html)

## 2. Definition of done

Phase 15 is complete when a clean Windows x64 release can:

1. Scan a VST3 bundle from an explicitly approved root in a disposable worker.
2. Return stable processor class identities and deterministic descriptor/package hashes.
3. Require an exact approval in `PluginDependencies.lock.json` before instantiation or render.
4. Describe parameters, audio/event buses, state support, latency, tail, and offline-processing support.
5. Capture and restore a hash-pinned `.vstpreset` without opening a plugin editor.
6. Compile a MusicMCP instrument track into sample-indexed events.
7. Deliver notes, velocity, tempo, meter, position, sustain, expression, modulation, soft pedal, sostenuto, pitch bend, and channel pressure where the plugin exposes the required mapping.
8. Render finite mono or stereo audio with latency compensation and a bounded tail.
9. Use the same plugin from a `RenderProfile` through ordinary `RenderStart`.
10. Include the plugin track in the master, track stem, buses, cache, analysis, and render manifest.
11. Terminate and report hanging, crashing, over-memory, malformed, and non-finite plugins without corrupting an existing project or published render.
12. Pass the deterministic fixture suite and the initial real-plugin compatibility gate.

### 2.1 Compatibility classifications

Compatibility is not binary. Every real-plugin matrix entry has exactly one current classification:

| Classification | Meaning |
|---|---|
| `Certified` | Scan, describe, state capture/restore, note render, declared common controls, repeated renders, and worker cleanup all pass for an exact package hash and host version. |
| `Compatible` | Core scan, describe, and render succeed, but one or more optional capabilities are unavailable or unverified. The missing capabilities are listed explicitly. |
| `Unsupported` | The plugin predictably requires functionality outside the supported headless profile, such as an editor, helper process, required unsupported bus, unsupported sample format, or unavailable licensing workflow. |
| `Failed` | The plugin or host violates the expected contract, crashes, hangs, returns malformed data, produces non-finite output, or fails inconsistently. The exact failing stage is recorded and the package is quarantined from certification until investigated. |

Certification attaches to an exact plugin package hash, MusicMCP worker/protocol version, operating system, and architecture. Updating any of them creates a new matrix entry rather than silently inheriting certification.

## 3. Non-goals

The following are explicitly outside Phase 15:

- VST2, Audio Unit, LV2, or AAX;
- VST3 audio effects or sidechains;
- plugin editor windows;
- recording or low-latency live playback;
- multiple instrument outputs;
- multi-timbral routing;
- note-expression authoring beyond the existing canonical protocol reserve;
- plugin-generated MIDI or note output;
- arbitrary plugin-specific automation lanes;
- automatic downloading, installation, or licensing of plugins;
- redistributing third-party plugins or presets;
- claiming bit-identical output across operating systems, CPU architectures, plugin builds, or machines;
- bypassing copy protection or opening a plugin UI to automate activation.

## 4. Existing foundation

The following Phase 14 components are retained:

- `MusicMcp.PluginProtocol` request, response, event, state, failure, and provenance contracts;
- `PluginModuleResolver` approved-root containment and VST3 bundle resolution;
- `PluginDependencyStore` tracked approvals and machine-local location hints;
- `PluginInspectionService` MCP-facing orchestration;
- one disposable worker per scan, describe, or render operation;
- Windows job memory, process-count, timeout, and kill-on-close controls;
- module hashing before and after worker execution;
- binary, bounded event streams;
- state hashes and immutable output publication;
- latency compensation, bounded tails, peak reporting, and non-finite sample rejection;
- the format-neutral `IInstrumentRenderer` boundary;
- the disk-backed instrument cache and streaming mixer.

Phase 15 extends these boundaries rather than creating a parallel VST3 subsystem.

## 5. Runtime architecture

```mermaid
flowchart LR
    Agent["Codex through MCP"] --> Server["MusicMcp.Server"]
    Server --> Project["Project schema 0.5"]
    Server --> Hosting["Application hosting services"]
    Project --> Compiler["Project compiler"]
    Compiler --> Renderer["PluginInstrumentRenderer"]
    Renderer --> Hosting
    Hosting --> Worker["Disposable MusicMcp.PluginWorker"]
    Worker --> Adapter{"Format adapter"}
    Adapter --> Clap["Managed CLAP ABI host"]
    Adapter --> Vst3["Managed bridge loader"]
    Vst3 --> Native["Small official-SDK C++ bridge"]
    Native --> Plugin["Approved VST3 module"]
    Clap --> ClapPlugin["Approved CLAP module"]
    Worker --> TrackWav["Job-local float WAV"]
    TrackWav --> Cache["Instrument cache"]
    Cache --> Mixer["Streaming mixer"]
    Mixer --> Outputs["Master, stems, buses, manifest"]
```

Third-party plugin code remains outside the MCP server process. The worker still receives one bounded request on standard input, performs one operation, writes one bounded response, and exits.

## 6. SDK-backed native bridge decision

### 6.1 Implemented approach

`Vst3NativeHost.cs` dynamically loads `MusicMcp.Vst3Bridge` inside the disposable worker. The bridge uses Steinberg's official module, factory, provider, preset, event, parameter, and process-data helpers and exposes only three bounded C exports: scan, describe, and render.

This was selected during the spike because reproducing COM-style VST3 controller/component lifecycle and SDK helper behavior in handwritten managed ABI declarations added risk without reducing the security boundary. The bridge does not load in the MCP server. A plugin crash or hang still ends only the resource-limited worker operation.

Ordinary users do not compile native code. Release packages place the platform bridge beside `MusicMcp.PluginWorker`; maintainers build it from the pinned SDK revision. The public project format, protocol, approvals, renderer, and MCP surface remain independent of this implementation choice.

### 6.2 Format boundary

The worker dispatches by `PluginFormat`: CLAP stays managed, while VST3 uses the native bridge. Both consume the same versioned request, event, state, provenance, compatibility, and failure contracts. Replacing either adapter does not change project files or agent tools.

## 7. Project organization

The implementation keeps orchestration in the existing application assembly and isolates ABI code in the worker/native bridge:

```text
src/
  MusicMcp.PluginProtocol/
    PluginContracts.cs
    PluginEventCodec.cs
    PluginPackageFingerprint.cs
  MusicMcp.Application/
    PluginInspectionService.cs
    PluginInstrumentRenderer.cs
    PluginModuleResolver.cs
    PluginDependencyStore.cs
  MusicMcp.PluginWorker/
    Program.cs
    ClapPluginHost.cs
    Vst3NativeHost.cs
native/
  MusicMcp.Vst3Bridge/
    CMakeLists.txt
    Vst3Bridge.cpp
tests/fixtures/
  Vst3Probe/
docs/
  Phase15Vst3Instruments.md
  PluginCompatibility.md
third_party/
  vst3_c_api/
    LICENSE.txt
    REVISION.txt
```

Move worker launching, resolver logic, package hashing, approvals, and location lookup out of `PluginInspectionService` into `MusicMcp.PluginHosting`. Both the MCP tools and normal renderer then use exactly the same security and identity code.

## 8. Plugin protocol version 2

Increment `PluginProtocolVersion.Current` to `2`. Version 1 files fail with a clear migration diagnostic; they are not silently interpreted with new identity rules.

### 8.1 Package identity

A VST3 is a bundle containing a platform binary and resources. Hashing only the architecture binary is insufficient. Replace the single-file assumption with:

```csharp
public sealed record PluginPackageFingerprint(
    string ManifestFormat,
    string PackageSha256,
    string BinarySha256,
    string ManifestSha256,
    long TotalBytes,
    int FileCount);
```

For CLAP, `PackageSha256`, `BinarySha256`, and `ManifestSha256` describe its single file. For VST3, the package manifest contains every regular file below the bundle root, sorted by normalized ordinal relative path, with its size and streaming SHA-256.

Package hashing must:

- reject reparse points, links, alternate data streams, traversal, and case-colliding paths;
- stream every file rather than loading it into memory;
- cap entries at 16,384 and manifest bytes at 16 MiB;
- cap package bytes at a configurable default of 8 GiB;
- hash before worker launch and revalidate after worker exit;
- include `moduleinfo.json` and resources, not only the executable;
- return `ModuleChanged` when any package identity component changes.

The lock file stores both package and binary hashes plus `ManifestFormat` and `DescriptorFormat`. The local location file keys by the tuple of package-manifest format and package hash.

### 8.2 Versioned canonical hashes

Every canonical hash has an explicit format string and domain-separated input. Version 1 defines:

```text
DescriptorFormat = MusicMcpPluginDescriptorV1
Descriptor domain prefix = MusicMcp.PluginDescriptor\0V1\0

PackageManifestFormat = MusicMcpPluginPackageManifestV1
Package manifest domain prefix = MusicMcp.PluginPackageManifest\0V1\0
```

The domain prefix is encoded as UTF-8 and precedes the canonical payload bytes. Canonical payload fields, ordering, string normalization, numeric encoding, and omission rules are documented beside the serializer and covered by golden-byte tests. A `PluginDescriptorSnapshot` carries `DescriptorFormat`; `PluginPackageFingerprint` carries `ManifestFormat`.

Changing canonicalization creates a new format and hash domain. It never reuses `V1` with different bytes. Existing approvals then remain explainable and can be deliberately migrated by rescanning rather than appearing to refer to a mysteriously changed plugin.

The descriptor hash covers stable factory/class metadata discovered during `ScanModule`. Dynamic parameter values, state-dependent display strings, and restart observations are excluded. `DescribePlugin` produces a separately versioned capability snapshot hash for parameter, bus, state, and controller-mapping metadata.

### 8.3 Identity

For VST3:

- `PluginIdentity.Format` is `Vst3`;
- `PluginIdentity.PluginId` is the processor FUID encoded as 32 uppercase hexadecimal characters;
- `PluginIdentity.ClassId` contains the same canonical processor FUID for explicit compatibility with the current record;
- the controller FUID, when separate, is descriptive metadata and is included in the descriptor hash;
- the processor FUID is the stable render identity;
- class names and vendor strings are never treated as identity.

For CLAP, the current stable descriptor ID remains `PluginId` and `ClassId` remains null.

### 8.4 Portable port descriptors

Replace the numeric-only port ID with a format-neutral identifier and explicit index:

```csharp
public sealed record PluginPortDescriptor(
    string PortId,
    int Index,
    string Name,
    int ChannelCount,
    bool IsInput,
    bool IsMain,
    string MediaType,
    IReadOnlyList<string> Dialects);
```

VST3 bus identifiers use `Vst3:{MediaType}:{Direction}:{Index}`. CLAP retains its native ID in `PortId`.

### 8.5 State references

Keep `PluginStateReference`, but define two format values:

- `ClapOpaqueV1`
- `Vst3PresetV1`

Remove the current application-side hardcoding of `ClapOpaqueV1`. The selected format host creates and validates the state reference.

### 8.6 Provenance

Extend plugin provenance with:

- package, binary, and descriptor hashes;
- descriptor, package-manifest, and capability-snapshot format versions;
- state format and state hash;
- plugin worker implementation hash;
- VST3 ABI source revision;
- requested and actual sample format;
- selected event and audio bus IDs;
- reported latency and tail;
- host restart flags observed during render;
- `BestEffort` determinism classification.

## 9. VST3 scanning lifecycle

`PluginScanModule` with `Format = "Vst3"` performs:

1. Resolve the approved bundle and architecture binary.
2. Compute and pin the package fingerprint.
3. Launch one disposable worker.
4. Harden native library search paths before loading the module.
5. Call the platform entry point where required.
6. Call `GetPluginFactory`.
7. Query the newest available factory interface without requiring it.
8. Set the factory host context when supported.
9. Enumerate factory classes in factory order.
10. Keep `Audio Module Class` processor classes.
11. Read canonical class ID, category, name, vendor, version, subcategories, and SDK version.
12. Classify likely instruments from subcategories but do not trust classification for render approval.
13. Canonically hash the descriptor fields.
14. Release the factory, call the exit point, and unload the module.
15. Recompute/revalidate package identity before publishing the response.

Scanning never instantiates a processor class and never grants approval.

## 10. VST3 description lifecycle

`PluginDescribe` requires an exact dependency approval, then:

1. Load the package and factory.
2. Create the approved `IComponent`.
3. Query `IAudioProcessor`.
4. Initialize the component with the minimal MusicMCP host context.
5. Obtain the controller class ID.
6. Use the component as `IEditController` when it implements the interface, otherwise create and initialize the separate controller.
7. Connect processor/controller `IConnectionPoint` interfaces when both exist.
8. Set `IComponentHandler` on the controller.
9. Enumerate audio and event buses.
10. Enumerate controller parameters with stable numeric parameter IDs encoded as decimal strings.
11. Record normalized default/current values, step count, units, flags, and display text.
12. Query supported sample size, latency, tail, and process-context requirements.
13. Query `IMidiMapping` for common controller assignments.
14. Synchronize the newly initialized controller from the component state.
15. Optionally restore an input state and rescan current parameter values.
16. Optionally apply declared normalized static parameter values.
17. Settle and classify restart notifications raised by synchronization, state restore, or parameter application.
18. Optionally capture the resulting current state as a standard `.vstpreset`.
19. Disconnect, terminate, release, unload, and revalidate package identity.

`PluginDescribeRequest` gains:

```csharp
string? StatePath = null;
string? ExpectedStateSha256 = null;
IReadOnlyDictionary<string, double>? ParameterValues = null;
```

This supports validating and inspecting a project-local preset before binding it. `CaptureStatePath` captures the precisely defined current state after initialization, controller synchronization, optional input-state restore, optional static-parameter application, and restart settlement. It does not claim to discover a vendor's factory preset unless that preset was supplied as `StatePath`.

## 11. Minimal VST3 host interfaces

Implement only the host-side interfaces needed for headless instrument processing:

- `FUnknown` reference counting and interface querying;
- `IHostApplication`;
- `IPlugInterfaceSupport`;
- `IComponentHandler` with observed restart flags;
- `IMessage` and `IAttributeList` for component connection messages;
- `IBStream` and optional stream attributes for preset/project state;
- `IEventList`;
- `IParameterChanges` and `IParamValueQueue`;
- `IConnectionPoint` wiring between processor and controller;
- process-context provision according to `IProcessContextRequirements`;
- `IMidiMapping` queries on the controller.

Do not implement editor or window interfaces in Phase 15. `createView`, `IPlugFrame`, run loops, timers, context menus, and platform views remain unsupported.

All callback objects use explicit ownership, atomic reference counts, pinned delegates or unmanaged function pointers, and deterministic disposal. Worker shutdown logs use the existing convention, for example `[MusicMcp:PluginWorker]`.

## 12. Processing lifecycle

For `RenderInstrument`, the VST3 adapter follows the documented state machine:

1. Load, instantiate, and initialize processor/controller.
2. Restore component and controller state.
3. Apply static parameter values as normalized changes and synchronize the controller.
4. Select and activate the first main event input.
5. Select and activate exactly one main mono or stereo audio output.
6. Attempt to deactivate every audio input, secondary audio output, and secondary event bus.
7. Allow those additional buses when the plugin accepts the inactive topology.
8. Reject the plugin only when successful operation requires an unsupported bus to remain active.
9. Confirm 32-bit sample support.
10. Set the main speaker arrangement when required.
11. Call `setupProcessing` with offline mode, project sample rate, and profile block size.
12. Call `setActive(true)`.
13. Call `setProcessing(true)`.
14. Process musical blocks followed by bounded tail blocks.
15. Call `setProcessing(false)`.
16. Call `setActive(false)`.
17. Disconnect and terminate controller/component.
18. Release interfaces, exit, and unload.

The narrow supported topology is therefore:

```text
Required active:
  1 main event input
  1 main mono/stereo audio output

Allowed inactive:
  optional audio inputs
  optional secondary audio outputs
  optional secondary event buses

Rejected:
  any plugin that requires an unsupported bus to remain active
```

Bus requirement is determined by bus metadata, `activateBus` results, setup/activation results, and the first bounded processing probe. Merely advertising an input or secondary bus is never enough to reject an instrument.

Every process block provides:

- all declared audio bus slots, including inactive slots with null buffers where allowed;
- the selected output's 32-bit channel buffers;
- sample-offset event lists;
- sample-accurate normalized parameter queues;
- project sample position;
- continuous quarter-note position;
- tempo and time signature;
- playing state;
- process mode `kOffline`;
- silence flags.

The worker rejects:

- non-finite audio;
- a selected main output whose channel count is not mono or stereo;
- unexpected dynamic I/O changes;
- latency changes after rendering has started;
- state or module hash changes;
- plugin output beyond configured frame and byte bounds;
- infinite tails after the configured maximum;
- malformed callback traffic.

## 13. Events and piano controls

### 13.1 Notes

Canonical note events map to VST3 note-on and note-off events. Preserve:

- stable note ID;
- input bus index;
- channel;
- MIDI pitch;
- normalized velocity;
- sample offset within the block.

The current event ordering remains: note termination, parameter changes, note initiation, then other events at the same sample.

### 13.2 Performance automation

Extend the existing global `AutomationLane.Target` vocabulary instead of adding plugin-specific events to patterns:

```text
Track.Keys/Performance/Sustain
Track.Keys/Performance/Sostenuto
Track.Keys/Performance/SoftPedal
Track.Keys/Performance/Modulation
Track.Keys/Performance/Expression
Track.Keys/Performance/PitchBend
Track.Keys/Performance/ChannelPressure
```

All except pitch bend use values from `0..1` and step or linear interpolation as appropriate. Pitch bend uses `-1..1`.

The compiler creates track-scoped, sample-indexed control events. The plugin renderer maps them as follows:

| Semantic control | MIDI meaning | VST3 delivery |
|---|---:|---|
| Sustain | CC64 | Resolve through `IMidiMapping`, then send a parameter queue |
| Sostenuto | CC66 | Resolve through `IMidiMapping`, then send a parameter queue |
| SoftPedal | CC67 | Resolve through `IMidiMapping`, then send a parameter queue |
| Modulation | CC1 | Resolve through `IMidiMapping`, then send a parameter queue |
| Expression | CC11 | Resolve through `IMidiMapping`, then send a parameter queue |
| PitchBend | VST3 pitch-bend controller | Resolve through `IMidiMapping`, then send a parameter queue |
| ChannelPressure | VST3 aftertouch controller | Resolve through `IMidiMapping`, then send a parameter queue |

If a project uses a semantic control that the selected plugin does not map, validation/render returns `MUSIC_PLUGIN_CONTROL_UNSUPPORTED`; it is never silently discarded.

The same semantic lanes can later be translated to FluidSynth MIDI, CLAP MIDI events, or native synth controls. This preserves renderer independence.

### 13.3 Plugin parameters

Phase 15 supports static plugin parameter values in the render binding. Arbitrary plugin-specific time-varying parameter automation is deferred because top-level project automation is renderer-neutral. A later profile-scoped automation model can add it without changing note data.

## 14. VST3 state and presets

Use the standard `.vstpreset` container rather than inventing `Vst3StateV1`. The SDK-defined container can hold component state and controller state and identifies the processor class.

### 14.1 Canonical capture semantics

A capture means the current host-observable state after this exact sequence:

1. Initialize the component and controller.
2. Connect their connection points and install the component handler.
3. Read the initialized component state and pass it to `IEditController.SetComponentState` so processor and controller begin synchronized.
4. If `StatePath` is supplied, restore component state, synchronize that component state to the controller, then restore controller state.
5. If `ParameterValues` are supplied, validate and apply them to the controller and deliver them to the processor as normalized parameter queues during one silent, non-playing settlement block.
6. Classify restart notifications. Apply bounded pre-render refresh actions until the host reaches a stable description, or fail if it does not settle within two refresh passes.
7. Rescan current parameter values.
8. Capture component and controller state.

With no input state and no static parameters, this is the plugin's initialized and controller-synchronized state. MusicMCP calls it `InitializedState`, not `FactoryDefault`, because VST3 does not guarantee that initialization has selected a discoverable vendor factory preset.

State capture sequence:

1. `IComponent.GetState`
2. `IEditController.GetState`, when available
3. Write both streams to `.vstpreset`
4. Flush and close
5. Stream SHA-256
6. Atomically publish inside the project

State restore sequence:

1. Validate file hash and preset class ID
2. `IComponent.SetState(ComponentState)`
3. Rewind component state
4. `IEditController.SetComponentState(ComponentState)`
5. `IEditController.SetState(ControllerState)`, when present
6. Rescan current parameter values

The state asset is opaque to the AI. The project stores its path, hash, format, source, and license metadata. MusicMCP never rewrites opaque plugin state in place.

Preset files copied into the project may be used after `PluginDescribe` validates the class ID and successfully restores them. Installed preset discovery, program lists, and proprietary preset browsers are deferred.

### 14.2 Restart notification classification

The host records each restart flag with the lifecycle phase and chosen action. Phase 15 supports this bounded policy:

| Restart category | Before processing | After processing begins |
|---|---|---|
| Parameter values changed | Rescan values and continue | Record and continue; output/state hashes remain authoritative |
| Parameter titles changed | Rebuild capability snapshot and continue | Record; do not mutate the active render contract |
| Latency changed | Requery latency and continue if it settles | Fail with `LatencyChanged` |
| I/O or routing changed | Re-enumerate buses and revalidate the narrow topology | Fail with `DynamicIoChanged` |
| MIDI/controller assignment changed | Requery common control mappings | Fail with `ControllerMappingChanged` when a used control is affected |
| Reload component requested | Fail with `ComponentReloadRequired`; no automatic reload in Phase 15 | Fail immediately with `ComponentReloadRequired` |
| I/O titles or prefetch support changed | Record as informational and refresh descriptive metadata | Record as informational |
| Unknown flag | Fail with `PluginRequestedRestart` and preserve the raw bounded flag value | Fail with `PluginRequestedRestart` |

Pre-render refresh actions are capped at two passes to prevent restart loops. Descriptor identity remains the stable scan-time factory identity. State-dependent parameter titles, current values, mappings, and topology belong to the versioned capability snapshot.

## 15. Project schema 0.5

Add an optional plugin object to `RenderBinding`:

```csharp
public sealed record PluginRenderBinding
{
    public required string Format { get; init; }

    public required string PluginId { get; init; }

    public string? ClassId { get; init; }

    public required string PackageSha256 { get; init; }

    public required string BinarySha256 { get; init; }

    public required string PackageManifestFormat { get; init; }

    public required string DescriptorFormat { get; init; }

    public required string DescriptorSha256 { get; init; }

    public string? StateAssetRef { get; init; }

    public IReadOnlyDictionary<string, double> Parameters { get; init; } =
        new Dictionary<string, double>();
}
```

`RenderBinding.Backend` is exactly `Plugin` when this object is present. `AssetRef`, `Sampler`, `Bank`, and `Program` are rejected for plugin bindings. Existing backends remain unchanged.

Example:

```json
{
  "PaletteRef": "Palette.Piano",
  "Backend": "Plugin",
  "Plugin": {
    "Format": "Vst3",
    "PluginId": "00112233445566778899AABBCCDDEEFF",
    "ClassId": "00112233445566778899AABBCCDDEEFF",
    "PackageManifestFormat": "MusicMcpPluginPackageManifestV1",
    "PackageSha256": "b95c4c8f3ce0f7a5a5a1ae8e7775f40c63e4b9dc10ecbbd33f40f179bc070341",
    "BinarySha256": "6f775b6e295b4575f0d575c609e625f26f2bce65ffec6932f527c1b1c8d34168",
    "DescriptorFormat": "MusicMcpPluginDescriptorV1",
    "DescriptorSha256": "32ae043012367d8d929cceac6be55fe608d97fb2d84f6ebf444fd670b5cebe8a",
    "StateAssetRef": "Asset.PianoPreset",
    "Parameters": {
      "100": 0.72,
      "104": 0.31
    }
  }
}
```

Corresponding asset:

```json
{
  "Id": "Asset.PianoPreset",
  "Kind": "PluginState",
  "Path": "Assets/PluginState/WarmPiano.vstpreset",
  "Sha256": "3e2ece69032a968f289cff4349f769823d5ed826251fd4df0033c96ad3f8982f",
  "License": "UserProvided",
  "Source": "Captured from the approved local plugin"
}
```

The project never contains a plugin installation path, root ID, or machine-local preset path.

### 15.1 Validation rules

Add structural diagnostics for:

- plugin object missing or unexpected for the backend;
- unknown format;
- malformed class, canonical-format, and SHA-256 values;
- more than 256 static parameters;
- non-numeric parameter IDs for VST3;
- values outside normalized `0..1` for VST3;
- missing or incorrectly typed state asset;
- state extension/format mismatch;
- missing exact dependency approval;
- missing machine-local package location;
- unsupported performance controls;
- unsupported audio/event bus shape.

Static project validation checks portable structure and project-local assets. Environment validation resolves the lock and local installation. Missing local installation is an actionable environment diagnostic, not project corruption.

## 16. Normal render integration

Create `PluginInstrumentRenderer` with backend name `Plugin`.

`OpenSessionAsync`:

- validates the worker executable;
- loads the dependency lock;
- creates the approved package resolver;
- records worker and hosting implementation hashes;
- does not load plugin code.

`DescribeTrack`:

- reads `PluginRenderBinding`;
- verifies exact approval and package location;
- resolves and hashes the state asset;
- returns a cache descriptor containing compiled events, plugin identity, package/binary/descriptor hashes, state hash, static parameters, sample rate, block size, seed, and worker implementation hash.

`OpenTrackAsync`:

- writes a job-local canonical event stream;
- launches one disposable worker for the track;
- requests the selected format adapter;
- validates the returned WAV and provenance;
- opens the WAV through a disk-backed `IAudioBlockSource`;
- returns it to the existing cache and streaming mixer.

The first integration remains disk-backed per track. It does not allocate a whole-song float buffer. Shared-memory or pipe streaming between worker and mixer is deferred until profiling shows that temporary WAV I/O is a bottleneck.

The normal render path then becomes:

```text
Compiled track
    -> plugin event file
    -> disposable plugin worker
    -> job-local float WAV
    -> instrument cache
    -> streaming track mixer
    -> sends and buses
    -> master and stems
```

Standalone `PluginTrackRender` remains as a diagnostic and certification tool, but normal composition should use `RenderStart`.

## 17. Location and approval resolution

The project binding supplies identity and hashes. The renderer resolves the installed package through `.musicmcp/PluginLocations.local.json`:

1. Find the location entry by package hash.
2. Ignore its stored absolute path as an authority.
3. Re-resolve its root ID and root-relative module path through `PluginModuleResolver`.
4. Recompute package and binary hashes.
5. Verify the exact dependency-lock entry.
6. Only then launch the worker.

This preserves portability while preventing a stale local path from bypassing approved-root containment.

## 18. MCP surface

Do not add a large VST3-specific tool family.

Existing tools become format-neutral:

| Tool | Phase 15 behavior |
|---|---|
| `PluginHostCapabilities` | Reports VST3 scan/describe/render, ABI revision, approved roots, supported profile, and security limits |
| `PluginInspect` | Retains bounded static CLAP/VST3 inspection |
| `PluginScanModule` | Enumerates VST3 processor classes and hashes the complete bundle |
| `PluginDescribe` | Describes approved VST3 classes, optionally restores and/or captures state |
| `PluginTrackRender` | Diagnostic standalone CLAP/VST3 track render |
| `ValidateProject` | Reports plugin binding, approval, installation, state, parameter, control, and bus diagnostics |
| `RenderStart` | Renders project-integrated CLAP/VST3 instruments through the normal job system |

Approval remains a deliberate tracked edit to `PluginDependencies.lock.json`. A scan must never automatically authorize native code.

Typical agent workflow:

```text
PluginHostCapabilities
    -> PluginScanModule
    -> user/agent reviews identity and hashes
    -> deliberate lock-file approval
    -> PluginDescribe with preset/state
    -> add Plugin binding to a render profile
    -> ValidateProject
    -> RenderStart
    -> RenderGet
    -> AnalyzeRender
```

## 19. Cache and manifest behavior

Plugin source cache keys include:

- compiled track events and performance controls;
- package, binary, and descriptor hashes;
- state hash and state format;
- static parameter IDs and normalized values;
- sample rate, block size, seed, and maximum tail;
- selected bus profile;
- plugin protocol version;
- plugin worker implementation hash;
- VST3 ABI revision;
- operating system and architecture.

Mixer-only edits continue to reuse cached plugin audio.

Render manifests record the same identity plus:

- plugin-reported version;
- actual latency and tail behavior;
- observed restart flags;
- state asset attribution;
- `BestEffort` determinism;
- output hash.

VST3 and CLAP renders are never labeled strict merely because their files are pinned. Plugins may depend on CPU features, clocks, external libraries, license services, hidden randomness, or mutable sample libraries.

## 20. Failure model

Add or refine structured failures:

- `FactoryUnavailable`
- `ClassNotFound`
- `InterfaceMissing`
- `ControllerUnavailable`
- `StateRejected`
- `BusLayoutUnsupported`
- `SampleFormatUnsupported`
- `ControllerMappingUnsupported`
- `ControllerMappingChanged`
- `DynamicIoChanged`
- `LatencyChanged`
- `ComponentReloadRequired`
- `PluginRequestedRestart`
- `PresetClassMismatch`

MCP-facing failures remain data, not unbounded worker error text. Plugin-provided names, parameter text, preset metadata, and error strings are bounded and treated as untrusted data.

## 21. Security model

The Phase 14 process boundary remains mandatory:

- one operation per disposable worker;
- approved roots configured only at server startup;
- no absolute or project-controlled plugin paths;
- reparse-point-safe resolution;
- package hashes before and after execution;
- bounded JSON, events, files, ports, parameters, buses, channels, frames, tails, and callbacks;
- worker deadline;
- 1 GiB default process-memory limit;
- one-process Windows job limit;
- kill-on-job-close;
- minimal environment;
- isolated temporary working directory;
- hardened DLL search behavior;
- atomic output publication.

The current boundary does not block all network access or filesystem access. This must remain visible in `PluginHostCapabilities` and documentation.

The one-process job limit may reject instruments that launch license or sample helper processes. Phase 15 does not weaken that limit silently. A later explicit compatibility profile may permit approved helpers, but that is a separate security decision.

State and preset files are untrusted inputs. They are hash-pinned, size-bounded, class-checked, loaded only in the worker, and never parsed by the MCP server beyond safe container metadata.

## 22. Test strategy

### 22.1 Deterministic VST3 fixture

Add `tests/fixtures/Vst3Probe`, built with a pinned official SDK revision. It exposes:

- one instrument processor class;
- a separate edit controller class;
- one event input;
- one stereo output and no required audio input;
- one optional inactive audio input, one optional secondary output, and one optional secondary event bus;
- gain and tone parameters;
- sustain mapping through `IMidiMapping`;
- component and controller state;
- 32 samples of latency;
- a 128-sample release tail;
- stable deterministic synthesis;
- offline float processing.

Adversarial variants:

- scan hang;
- scan crash;
- initialize failure;
- state rejection;
- unsupported 32-bit processing;
- dynamic I/O change;
- latency change during processing;
- infinite tail;
- NaN/Infinity output;
- oversized metadata;
- malformed callback traffic.

### 22.2 Test layers

1. ABI layout tests compare selected C# sizes, offsets, constants, IIDs, and vtable slots with a tiny program compiled against the pinned official C header.
2. Protocol tests cover v1 rejection, v2 canonical serialization, package fingerprints, ports, state, and controls.
3. Unit tests cover resolver containment, bundle hashing, lock matching, state class checks, mapping, and lifecycle cleanup.
4. Worker tests cover every fixture behavior in a disposable process.
5. Renderer tests cover cache hits/misses, mixer integration, stems, manifests, and partial renders.
6. MCP smoke tests confirm tool shapes and a complete VST3 workflow.
7. The fixture is run through Steinberg's validator in CI where the validator is available.
8. A compatibility matrix records results for at least three real Windows x64 VST3 instruments before enabling VST3 by default.

The matrix records exact package/worker/platform identity, classification, supported controls, state result, repeated-render result, cleanup result, missing optional capabilities, structured failures, and evidence links. `Unsupported` is an expected compatibility outcome; `Failed` requires investigation and may indicate either a plugin defect or a host defect.

Tests must verify that failed renders publish no final WAV, cache entry, or output directory.

## 23. Build and release strategy

Runtime releases remain ordinary self-contained or framework-dependent .NET publications. Users do not need the VST3 SDK, CMake, Visual Studio, or a C++ runtime beyond what their plugins already require.

Development-only fixture builds use:

- an exact VST3 SDK commit;
- a recorded source archive SHA-256;
- CMake and MSVC on Windows CI;
- no network download during ordinary unit-test execution;
- an explicit dependency-fetch script for maintainers;
- cached SDK sources in CI;
- preserved Steinberg license notices.

The release does not bundle third-party plugins or presets.

## 24. Cross-platform plan

Phase 15 ships Windows x64 first because that is the current tested worker-security platform and the user's target environment.

The bridge has platform-specific module source selection isolated in CMake. Later ports add:

- Windows Arm64;
- macOS x64 and Arm64 bundle entry/exit and hardened-runtime decisions;
- Linux x64 module entry/exit and package conventions.

Each operating-system/architecture pair requires its own compatibility gate and render goldens. A project binding can remain portable, but a matching approved lock entry and local package must exist for that platform.

## 25. Licensing and trademarks

- MusicMCP remains MIT licensed.
- Preserve the exact MIT license shipped with the pinned official VST3 SDK; a copy is retained in `third_party/vst3-sdk/LICENSE.txt`.
- Review and follow Steinberg's current VST trademark and logo usage guidelines before marketing MusicMCP as a VST host.
- Do not imply that Steinberg endorses MusicMCP.
- Plugin binaries, presets, samples, and rendered output may have separate licenses.
- Never commit or redistribute a user's commercial plugin or preset merely because MusicMCP can load it.

## 26. Implementation milestones and gates

### Phase 15A: VST3 compatibility spike

Build only enough isolated hosting to:

- load the deterministic fixture;
- enumerate the processor FUID;
- instantiate processor/controller;
- enumerate buses and parameters;
- process notes into a float buffer;
- shut down without leaks or crashes;
- load three selected real VST3 instruments.

Outcome: the spike selected and verified the SDK-backed C++ adapter before project integration proceeded.

### Phase 15B: isolated production VST3 operations

- protocol v2;
- complete package fingerprints;
- VST3 scan and exact approval;
- description and common controller mapping;
- `.vstpreset` capture/restore;
- standalone `PluginTrackRender`;
- latency/tail handling;
- adversarial fixtures;
- capabilities and documentation.

Gate: all fixture/security tests pass and at least one real instrument completes stateful standalone render.

### Phase 15C: project-integrated plugin instruments

- schema 0.5 plugin bindings;
- semantic performance automation;
- shared `MusicMcp.PluginHosting` services;
- `PluginInstrumentRenderer` for CLAP and VST3;
- `RenderStart`, stems, buses, cache, manifest, and analysis integration;
- project validation and MCP smoke tests.

Gate: a project containing built-in, sampled, CLAP, and VST3 tracks renders through one normal job with correct stems and provenance.

### Phase 15D: certification and release

- compatibility matrix with at least three `Certified` real instruments and any additional `Compatible`, `Unsupported`, or `Failed` results retained as evidence;
- Steinberg validator run for the fixture;
- release publishing for Windows x64;
- setup and troubleshooting documentation;
- MCP capabilities updated from experimental to supported-headless-subset.

Gate: no unresolved high-severity correctness or containment defects and no regression in existing render backends.

## 27. Deliberately deferred follow-up

After Phase 15, the likely order is:

1. format-neutral plugin effects on track inserts;
2. plugin effects on buses and master;
3. graph-wide plugin delay compensation;
4. multiple output buses and multi-timbral instruments;
5. profile-scoped plugin parameter automation;
6. preset/program catalog discovery;
7. optional editor process for trusted plugins;
8. stronger OS-specific filesystem/network sandbox profiles;
9. Linux and macOS certification.

## 28. Key risks

| Risk | Consequence | Mitigation |
|---|---|---|
| Native VST3 lifecycle is incomplete | Crashes or incompatibility | Official SDK helpers, disposable worker, fixture coverage, and compatibility certification |
| Plugin requires GUI or helper process | Instrument cannot initialize | Headless compatibility matrix; explicit unsupported result |
| Bundle resources change without binary change | Reproducibility failure | Full package fingerprint, not binary-only hash |
| Preset belongs to another class | Invalid state or crash | Parse class ID, exact hash, worker-only restore |
| Sustain mapping is absent | Piano performance is wrong | Explicit unsupported-control diagnostic; never silently drop |
| Optional buses are mistaken for required buses | Ordinary instruments are unnecessarily rejected | Deactivate and probe optional buses; reject only required unsupported topology |
| Plugin changes latency or I/O mid-render | Misaligned or corrupt mix | Reject initial profile and report structured failure |
| Canonical hash rules change silently | Existing approvals become misleading | Versioned hash formats and domain-separated canonical inputs |
| Restart notifications are flattened | Incorrect refresh or unnecessary failure | Phase-aware classification and bounded pre-render settlement |
| External sample library changes | Same plugin hash sounds different | Best-effort label; capture plugin-reported state and output hashes |
| Plugin writes outside its job | Security impact | User approval, disclosed boundary, later stronger sandbox profile |
| Commercial protection conflicts with worker limits | Plugin fails | Do not weaken limits implicitly; document compatible subset |
| SDK/API revision drift | ABI regression | Pin revision and compare generated ABI in CI |

## 29. Approved implementation constraints

The approved implementation retains these fixed decisions:

- official-SDK native VST3 bridge inside an isolated worker;
- Windows x64 first;
- instruments only;
- headless operation only;
- standard `.vstpreset` state;
- complete VST3 bundle fingerprints;
- exact tracked approvals;
- semantic sustain and common performance controls;
- normal `RenderStart` integration for both CLAP and VST3;
- disk-backed plugin sources feeding the existing streaming mixer;
- no silent weakening of worker security limits.

Any proposal to add plugin GUIs, helper-process exceptions, network access, effects, or broad plugin filesystem permissions requires a separate design decision.
