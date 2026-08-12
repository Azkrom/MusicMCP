using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using MusicMcp.Analysis;
using MusicMcp.Audio;
using MusicMcp.Compiler;
using MusicMcp.Domain;
using MusicMcp.IO;
using MusicMcp.Midi;
using MusicMcp.ProjectModel;
using MusicMcp.Renderers.Abstractions;
using MusicMcp.Renderers.Samples;
using MusicMcp.Validation;

namespace MusicMcp.Application;

public sealed record RenderRequest(
    string ProjectPath,
    string OutputDirectory,
    string FluidSynthExecutable,
    string? ProfileId = null,
    string? SectionId = null,
    int? StartBar = null,
    int? EndBar = null,
    bool ExportFlac = false,
    string? FfmpegExecutable = null,
    bool AnalyzeLoudness = false,
    long MaximumMemoryBytes = 1_610_612_736,
    string? ExpectedProjectHash = null,
    string CacheMode = "Use");

public sealed record RenderOutcome(
    string OutputDirectory,
    string MasterPath,
    string MidiPath,
    string AnalysisPath,
    string ManifestPath,
    string SnapshotPath,
    string? FlacPath,
    float Peak,
    string ProjectHash);

public sealed record RenderRangeManifest(string Kind, string? SectionId, long StartSample, long EndSample);

public sealed record ProjectSnapshotManifest(string Path, string Sha256);

public sealed record TrackCacheManifest(string TrackId, string Status, string? Key, string? AudioSha256);

public sealed record RenderCacheManifest(string Mode, int Hits, int Misses, int Bypassed, IReadOnlyList<TrackCacheManifest> Tracks);

public sealed record RenderManifest(
    string ProjectId,
    string SchemaVersion,
    string ProjectHash,
    string ProjectFileSha256,
    string ProfileId,
    int SampleRate,
    int BlockSize,
    int BitDepth,
    int Seed,
    int PulsesPerQuarter,
    RenderRangeManifest Range,
    ProjectSnapshotManifest Snapshot,
    string CompilerVersion,
    string MixerVersion,
    string Runtime,
    string OperatingSystem,
    string Architecture,
    ExternalToolManifest? FluidSynth,
    ExternalToolManifest? Ffmpeg,
    IReadOnlyList<TrackRendererManifest> TrackRenderers,
    RenderCacheManifest Cache,
    IReadOnlyList<AssetManifest> Assets,
    IReadOnlyList<OutputManifest> Outputs,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<PluginEffectManifest>? PluginEffects = null);

public sealed record ExternalToolManifest(string Path, string Version, string Sha256);

public sealed record AssetManifest(string Id, string Path, string Sha256);

public sealed record TrackRendererManifest(string TrackId, string Backend, string? Preset, string ParametersSha256, string Determinism, string RendererVersion, string RendererImplementationSha256);

public sealed record OutputManifest(string Kind, string Path, string Sha256);

