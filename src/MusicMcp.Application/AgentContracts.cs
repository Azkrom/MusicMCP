using MusicMcp.Domain;
using MusicMcp.Composition;
using MusicMcp.Midi;
using MusicMcp.Interchange;
using MusicMcp.Validation;

namespace MusicMcp.Application;

public sealed record ProjectCreateRequest(string ProjectPath, string Title, string? ProjectId = null, double Bpm = 120);

public sealed record ProjectMutationResult(
    bool Applied,
    string ProjectPath,
    string PreviousRevision,
    string NewRevision,
    IReadOnlyList<string> Changes,
    IReadOnlyList<Diagnostic> Diagnostics);

public sealed record ProjectInspection(
    string ProjectPath,
    string ProjectId,
    string Title,
    string Revision,
    bool IsValid,
    IReadOnlyList<Diagnostic> Diagnostics,
    IReadOnlyList<TrackInspection> Tracks,
    IReadOnlyList<PatternInspection> Patterns,
    IReadOnlyList<Section> Sections,
    IReadOnlyList<TempoChange> TempoMap,
    IReadOnlyList<MeterChange> MeterMap,
    int ReturnedEventCount,
    bool Truncated);

public sealed record TrackInspection(string Id, string Name, string Kind, string? InstrumentRef, int ClipCount, int AudioClipCount, MixerChannel Mixer);

public sealed record PatternInspection(string Id, string LengthQ, int NoteCount, int DrumHitCount, IReadOnlyList<NoteEvent> Notes, IReadOnlyList<DrumHit> DrumHits);

public sealed record ProjectApplyRequest(
    string ProjectPath,
    string ExpectedRevision,
    IReadOnlyList<ProjectOperation> Operations,
    bool DryRun = false);

public sealed record ProjectOperation
{
    public required string Type { get; init; }

    public string? Id { get; init; }

    public string? Name { get; init; }

    public string? Kind { get; init; }

    public string? InstrumentRef { get; init; }

    public string? LengthQ { get; init; }

    public MusicalPosition? At { get; init; }

    public double? Bpm { get; init; }

    public double? VolumeDb { get; init; }

    public double? Pan { get; init; }

    public int? LengthBars { get; init; }
}

public sealed record MusicWriteRequest(
    string ProjectPath,
    string ExpectedRevision,
    string PatternId,
    string Mode,
    IReadOnlyList<NoteEvent>? Notes = null,
    IReadOnlyList<DrumHit>? DrumHits = null,
    bool DryRun = false);

public sealed record BeatWriteRequest(
    string ProjectPath,
    string ExpectedRevision,
    string PatternId,
    string Mode,
    string StepQ,
    IReadOnlyList<BeatLaneInput> Lanes,
    double SwingPercent = 50,
    string? StartQ = null,
    string? EndQ = null,
    int Seed = 0,
    string IdPrefix = "Beat",
    GrooveInput? Groove = null,
    bool DryRun = false);

public sealed record BeatWriteResult(
    ProjectMutationResult Mutation,
    int GeneratedHitCount,
    int OmittedByProbabilityCount,
    IReadOnlyList<string> OmittedByProbability,
    int ReplacedHitCount,
    BeatTimingSummary Timing);

public sealed record ChordWriteRequest(
    string ProjectPath,
    string ExpectedRevision,
    string PatternId,
    string Mode,
    IReadOnlyList<ChordInput> Chords,
    ChordVoicingOptions? Voicing = null,
    bool DryRun = false);

public sealed record MusicTransformRequest(
    string ProjectPath,
    string ExpectedRevision,
    string PatternId,
    int TransposeSemitones = 0,
    double VelocityScale = 1,
    bool DryRun = false,
    string? StartQ = null,
    string? EndQ = null,
    string? QuantizeGridQ = null,
    string? InvertAroundPitch = null,
    int HumanizeTicks = 0,
    int HumanizeVelocity = 0,
    int Seed = 0,
    int RepeatCount = 1,
    string? RepeatEveryQ = null,
    bool ExtendPattern = true);

public sealed record MidiExportRequest(string ProjectPath, string OutputPath, string? ProfileId = null);

public sealed record MidiExportResult(string OutputPath, string Revision, int TrackCount);

public sealed record MidiImportRequest(
    string ProjectPath,
    string ExpectedRevision,
    string MidiPath,
    string PatternId,
    int? SourceTrackIndex = null,
    int? Channel = null,
    string Mode = "ReplaceAll",
    string IdPrefix = "Midi",
    bool ExpandPattern = true,
    bool DryRun = false);

public sealed record MidiImportResult(
    ProjectMutationResult Mutation,
    MidiTrackSummary Source,
    int ImportedNoteCount,
    string SourceSha256,
    IReadOnlyList<string> Warnings);

public sealed record InstrumentPresetCatalogItem(string Id, string Description);

public sealed record InstrumentParameterCatalogItem(string Id, double Minimum, double Maximum);

public sealed record InstrumentBackendCatalogItem(
    string Backend,
    bool RequiresAsset,
    string Determinism,
    IReadOnlyList<InstrumentPresetCatalogItem> Presets,
    IReadOnlyList<InstrumentParameterCatalogItem> Parameters,
    IReadOnlyList<string>? Capabilities = null);

