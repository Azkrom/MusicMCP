# Phase 14: Isolated plugin-worker foundation

`MusicMcp.PluginWorker` establishes the process boundary for future CLAP and VST3 hosting. `PluginHostCapabilities` reports what is actually enabled. `PluginInspect` sends one bounded JSON request to the dedicated worker, which statically identifies and streams a hash of one workspace-contained `.clap` or `.vst3` binary. The MCP server never maps the candidate library into its own process.

The boundary enforces a trusted configured worker path, exact format/extension checks, a 512 MiB input limit, bounded standard output/error, a 100–30,000 ms deadline, process-tree termination on timeout, source revalidation, and optional expected-hash pinning. Entry-point detection is only a byte-marker hint and is labelled `StaticMarkerOnly`.

Configure the worker with `--PluginWorker <path-to-MusicMcp.PluginWorker.dll>` or `MUSICMCP_PLUGIN_WORKER`. This phase does not instantiate plugins, enumerate factory classes, process audio, restore state, or claim sandbox-grade containment. Actual DSP hosting requires a native ABI bridge, process resource controls, crash quarantine, latency/tail handling, state hashing, and per-platform hardening.

The design follows the official [CLAP ABI repository](https://github.com/free-audio/clap) and Steinberg's [VST module architecture](https://steinbergmedia.github.io/vst3_dev_portal/pages/Technical%2BDocumentation/VST%2BModule%2BArchitecture/Index.html) and [VST3 bundle format](https://steinbergmedia.github.io/vst3_dev_portal/pages/Technical%2BDocumentation/Locations%2BFormat/Plugin%2BFormat.html).