public sealed class RenderService(
    ProjectLoader ProjectLoader,
    ProjectValidator ProjectValidator,
    ProjectCompiler ProjectCompiler,
    MidiExporter MidiExporter,
    IEnumerable<IInstrumentRenderer> InstrumentRenderers,
    SampleRenderer SampleRenderer,
    StreamingMixer Mixer,
    AudioAnalyzer AudioAnalyzer,
    FfmpegTool FfmpegTool,
    RenderResourceEstimator ResourceEstimator,
    InstrumentRenderCache InstrumentRenderCache,
    PluginInspectionService? Plugins = null)
{
    public async Task<RenderOutcome> RenderAsync(RenderRequest Request, CancellationToken CancellationToken)
    {
        if (Request.CacheMode is not ("Use" or "Bypass"))
        {
            throw new ArgumentException("CacheMode must be Use or Bypass.", nameof(Request));
        }

        var ProjectPath = Path.GetFullPath(Request.ProjectPath);
        var ProjectRoot = Path.GetDirectoryName(ProjectPath) ?? throw new InvalidOperationException("Project path has no directory.");
        var ProjectBytes = File.ReadAllBytes(ProjectPath);
        var ProjectFileSha256 = Convert.ToHexStringLower(SHA256.HashData(ProjectBytes));
        var Project = ProjectLoader.Load(ProjectBytes);
        var ProjectHash = ProjectLoader.GetCompositionHash(Project);
        if (Request.ExpectedProjectHash is not null && !string.Equals(ProjectHash, Request.ExpectedProjectHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Revision conflict: render requested '{Request.ExpectedProjectHash}', but loaded '{ProjectHash}'.");
        }
        var Validation = ProjectValidator.Validate(Project, ProjectPath, true, Request.ProfileId);
        if (!Validation.IsValid)
        {
            throw new ProjectCompilationException(Validation.Diagnostics);
        }

        var Plan = ProjectCompiler.Compile(Project, Request.ProfileId);
        var Profile = Project.RenderProfiles.Single(Item => Item.Id == Plan.ProfileId);
        var Range = GetRange(Project, Plan, Request);
        var HasPluginEffects = Plan.Tracks.Any(Item => Item.Mixer.Inserts.Any(Effect => Effect.Type == "Plugin" && !Effect.Bypass)) ||
            Plan.Buses.Any(Item => Item.Mixer.Inserts.Any(Effect => Effect.Type == "Plugin" && !Effect.Bypass));
        if (HasPluginEffects && Range.IsPartial) throw new NotSupportedException("Partial renders with active plugin effects are not supported because effect history requires full-song pre-roll.");
        var ResourceEstimate = ResourceEstimator.Estimate(Plan, Profile.BitDepth, Profile.BlockSize);
        if (ResourceEstimate.EstimatedPeakMemoryBytes > Request.MaximumMemoryBytes)
        {
            throw new InvalidOperationException(
                $"Estimated streaming render working set is {ResourceEstimate.EstimatedPeakMemoryBytes / (1024d * 1024):F0} MiB, above the configured {Request.MaximumMemoryBytes / (1024d * 1024):F0} MiB limit.");
        }
        FfmpegCapabilities? FfmpegCapabilities = null;
        if (Request.ExportFlac || Request.AnalyzeLoudness)
        {
            FfmpegCapabilities = await FfmpegTool.GetCapabilitiesAsync(Request.FfmpegExecutable ?? "ffmpeg", CancellationToken);
        }

        var OutputDirectory = Path.GetFullPath(Request.OutputDirectory);
        if (Directory.Exists(OutputDirectory) || File.Exists(OutputDirectory))
        {
            throw new IOException($"Output path already exists: {OutputDirectory}");
        }

        var ParentDirectory = Path.GetDirectoryName(OutputDirectory) ?? throw new InvalidOperationException("Output path has no parent directory.");
        Directory.CreateDirectory(ParentDirectory);
        var JobDirectory = Path.Combine(ParentDirectory, $".musicmcp-job-{Guid.NewGuid():N}");
        Directory.CreateDirectory(JobDirectory);
        try
        {
            const string SnapshotName = "ProjectSnapshot.json";
            File.WriteAllBytes(Path.Combine(JobDirectory, SnapshotName), ProjectBytes);
            var Assets = Project.Assets.ToDictionary(Item => Item.Id, StringComparer.Ordinal);
            var TrackAudio = new List<TrackBlockSource>();
            var OwnedSources = new List<IAudioBlockSource>();
            var OwnedSessions = new List<IInstrumentRendererSession>();
            var RendererInfos = new Dictionary<string, RendererBackendInfo>(StringComparer.Ordinal);
            var TrackRenderers = new List<TrackRendererManifest>();
            var TrackCaches = new List<TrackCacheManifest>();
            var AssetManifests = new Dictionary<string, AssetManifest>(StringComparer.Ordinal);
            foreach (var StateAssetRef in Plan.Tracks.SelectMany(Item => Item.Mixer.Inserts).Concat(Plan.Buses.SelectMany(Item => Item.Mixer.Inserts))
                         .Where(Item => Item.Type == "Plugin" && !Item.Bypass && Item.Plugin?.StateAssetRef is not null)
                         .Select(Item => Item.Plugin!.StateAssetRef!).Distinct(StringComparer.Ordinal))
            {
                var StateAsset = Assets[StateAssetRef];
                AssetManifests[StateAsset.Id] = new AssetManifest(StateAsset.Id, StateAsset.Path, StateAsset.Sha256!);
            }
            StreamingMixResult Mix;
            IReadOnlyList<PluginEffectManifest> PluginEffects = [];
            try
            {
                var RendererRegistry = InstrumentRenderers.ToDictionary(Item => Item.Backend, StringComparer.Ordinal);
                var Sessions = new Dictionary<string, IInstrumentRendererSession>(StringComparer.Ordinal);
                var RequiredBackends = Plan.Tracks
                    .Where(Item => Item.Binding is not null && Item.Notes.Count > 0)
                    .Select(Item => Item.Binding!.Backend)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(Item => Item, StringComparer.Ordinal);
                foreach (var Backend in RequiredBackends)
                {
                    if (!RendererRegistry.TryGetValue(Backend, out var Renderer))
                    {
                        throw new InvalidOperationException($"No instrument renderer is registered for backend '{Backend}'.");
                    }

                    var Session = await Renderer.OpenSessionAsync(new InstrumentRendererSessionRequest(
                        Plan,
                        ProjectRoot,
                        JobDirectory,
                        Assets,
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["FluidSynthExecutable"] = Request.FluidSynthExecutable,
                            ["BlockSize"] = Profile.BlockSize.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        }), CancellationToken);
                    Sessions.Add(Backend, Session);
                    OwnedSessions.Add(Session);
                    RendererInfos.Add(Backend, Session.Info);
                }

                foreach (var Track in Plan.Tracks)
                {
                    var Sources = new List<IAudioBlockSource>();
                    var SourceRegistered = false;
                    try
                    {
                        if (Track.Binding is not null && Track.Notes.Count > 0)
                        {
                            var Session = Sessions[Track.Binding.Backend];
                            var Descriptor = Session.DescribeTrack(Track);
                            var Rendered = await InstrumentRenderCache.OpenTrackAsync(
                                new InstrumentCacheRequest(Plan, Track, Session.Info, Descriptor, ProjectRoot, Profile.BlockSize, Request.CacheMode),
                                () => Session.OpenTrackAsync(Track, CancellationToken),
                                CancellationToken);
                            Sources.Add(Rendered.Source);
                            foreach (var Asset in Rendered.Assets)
                            {
                                AssetManifests[Asset.Id] = new AssetManifest(Asset.Id, Asset.Path, Asset.Sha256);
                            }

                            TrackRenderers.Add(new TrackRendererManifest(
                                Track.Id,
                                Rendered.Provenance.Backend,
                                Rendered.Provenance.Preset,
                                Rendered.Provenance.ParametersSha256,
                                Session.Info.Determinism,
                                Session.Info.Version,
                                Session.Info.ImplementationSha256));
                            TrackCaches.Add(new TrackCacheManifest(
                                Track.Id,
                                Rendered.Status,
                                Rendered.CacheKey,
                                string.IsNullOrEmpty(Rendered.AudioSha256) ? null : Rendered.AudioSha256));
                        }

                        if (Track.AudioClips.Count > 0)
                        {
                            var Rendered = SampleRenderer.OpenTrackSource(Plan, Track, Assets, ProjectRoot);
                            Sources.Add(Rendered.Source);
                            foreach (var Asset in Rendered.Assets)
                            {
                                AssetManifests[Asset.Id] = new AssetManifest(Asset.Id, Asset.Path, Asset.Sha256);
                            }
                        }

                        IAudioBlockSource Source = Sources.Count switch
                        {
                            0 => new SilentBlockSource(Plan.SampleRate, Plan.LengthSamples),
                            1 => Sources[0],
                            _ => new SummingBlockSource(Sources),
                        };
                        if (Range.IsPartial)
                        {
                            Source = new RangeBlockSource(Source, Range.StartSample, Range.EndSample - Range.StartSample);
                        }

                        OwnedSources.Add(Source);
                        TrackAudio.Add(new TrackBlockSource(Track.Id, Source, Track.Mixer));
                        SourceRegistered = true;
                    }
                    finally
                    {
                        if (!SourceRegistered)
                        {
                            foreach (var Source in Sources)
                            {
                                Source.Dispose();
                            }
                        }
                    }
                }

                var RenderLength = Range.IsPartial ? Range.EndSample - Range.StartSample : Plan.LengthSamples;
                var ShiftedAutomation = ShiftAutomation(Plan.Automation, Range.StartSample, Range.EndSample, Range.IsPartial);
                var MasterPath = Path.Combine(JobDirectory, "Master.wav");
                var StemPaths = Plan.Tracks.ToDictionary(
                    Item => Item.Id,
                    Item => Path.Combine(JobDirectory, $"Stem.{GetSafeFileName(Item.Id)}.wav"),
                    StringComparer.Ordinal);
                var BusPaths = Plan.Buses
                    .Where(Item => Item.Id != "Bus.Master")
                    .ToDictionary(
                        Item => Item.Id,
                        Item => Path.Combine(JobDirectory, $"Bus.{GetSafeFileName(Item.Id)}.wav"),
                        StringComparer.Ordinal);
                var MixOutputs = new StreamingMixOutputs(MasterPath, StemPaths, BusPaths, Profile.BitDepth, Profile.Seed);
                if (HasPluginEffects)
                {
                    var PluginService = Plugins ?? throw new InvalidOperationException("Plugin effects require configured plugin hosting services.");
                    var Routed = await new PluginRoutingMixer(PluginService).MixAsync(Plan, TrackAudio, Assets, Profile.BlockSize, MixOutputs, JobDirectory, CancellationToken);
                    Mix = Routed.Mix;
                    PluginEffects = Routed.Effects;
                }
                else
                {
                    Mix = Mixer.MixToFiles(TrackAudio, Plan.Buses, ShiftedAutomation, RenderLength, Plan.MaximumTailSamples, Profile.BlockSize, MixOutputs);
                }
            }
            finally
            {
                foreach (var Source in OwnedSources)
                {
                    Source.Dispose();
                }

                foreach (var Session in OwnedSessions)
                {
                    await Session.DisposeAsync();
                }
            }

            var MasterName = "Master.wav";
            var MidiName = "Song.mid";
            MidiExporter.WriteSong(Plan, Path.Combine(JobDirectory, MidiName));
            RemoveIntermediates(JobDirectory);

            var AnalysisSections = ShiftSections(Plan.Sections, Range.StartSample, Range.EndSample, Range.IsPartial);
            var Analysis = AudioAnalyzer.AnalyzeFile(Path.Combine(JobDirectory, MasterName), AnalysisSections);
            if (Request.AnalyzeLoudness)
            {
                Analysis = Analysis with
                {
                    Loudness = await FfmpegTool.AnalyzeLoudnessAsync(FfmpegCapabilities!, Path.Combine(JobDirectory, MasterName), CancellationToken),
                };
            }

            var AnalysisName = "Analysis.json";
            File.WriteAllText(Path.Combine(JobDirectory, AnalysisName), JsonSerializer.Serialize(Analysis, GetJsonOptions()) + Environment.NewLine);
            string? FlacName = null;
            if (Request.ExportFlac)
            {
                FlacName = "Master.flac";
                await FfmpegTool.EncodeFlacAsync(FfmpegCapabilities!, Path.Combine(JobDirectory, MasterName), Path.Combine(JobDirectory, FlacName), CancellationToken);
            }

            var ManifestName = "RenderManifest.json";
            var Outputs = Directory.EnumerateFiles(JobDirectory)
                .Where(Item => !Item.EndsWith(ManifestName, StringComparison.OrdinalIgnoreCase))
                .OrderBy(Item => Item, StringComparer.Ordinal)
                .Select(Item => new OutputManifest(GetOutputKind(Item), Path.GetFileName(Item), GetFileHash(Item)))
                .ToArray();
            var Warnings = new List<string>();
            if (Range.IsPartial)
            {
                Warnings.Add("Song.mid contains the full project; phase-two range selection applies to audio outputs and analysis.");
                Warnings.Add("Instrument-source tails crossing the range end are cropped before mixer effects.");
            }

            var Manifest = new RenderManifest(
                Project.ProjectId,
                Project.SchemaVersion,
                ProjectHash,
                ProjectFileSha256,
                Plan.ProfileId,
                Plan.SampleRate,
                Profile.BlockSize,
                Profile.BitDepth,
                Profile.Seed,
                Plan.PulsesPerQuarter,
                new RenderRangeManifest(Range.Kind, Range.SectionId, Range.StartSample, Range.EndSample),
                new ProjectSnapshotManifest(SnapshotName, ProjectFileSha256),
                GetAssemblyVersion(typeof(ProjectCompiler)),
                GetAssemblyVersion(typeof(StreamingMixer)),
                RuntimeInformation.FrameworkDescription,
                RuntimeInformation.OSDescription,
                RuntimeInformation.ProcessArchitecture.ToString(),
                GetFluidSynthManifest(RendererInfos),
                FfmpegCapabilities is null ? null : new ExternalToolManifest(Path.GetFileName(FfmpegCapabilities.ExecutablePath), FfmpegCapabilities.VersionText, FfmpegCapabilities.ExecutableSha256),
                TrackRenderers.OrderBy(Item => Item.TrackId, StringComparer.Ordinal).ToArray(),
                new RenderCacheManifest(
                    Request.CacheMode,
                    TrackCaches.Count(Item => Item.Status == "Hit"),
                    TrackCaches.Count(Item => Item.Status == "Miss"),
                    TrackCaches.Count(Item => Item.Status == "Bypassed"),
                    TrackCaches.OrderBy(Item => Item.TrackId, StringComparer.Ordinal).ToArray()),
                AssetManifests.Values.OrderBy(Item => Item.Id, StringComparer.Ordinal).ToArray(),
                Outputs,
                Warnings,
                PluginEffects);
            File.WriteAllText(Path.Combine(JobDirectory, ManifestName), JsonSerializer.Serialize(Manifest, GetJsonOptions()) + Environment.NewLine);
            Directory.Move(JobDirectory, OutputDirectory);
            return new RenderOutcome(
                OutputDirectory,
                Path.Combine(OutputDirectory, MasterName),
                Path.Combine(OutputDirectory, MidiName),
                Path.Combine(OutputDirectory, AnalysisName),
                Path.Combine(OutputDirectory, ManifestName),
                Path.Combine(OutputDirectory, SnapshotName),
                FlacName is null ? null : Path.Combine(OutputDirectory, FlacName),
                Mix.Peak,
                Manifest.ProjectHash);
        }
        catch
        {
            if (Directory.Exists(JobDirectory))
            {
                Directory.Delete(JobDirectory, true);
            }

            throw;
        }
    }

    private static RenderRange GetRange(ProjectDocument Project, RenderPlan Plan, RenderRequest Request)
    {
        if (Request.SectionId is not null)
        {
            var Section = Plan.Sections.FirstOrDefault(Item => Item.Id == Request.SectionId)
                ?? throw new ArgumentException($"Section '{Request.SectionId}' does not exist.", nameof(Request));
            return new RenderRange("Section", Section.Id, Section.StartSample, Section.EndSample, true);
        }

        if (Request.StartBar is not null || Request.EndBar is not null)
        {
            var StartBar = Request.StartBar ?? 1;
            var EndBar = Request.EndBar ?? throw new ArgumentException("--EndBar is required for a bar range.", nameof(Request));
            if (StartBar < 1 || EndBar <= StartBar)
            {
                throw new ArgumentException("A render bar range needs StartBar >= 1 and EndBar > StartBar.", nameof(Request));
            }

            var Positions = new MusicalPositionCalculator(Project.MeterMap, Project.TimeBase.PulsesPerQuarter);
            var Timeline = new TempoTimeline(Project.TempoMap, Positions, Plan.SampleRate);
            var Start = Timeline.ToSample(Positions.ToQuarter(new MusicalPosition { Bar = StartBar, Beat = 1, Tick = 0 }));
            var End = Timeline.ToSample(Positions.ToQuarter(new MusicalPosition { Bar = EndBar, Beat = 1, Tick = 0 }));
            return new RenderRange("Bars", null, Start, End, true);
        }

        return new RenderRange("Full", null, 0, Plan.LengthSamples, false);
    }

    private static IReadOnlyList<CompiledAutomationLane> ShiftAutomation(IReadOnlyList<CompiledAutomationLane> Lanes, long Start, long End, bool IsPartial)
    {
        if (!IsPartial)
        {
            return Lanes;
        }

        return Lanes.Select(Lane =>
        {
            var Points = Lane.Points.Where(Item => Item.Sample >= Start && Item.Sample <= End)
                .Select(Item => Item with { Sample = Item.Sample - Start })
                .ToList();
            var Before = Lane.Points.LastOrDefault(Item => Item.Sample < Start);
            if (Before is not null)
            {
                Points.Insert(0, Before with { Sample = 0 });
            }

            return Lane with { Points = Points.Count == 0 ? [new CompiledAutomationPoint(0, Lane.Points[0].Value)] : Points };
        }).ToArray();
    }

    private static IReadOnlyList<CompiledSection> ShiftSections(IReadOnlyList<CompiledSection> Sections, long Start, long End, bool IsPartial)
    {
        if (!IsPartial)
        {
            return Sections;
        }

        return Sections.Where(Item => Item.EndSample > Start && Item.StartSample < End)
            .Select(Item => Item with
            {
                StartSample = Math.Max(0, Item.StartSample - Start),
                EndSample = Math.Min(End - Start, Item.EndSample - Start),
            })
            .ToArray();
    }

    private static void RemoveIntermediates(string JobDirectory)
    {
        foreach (var Temporary in Directory.EnumerateFiles(JobDirectory, "*.raw.wav").Concat(Directory.EnumerateFiles(JobDirectory, "Track_*.mid")))
        {
            File.Delete(Temporary);
        }
    }

    private static JsonSerializerOptions GetJsonOptions() => new() { WriteIndented = true };

    private static string GetFileHash(string Path) => FileHash.GetSha256(Path);

    private static string GetAssemblyVersion(Type Type) => Type.Assembly.GetName().Version?.ToString() ?? "unknown";

    private static ExternalToolManifest? GetFluidSynthManifest(IReadOnlyDictionary<string, RendererBackendInfo> RendererInfos)
    {
        if (!RendererInfos.TryGetValue("FluidSynth", out var Info) || Info.ExecutablePath is null || Info.ExecutableVersion is null || Info.ExecutableSha256 is null)
        {
            return null;
        }

        return new ExternalToolManifest(Path.GetFileName(Info.ExecutablePath), Info.ExecutableVersion, Info.ExecutableSha256);
    }

    private static string GetSafeFileName(string Value) => string.Concat(Value.Select(Character => char.IsLetterOrDigit(Character) || Character is '-' or '_' ? Character : '_'));

    private static string GetOutputKind(string Path) => System.IO.Path.GetExtension(Path).ToLowerInvariant() switch
    {
        ".wav" when System.IO.Path.GetFileName(Path).StartsWith("Stem.", StringComparison.Ordinal) => "Stem",
        ".wav" when System.IO.Path.GetFileName(Path).StartsWith("Bus.", StringComparison.Ordinal) => "BusStem",
        ".wav" => "Master",
        ".flac" => "Flac",
        ".mid" => "Midi",
        ".json" when System.IO.Path.GetFileName(Path) == "ProjectSnapshot.json" => "ProjectSnapshot",
        ".json" => "Analysis",
        _ => "Artifact",
    };

    private sealed record RenderRange(string Kind, string? SectionId, long StartSample, long EndSample, bool IsPartial);
}