public sealed record InstrumentCatalog(IReadOnlyList<InstrumentBackendCatalogItem> Backends);

public sealed record RenderJobRequest(
    string ProjectPath,
    string ExpectedRevision,
    string? ProfileId = null,
    string? SectionId = null,
    int? StartBar = null,
    int? EndBar = null,
    bool ExportFlac = false,
    bool AnalyzeLoudness = false,
    int MaximumMemoryMb = 1536,
    string CacheMode = "Use");

public sealed record CacheInspectRequest(string ProjectPath, int MaximumEntries = 200);

public sealed record CachePruneRequest(string ProjectPath, int MaximumMb = 2048, bool DryRun = true);

public sealed record AudioAssetInspectRequest(
    string ProjectPath,
    IReadOnlyList<string>? AssetIds = null,
    int MaximumAssets = 64,
    bool AnalyzeSignal = false);

public sealed record AudioAssetInspectionItem(
    string AssetId,
    string Path,
    string Sha256,
    bool? HashMatches,
    long ByteSize,
    int SampleRate,
    int Channels,
    int BitDepth,
    string SampleFormat,
    long FrameCount,
    double DurationSeconds,
    MusicMcp.Analysis.AudioAnalysis? Analysis);

public sealed record AudioAssetInspection(
    string ProjectId,
    string Revision,
    int MatchedAssetCount,
    int ReturnedAssetCount,
    bool Truncated,
    IReadOnlyList<AudioAssetInspectionItem> Assets);

public sealed record SamplerZoneSource(
    string AssetRef,
    string RootPitch,
    string? Id = null,
    string? LowPitch = null,
    string? HighPitch = null,
    int MinimumVelocity = 1,
    int MaximumVelocity = 127,
    string Articulation = "Default",
    string? RoundRobinGroup = null,
    int RoundRobinIndex = 0,
    string? ChokeGroup = null,
    bool OneShot = false,
    double GainDb = 0,
    double TuneCents = 0,
    double Pan = 0,
    int SourceStartSample = 0,
    int? SourceEndSample = null,
    int? LoopStartSample = null,
    int? LoopEndSample = null);

public sealed record SamplerMapGenerateRequest(
    string ProjectPath,
    string ExpectedRevision,
    string ProfileId,
    string PaletteRef,
    IReadOnlyList<SamplerZoneSource> Sources,
    bool AutoKeyRanges = true,
    string Mode = "Replace",
    IReadOnlyDictionary<string, double>? Parameters = null,
    bool DryRun = false);

public sealed record SamplerMapGenerateResult(ProjectMutationResult Mutation, int ZoneCount, IReadOnlyList<SamplerZone> Zones);

public sealed record SfzInspectRequest(string ProjectPath, string SfzPath, int MaximumRegions = 256);

public sealed record SfzRegionInspection(
    int Index,
    string SamplePath,
    string RootPitch,
    string LowPitch,
    string HighPitch,
    int MinimumVelocity,
    int MaximumVelocity,
    string Articulation,
    int? SequenceLength,
    int? SequencePosition,
    int? Group,
    int? OffBy);

public sealed record SfzInspection(
    string SfzPath,
    string Sha256,
    int RegionCount,
    int ReturnedRegionCount,
    bool Truncated,
    IReadOnlyList<SfzRegionInspection> Regions,
    IReadOnlyList<string> Warnings);

public sealed record SfzImportRequest(
    string ProjectPath,
    string ExpectedRevision,
    string SfzPath,
    string ProfileId,
    string PaletteRef,
    string Mode = "Replace",
    string AssetIdPrefix = "Asset.Sfz",
    string ZoneIdPrefix = "Zone.Sfz",
    bool DryRun = false);

public sealed record SfzImportResult(
    ProjectMutationResult Mutation,
    string SourceSha256,
    int ImportedRegionCount,
    int AddedAssetCount,
    IReadOnlyList<string> Warnings);

public sealed record InterchangeExportRequest(
    string ProjectPath,
    string ExpectedRevision,
    string OutputPath,
    string Format,
    string? ProfileId = null);

public sealed record InterchangeExportResult(
    string OutputPath,
    string Revision,
    string Sha256,
    long ByteSize,
    InterchangeArtifact Artifact);

public sealed record InterchangeImportInspectRequest(string SourcePath, string Format);

public sealed record InterchangeImportRequest(
    string SourcePath,
    string ProjectPath,
    string Format,
    string? ProjectId = null);

public sealed record InterchangeImportResult(
    string ProjectPath,
    string Revision,
    InterchangeImportInspection Inspection,
    IReadOnlyList<Diagnostic> Diagnostics);

public sealed record RenderJobStatus(
    string JobId,
    string State,
    string ProjectPath,
    string Revision,
    string OutputDirectory,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? StartedAtUtc = null,
    DateTimeOffset? CompletedAtUtc = null,
    RenderOutcome? Outcome = null,
    string? Error = null);

public sealed record PluginRootOption(string Id, string Path);

public sealed record RenderServerOptions(
    string FluidSynthExecutable,
    string? FfmpegExecutable,
    string? PluginWorkerExecutable = null,
    IReadOnlyList<PluginRootOption>? PluginRoots = null);
