# MusicMcp VST3 bridge

This native library is loaded only inside `MusicMcp.PluginWorker`. It uses Steinberg's official
VST3 SDK hosting helpers while preserving the disposable-process isolation boundary.

Build it with:

```powershell
.\scripts\Build-Vst3Bridge.ps1 -Vst3Sdk C:\path\to\vst3sdk
```

Set `MUSICMCP_VST3_BRIDGE` to the resulting DLL, or place the DLL beside the plugin worker.
The SDK is not vendored. Pin and audit the SDK revision used for release builds.
