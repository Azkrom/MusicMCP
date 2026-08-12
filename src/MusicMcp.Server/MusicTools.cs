using System.ComponentModel;
using MusicMcp.Analysis;
using MusicMcp.Application;
using MusicMcp.Audio;
using MusicMcp.Compiler;
using MusicMcp.Midi;
using MusicMcp.ProjectModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MusicMcp.Server;

[McpServerToolType]
public sealed class MusicTools(
    ProjectAgentService Projects,
    ProjectWorkspace Workspace,
    ProjectLoader ProjectLoader,
    ProjectCompiler ProjectCompiler,
    AudioAnalyzer AudioAnalyzer,
    FfmpegTool FfmpegTool,
    RenderServerOptions RenderOptions,
    RenderJobService RenderJobs,
    InstrumentRenderCache InstrumentRenderCache,
    PluginInspectionService Plugins)
{
    [McpServerTool(Name = "ProjectCreate", UseStructuredContent = true)]
    [Description("Creates a minimal valid MusicMCP project. ProjectPath must be relative to the configured project root and must not already exist.")]
    public ProjectMutationResult ProjectCreate([Description("Creation parameters.")] ProjectCreateRequest Request) => Invoke(() => Projects.Create(Request));

    [McpServerTool(Name = "ProjectInspect", UseStructuredContent = true)]
    [Description("Returns a bounded structural view of a project, its revision, diagnostics, tracks, patterns, sections, tempo, and meter.")]
    public ProjectInspection ProjectInspect(
        [Description("Project JSON path relative to the configured project root.")] string ProjectPath,
        [Description("Optional exact pattern ID whose events should be returned.")] string? PatternId = null,
        [Description("Maximum note and drum events to return, clamped to 0..2000.")] int MaximumEvents = 200) => Invoke(() => Projects.Inspect(ProjectPath, PatternId, MaximumEvents));

    [McpServerTool(Name = "ProjectValidate", UseStructuredContent = true)]
    [Description("Validates a project and returns stable diagnostics with JSON pointers. Use after direct file edits.")]
    public object ProjectValidate(
        [Description("Project JSON path relative to the configured project root.")] string ProjectPath,
        [Description("Also verify render assets and bindings.")] bool RenderReady = false,
        [Description("Optional render profile ID.")] string? ProfileId = null)
    {
        return Invoke<object>(() =>
        {
            var Inspection = Projects.Inspect(ProjectPath, MaximumEvents: 0);
            var Result = Projects.Validate(ProjectPath, RenderReady, ProfileId);
            return new { Result.IsValid, Inspection.Revision, Result.Diagnostics };
        });
    }

    [McpServerTool(Name = "ProjectApply", UseStructuredContent = true)]
    [Description("Atomically applies a bounded batch of structural operations with optimistic revision checking. Supported Type values: SetTempo, AddPattern, RemovePattern, AddTrack, RemoveTrack, SetMixer, AddSection.")]
    public ProjectMutationResult ProjectApply([Description("Atomic project mutation request.")] ProjectApplyRequest Request) => Invoke(() => Projects.Apply(Request));

    [McpServerTool(Name = "MusicWrite", UseStructuredContent = true)]
    [Description("Writes many explicit notes and drum hits to one pattern in a single atomic call. Mode is Append or ReplaceAll.")]
    public ProjectMutationResult MusicWrite([Description("Bulk pattern write request.")] MusicWriteRequest Request) => Invoke(() => Projects.WriteMusic(Request));

    [McpServerTool(Name = "BeatWrite", UseStructuredContent = true)]
    [Description("Materializes compact drum lanes into explicit deterministic hits in one revision-checked mutation. Supports x/X/g/- sequences, swing, exact groove offsets, seeded probability, ratchets, flams, per-hit expression, range replacement, and dry-run.")]
    public BeatWriteResult BeatWrite([Description("High-level beat materialization request. Mode is Append, ReplaceAllDrums, ReplaceRange, or MergeById. StepQ uses quarter-note units, so 1/4 is a sixteenth note.")] BeatWriteRequest Request) =>
        Invoke(() => Projects.WriteBeat(Request));

    [McpServerTool(Name = "ChordWrite", UseStructuredContent = true)]
    [Description("Materializes a chord progression into explicit, deterministic pattern notes using bounded voicing and voice-leading options. Mode is Append, ReplaceAll, or ReplaceRange.")]
    public ProjectMutationResult ChordWrite([Description("Bulk chord materialization request.")] ChordWriteRequest Request) => Invoke(() => Projects.WriteChords(Request));

    [McpServerTool(Name = "MusicTransform", UseStructuredContent = true)]
    [Description("Deterministically transforms a whole pattern or rational-time selection. Supports transpose, inversion, quantization, seeded time/velocity humanization, scaling, and repetition in one atomic call.")]
    public ProjectMutationResult MusicTransform([Description("Pattern transformation request.")] MusicTransformRequest Request) => Invoke(() => Projects.TransformMusic(Request));

    [McpServerTool(Name = "CatalogSearch", UseStructuredContent = true)]
    [Description("Inspects declared project assets, local availability, hashes, audio metadata, source, and license.")]
    public AssetCatalog CatalogSearch([Description("Project JSON path relative to the configured project root.")] string ProjectPath) => Invoke(() => Projects.GetCatalog(ProjectPath));

    [McpServerTool(Name = "AudioAssetInspect", UseStructuredContent = true)]
    [Description("Inspects a bounded set of declared WAV assets with streamed hashes and exact format metadata. Optional signal analysis reports measurable audio properties, not subjective quality.")]
    public AudioAssetInspection AudioAssetInspect([Description("Bounded audio-asset inspection request.")] AudioAssetInspectRequest Request) =>
        Invoke(() => Projects.InspectAudioAssets(Request));

    [McpServerTool(Name = "InstrumentCatalog", UseStructuredContent = true)]
    [Description("Lists renderer-neutral instrument backends, built-in synth presets, supported parameter ranges, asset requirements, and determinism labels.")]
    public InstrumentCatalog InstrumentCatalog() => Invoke(Projects.GetInstrumentCatalog);

    [McpServerTool(Name = "SamplerMapGenerate", UseStructuredContent = true)]
    [Description("Atomically generates or merges up to 1024 LayeredSampler zones from declared audio assets. Missing key ranges can be assigned deterministically from neighboring root pitches.")]
    public SamplerMapGenerateResult SamplerMapGenerate([Description("Bulk sampler-map generation request with optimistic revision checking.")] SamplerMapGenerateRequest Request) =>
        Invoke(() => Projects.GenerateSamplerMap(Request));

    [McpServerTool(Name = "SfzInspect", UseStructuredContent = true)]
    [Description("Safely inspects a bounded, documented SFZ subset without mutating the project. SFZ and WAV samples must remain inside the project directory; includes and macros are rejected.")]
    public SfzInspection SfzInspect([Description("Project-relative SFZ inspection request.")] SfzInspectRequest Request) =>
        Invoke(() => Projects.InspectSfz(Request));

    [McpServerTool(Name = "SfzImport", UseStructuredContent = true)]
    [Description("Atomically imports a secure SFZ subset as content-hashed WAV assets and LayeredSampler zones with optimistic revision checking. Supports Replace or Merge mode.")]
    public SfzImportResult SfzImport([Description("SFZ-to-sampler import request.")] SfzImportRequest Request) =>
        Invoke(() => Projects.ImportSfz(Request));

    [McpServerTool(Name = "InterchangeCapabilities", UseStructuredContent = true)]
    [Description("Describes supported MusicXML and DAWproject export versions, preserved concepts, and known limits so an agent can choose an intentional handoff format.")]
    public MusicMcp.Interchange.InterchangeCapabilities InterchangeCapabilities() => Invoke(Projects.GetInterchangeCapabilities);

    [McpServerTool(Name = "InterchangeExport", UseStructuredContent = true)]
    [Description("Exports an exact project revision as MusicXML 4.0 or DAWproject 1.0 and returns a structured, aggregated loss report. Output is project-root-contained, atomic, and never overwrites an existing file.")]
    public InterchangeExportResult InterchangeExport([Description("Revision-bound interchange export request. Format is MusicXml or DawProject.")] InterchangeExportRequest Request) =>
        Invoke(() => Projects.ExportInterchange(Request));

    [McpServerTool(Name = "InterchangeImportInspect", UseStructuredContent = true)]
    [Description("Safely inspects a bounded MusicXML or DAWproject source and reports counts, source hash, and explicit conversion losses without writing a project.")]
    public MusicMcp.Interchange.InterchangeImportInspection InterchangeImportInspect([Description("Project-root-contained source and format.")] InterchangeImportInspectRequest Request) =>
        Invoke(() => Projects.InspectInterchange(Request));

    [McpServerTool(Name = "InterchangeImport", UseStructuredContent = true)]
    [Description("Imports bounded MusicXML or DAWproject note data into a new canonical project. The operation is atomic, source-hash checked, and never overwrites an existing project.")]
    public InterchangeImportResult InterchangeImport([Description("Source and new project destination inside the configured root.")] InterchangeImportRequest Request) =>
        Invoke(() => Projects.ImportInterchange(Request));

    [McpServerTool(Name = "PluginHostCapabilities", UseStructuredContent = true)]
    [Description("Reports enabled static inspection and dynamic plugin scanning formats, approved root IDs, process isolation guarantees, and exact current limitations.")]
    public PluginHostCapabilities PluginHostCapabilities() => Invoke(Plugins.GetCapabilities);

    [McpServerTool(Name = "PluginInspect", UseStructuredContent = true)]
    [Description("Performs bounded static inspection of one workspace-contained CLAP or VST3 binary in a dedicated worker process. It hashes and identifies the binary but never loads it as a library.")]
    public Task<PluginInspection> PluginInspect([Description("Static plugin inspection request.")] PluginInspectRequest Request, CancellationToken CancellationToken = default) =>
        InvokeAsync(() => Plugins.InspectAsync(Request, CancellationToken));

    [McpServerTool(Name = "PluginScanModule", UseStructuredContent = true)]
    [Description("Loads one CLAP or VST3 module from a server-approved plugin root in a disposable, resource-limited worker and enumerates stable plugin descriptors. Scanning is descriptive and never grants render approval.")]
    public Task<PluginScanOutcome> PluginScanModule([Description("Approved-root module scan request. ModulePath is relative to PluginRootId; arbitrary absolute paths are rejected.")] PluginScanRequest Request, CancellationToken CancellationToken = default) =>
        InvokeAsync(() => Plugins.ScanAsync(Request, CancellationToken));

    [McpServerTool(Name = "PluginDescribe", UseStructuredContent = true)]
    [Description("Instantiates one exactly approved CLAP or VST3 class in a disposable worker and reports parameters, ports, compatibility profiles, state support, latency, tail, and offline-render support. It can atomically capture opaque state inside the project workspace.")]
    public Task<PluginDescribeOutcome> PluginDescribe([Description("Approved plugin description and optional state-capture request.")] PluginDescribeRequest Request, CancellationToken CancellationToken = default) =>
        InvokeAsync(() => Plugins.DescribeAsync(Request, CancellationToken));

    [McpServerTool(Name = "PluginTrackRender", UseStructuredContent = true)]
    [Description("Compiles one project track into sample-indexed events and renders it through one exactly approved CLAP or VST3 instrument in a disposable worker. Supports opaque state restore, bulk parameters, latency compensation, bounded tail rendering, and immutable WAV output.")]
    public Task<PluginTrackRenderOutcome> PluginTrackRender([Description("Revision-bound project-track plugin rendering request.")] PluginTrackRenderRequest Request, CancellationToken CancellationToken = default) =>
        InvokeAsync(() => Plugins.RenderTrackAsync(Request, CancellationToken));

    [McpServerTool(Name = "PluginEffectRender", UseStructuredContent = true)]
    [Description("Processes one workspace-contained WAV through one exactly approved CLAP or VST3 audio effect in a disposable worker. The selected project revision supplies deterministic transport, sample rate, block size, and seed.")]
    public Task<PluginEffectRenderOutcome> PluginEffectRender([Description("Revision-bound audio-effect rendering request. InputPath and OutputPath are relative to the configured project root.")] PluginEffectRenderRequest Request, CancellationToken CancellationToken = default) =>
        InvokeAsync(() => Plugins.RenderEffectFileAsync(Request, CancellationToken));

    [McpServerTool(Name = "MidiExport", UseStructuredContent = true)]
    [Description("Compiles and exports deterministic Standard MIDI inside the configured project root.")]
    public MidiExportResult MidiExport([Description("MIDI export request.")] MidiExportRequest Request) => Invoke(() => Projects.ExportMidi(Request));

    [McpServerTool(Name = "MidiInspect", UseStructuredContent = true)]
    [Description("Inspects a project-local Standard MIDI file and returns selectable track/channel note streams plus tempo and meter metadata without mutating a project.")]
    public MidiInspection MidiInspect([Description("MIDI path relative to the configured project root.")] string MidiPath) => Invoke(() => Projects.InspectMidi(MidiPath));

    [McpServerTool(Name = "MidiImport", UseStructuredContent = true)]
    [Description("Imports exactly one selected MIDI track/channel stream into a project pattern as explicit notes with optimistic revision checking.")]
    public MidiImportResult MidiImport([Description("MIDI-to-pattern import request.")] MidiImportRequest Request) => Invoke(() => Projects.ImportMidi(Request));

    [McpServerTool(Name = "RenderStart", UseStructuredContent = true)]
    [Description("Starts a background render for an exact project revision and returns an explicit persistent job handle immediately.")]
    public RenderJobStatus RenderStart([Description("Render job request.")] RenderJobRequest Request) => Invoke(() => RenderJobs.Start(Request));

    [McpServerTool(Name = "RenderGet", UseStructuredContent = true)]
    [Description("Gets persistent render status. Optionally waits up to 30000 ms for progress without hiding state in the connection.")]
    public Task<RenderJobStatus> RenderGet(
        [Description("Explicit render job ID returned by RenderStart.")] string JobId,
        [Description("Bounded wait duration in milliseconds.")] int WaitMilliseconds = 0,
        CancellationToken CancellationToken = default) => InvokeAsync(() => RenderJobs.GetAsync(JobId, WaitMilliseconds, CancellationToken));

    [McpServerTool(Name = "RenderCancel", UseStructuredContent = true)]
    [Description("Requests cancellation of a queued or running render job.")]
    public RenderJobStatus RenderCancel([Description("Explicit render job ID returned by RenderStart.")] string JobId) => Invoke(() => RenderJobs.Cancel(JobId));

    [McpServerTool(Name = "CacheInspect", UseStructuredContent = true)]
    [Description("Inspects the project-local content-addressed instrument render cache, including entry keys, sizes, creation times, and integrity state.")]
    public InstrumentCacheInspection CacheInspect([Description("Cache inspection request.")] CacheInspectRequest Request) => Invoke(() =>
    {
        var ProjectFile = Workspace.ResolveFile(Request.ProjectPath);
        return InstrumentRenderCache.Inspect(Path.GetDirectoryName(ProjectFile)!, Request.MaximumEntries);
    });

    [McpServerTool(Name = "CachePrune", UseStructuredContent = true)]
    [Description("Plans or executes pruning of derived instrument-cache entries until the requested project-local size limit is met. DryRun defaults to true.")]
    public Task<InstrumentCachePruneResult> CachePrune(
        [Description("Cache prune request.")] CachePruneRequest Request,
        CancellationToken CancellationToken = default) => InvokeAsync(() =>
    {
        if (Request.MaximumMb is < 0 or > 1_048_576)
        {
            throw new ArgumentOutOfRangeException(nameof(Request.MaximumMb), "MaximumMb must be between 0 and 1048576.");
        }

        var ProjectFile = Workspace.ResolveFile(Request.ProjectPath);
        return InstrumentRenderCache.PruneAsync(Path.GetDirectoryName(ProjectFile)!, Request.MaximumMb * 1024L * 1024L, Request.DryRun, CancellationToken);
    });

    [McpServerTool(Name = "AudioAnalyze", UseStructuredContent = true)]
    [Description("Measures objective audio properties such as peaks, RMS, crest factor, spectral bands, silence, and stereo correlation. It does not judge musical quality.")]
    public async Task<AudioAnalysis> AudioAnalyze(
        [Description("WAV path relative to the configured project root.")] string AudioPath,
        [Description("Optional project path used to label section metrics.")] string? ProjectPath = null,
        [Description("Use FFmpeg ebur128 for integrated LUFS and true peak.")] bool AnalyzeLoudness = false,
        CancellationToken CancellationToken = default)
    {
        return await InvokeAsync(async () =>
        {
            var FullAudioPath = Workspace.ResolveFile(AudioPath);
            IReadOnlyList<CompiledSection> Sections = [];
            if (ProjectPath is not null)
            {
                var FullProjectPath = Workspace.ResolveFile(ProjectPath);
                Sections = ProjectCompiler.Compile(ProjectLoader.Load(FullProjectPath)).Sections;
            }

            var Result = AudioAnalyzer.AnalyzeFile(FullAudioPath, Sections);
            if (AnalyzeLoudness)
            {
                var Capabilities = await FfmpegTool.GetCapabilitiesAsync(RenderOptions.FfmpegExecutable ?? "ffmpeg", CancellationToken);
                Result = Result with { Loudness = await FfmpegTool.AnalyzeLoudnessAsync(Capabilities, FullAudioPath, CancellationToken) };
            }

            return Result;
        });
    }

    private T Invoke<T>(Func<T> Action)
    {
        try
        {
            return Action();
        }
        catch (McpException)
        {
            throw;
        }
        catch (Exception Exception)
        {
            throw GetMcpException(Exception);
        }
    }

    private async Task<T> InvokeAsync<T>(Func<Task<T>> Action)
    {
        try
        {
            return await Action();
        }
        catch (McpException)
        {
            throw;
        }
        catch (Exception Exception)
        {
            throw GetMcpException(Exception);
        }
    }

    private McpException GetMcpException(Exception Exception)
    {
        var Message = Exception.Message.Replace(Workspace.Root, "<ProjectRoot>", StringComparison.OrdinalIgnoreCase);
        return new McpException($"[MusicMcp:Tool] {Message}");
    }
}
