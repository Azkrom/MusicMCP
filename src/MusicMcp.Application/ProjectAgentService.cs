using System.Collections.Concurrent;
using MusicMcp.Compiler;
using MusicMcp.Composition;
using MusicMcp.Domain;
using MusicMcp.Midi;
using MusicMcp.Interchange;
using MusicMcp.IO;
using MusicMcp.ProjectModel;
using MusicMcp.Validation;

namespace MusicMcp.Application;

public sealed class ProjectAgentService(
    ProjectWorkspace Workspace,
    ProjectLoader ProjectLoader,
    ProjectValidator ProjectValidator,
    ProjectCompiler ProjectCompiler,
    MidiExporter MidiExporter,
    MidiImporter MidiImporter,
    ChordVoicer ChordVoicer,
    PatternTransformer PatternTransformer,
    BeatMaterializer BeatMaterializer,
    SamplerAuthoringService SamplerAuthoring,
    InterchangeExporter InterchangeExporter,
    InterchangeImporter? Importer = null)
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> ProjectLocks = new(StringComparer.OrdinalIgnoreCase);

    public ProjectMutationResult Create(ProjectCreateRequest Request)
    {
        if (!double.IsFinite(Request.Bpm) || Request.Bpm is < 20 or > 400)
        {
            throw new ArgumentOutOfRangeException(nameof(Request.Bpm), "Bpm must be between 20 and 400.");
        }

        var Path = Workspace.ResolveFile(Request.ProjectPath, false);
        if (File.Exists(Path))
        {
            throw new IOException($"Project already exists: {Request.ProjectPath}");
        }

        var Project = new ProjectDocument
        {
            Schema = "https://musicmcp.local/schema/project-0.4.json",
            SchemaVersion = "0.4.0",
            ProjectId = Request.ProjectId ?? $"Project.{Guid.NewGuid():N}",
            Metadata = new ProjectMetadata { Title = Request.Title, CreatedAtUtc = DateTimeOffset.UtcNow.ToString("O") },
            TempoMap = [new TempoChange { At = new MusicalPosition(), Bpm = Request.Bpm }],
            MeterMap = [new MeterChange { At = new MusicalPosition(), Numerator = 4, Denominator = 4 }],
            Patterns = [],
            Tracks = [],
            Buses = [new Bus { Id = "Bus.Master", Name = "Master" }],
            RenderProfiles = [new RenderProfile { Id = "Profile.Preview", Bindings = [] }],
        };
        var Revision = ProjectLoader.GetCompositionHash(Project);
        WriteAtomic(Path, Project, false);
        return new ProjectMutationResult(true, Request.ProjectPath, string.Empty, Revision, ["Created project."], []);
    }

    public ProjectInspection Inspect(string ProjectPath, string? PatternId = null, int MaximumEvents = 200)
    {
        MaximumEvents = Math.Clamp(MaximumEvents, 0, 2_000);
        var FullPath = Workspace.ResolveFile(ProjectPath);
        var Project = ProjectLoader.Load(FullPath);
        var Validation = ProjectValidator.Validate(Project, FullPath);
        if (PatternId is not null && !Project.Patterns.Any(Item => Item.Id == PatternId))
        {
            throw new ArgumentException($"Pattern '{PatternId}' does not exist.", nameof(PatternId));
        }

        var Remaining = MaximumEvents;
        var Truncated = false;
        var Patterns = Project.Patterns
            .Where(Item => PatternId is null || Item.Id == PatternId)
            .Select(Item =>
            {
                var Notes = Item.NoteEvents.Take(Remaining).ToArray();
                Remaining -= Notes.Length;
                var Hits = Item.DrumHits.Take(Remaining).ToArray();
                Remaining -= Hits.Length;
                Truncated |= Notes.Length < Item.NoteEvents.Count || Hits.Length < Item.DrumHits.Count;
                return new PatternInspection(Item.Id, Item.LengthQ, Item.NoteEvents.Count, Item.DrumHits.Count, Notes, Hits);
            }).ToArray();
        return new ProjectInspection(
            ProjectPath,
            Project.ProjectId,
            Project.Metadata.Title,
            ProjectLoader.GetCompositionHash(Project),
            Validation.IsValid,
            Validation.Diagnostics,
            Project.Tracks.Select(Item => new TrackInspection(Item.Id, Item.Name, Item.Kind, Item.InstrumentRef, Item.Clips.Count, Item.AudioClips.Count, Item.Mixer)).ToArray(),
            Patterns,
            Project.Arrangement.Sections,
            Project.TempoMap,
            Project.MeterMap,
            MaximumEvents - Remaining,
            Truncated);
    }

    public ValidationResult Validate(string ProjectPath, bool RenderReady = false, string? ProfileId = null)
    {
        var FullPath = Workspace.ResolveFile(ProjectPath);
        return ProjectValidator.Validate(ProjectLoader.Load(FullPath), FullPath, RenderReady, ProfileId);
    }

    public ProjectMutationResult Apply(ProjectApplyRequest Request)
    {
        return Mutate(Request.ProjectPath, Request.ExpectedRevision, Request.DryRun, Project =>
        {
            var Changes = new List<string>();
            foreach (var Operation in Request.Operations)
            {
                Project = ApplyOperation(Project, Operation, Changes);
            }

            return (Project, (IReadOnlyList<string>)Changes);
        });
    }

    public ProjectMutationResult WriteMusic(MusicWriteRequest Request)
    {
        return Mutate(Request.ProjectPath, Request.ExpectedRevision, Request.DryRun, Project =>
        {
            var Patterns = Project.Patterns.ToList();
            var Index = Patterns.FindIndex(Item => Item.Id == Request.PatternId);
            if (Index < 0)
            {
                throw new ArgumentException($"Pattern '{Request.PatternId}' does not exist.", nameof(Request));
            }

            var Pattern = Patterns[Index];
            var Notes = Request.Mode switch
            {
                "Append" => Pattern.NoteEvents.Concat(Request.Notes ?? []).ToArray(),
                "ReplaceAll" => Request.Notes ?? [],
                _ => throw new ArgumentException("Mode must be Append or ReplaceAll.", nameof(Request)),
            };
            var Hits = Request.Mode == "Append"
                ? Pattern.DrumHits.Concat(Request.DrumHits ?? []).ToArray()
                : Request.DrumHits ?? [];
            Patterns[Index] = Pattern with { NoteEvents = Notes, DrumHits = Hits };
            return (Project with { Patterns = Patterns }, (IReadOnlyList<string>)[
                $"{Request.Mode} wrote {Request.Notes?.Count ?? 0} notes and {Request.DrumHits?.Count ?? 0} drum hits to {Request.PatternId}."
            ]);
        });
    }

    public BeatWriteResult WriteBeat(BeatWriteRequest Request)
    {
        BeatMaterialization? Materialized = null;
        var ReplacedHitCount = 0;
        var Mutation = Mutate(Request.ProjectPath, Request.ExpectedRevision, Request.DryRun, Project =>
        {
            var Patterns = Project.Patterns.ToList();
            var Index = Patterns.FindIndex(Item => Item.Id == Request.PatternId);
            if (Index < 0)
            {
                throw new ArgumentException($"Pattern '{Request.PatternId}' does not exist.", nameof(Request));
            }

            var Pattern = Patterns[Index];
            Materialized = BeatMaterializer.Materialize(new BeatMaterializeOptions(
                Project.ProjectId,
                Pattern.Id,
                Pattern.LengthQ,
                Project.TimeBase.PulsesPerQuarter,
                Request.StepQ,
                Request.Lanes,
                Request.SwingPercent,
                Request.StartQ,
                Request.EndQ,
                Request.Seed,
                Request.IdPrefix,
                Request.Groove));

            var GeneratedIds = Materialized.Hits.Select(Item => Item.Id).ToHashSet(StringComparer.Ordinal);
            if (Pattern.NoteEvents.Any(Item => GeneratedIds.Contains(Item.Id)))
            {
                throw new InvalidOperationException("BeatWrite generated an ID already used by a pitched note. Change IdPrefix.");
            }

            IReadOnlyList<DrumHit> Preserved;
            switch (Request.Mode)
            {
                case "Append":
                    if (Pattern.DrumHits.Any(Item => GeneratedIds.Contains(Item.Id)))
                    {
                        throw new InvalidOperationException("BeatWrite Append generated an existing drum-hit ID. Change IdPrefix or use MergeById.");
                    }

                    Preserved = Pattern.DrumHits;
                    break;
                case "ReplaceAllDrums":
                    ReplacedHitCount = Pattern.DrumHits.Count;
                    Preserved = [];
                    break;
                case "ReplaceRange":
                    var Start = Rational.Parse(Materialized.Timing.StartQ);
                    var End = Rational.Parse(Materialized.Timing.EndQ);
                    Preserved = Pattern.DrumHits.Where(Item =>
                    {
                        var Offset = Rational.Parse(Item.OffsetQ);
                        return Offset < Start || Offset >= End;
                    }).ToArray();
                    ReplacedHitCount = Pattern.DrumHits.Count - Preserved.Count;
                    if (Preserved.Any(Item => GeneratedIds.Contains(Item.Id)))
                    {
                        throw new InvalidOperationException("BeatWrite ReplaceRange generated an ID used outside the selected range. Change IdPrefix.");
                    }

                    break;
                case "MergeById":
                    Preserved = Pattern.DrumHits.Where(Item => !GeneratedIds.Contains(Item.Id)).ToArray();
                    ReplacedHitCount = Pattern.DrumHits.Count - Preserved.Count;
                    break;
                default:
                    throw new ArgumentException("Mode must be Append, ReplaceAllDrums, ReplaceRange, or MergeById.", nameof(Request));
            }

            var Hits = Preserved.Concat(Materialized.Hits)
                .OrderBy(Item => Rational.Parse(Item.OffsetQ))
                .ThenBy(Item => Item.Sound, StringComparer.Ordinal)
                .ThenBy(Item => Item.Id, StringComparer.Ordinal)
                .ToArray();
            Patterns[Index] = Pattern with { DrumHits = Hits };
            return (Project with
            {
                Schema = "https://musicmcp.local/schema/project-0.4.json",
                SchemaVersion = "0.4.0",
                Patterns = Patterns,
            }, (IReadOnlyList<string>)[
                $"{Request.Mode} materialized {Materialized.Hits.Count} explicit drum hits in {Request.PatternId}; {Materialized.OmittedByProbability.Count} candidate hits were deterministically omitted."
            ]);
        });

        var Result = Materialized ?? throw new InvalidOperationException("BeatWrite did not materialize a result.");
        return new BeatWriteResult(
            Mutation,
            Result.Hits.Count,
            Result.OmittedByProbability.Count,
            Result.OmittedByProbability,
            ReplacedHitCount,
            Result.Timing);
    }

    public ProjectMutationResult WriteChords(ChordWriteRequest Request)
    {
        var Materialized = ChordVoicer.Materialize(Request.Chords, Request.Voicing ?? new ChordVoicingOptions());
        return Mutate(Request.ProjectPath, Request.ExpectedRevision, Request.DryRun, Project =>
        {
            var Patterns = Project.Patterns.ToList();
            var Index = Patterns.FindIndex(Item => Item.Id == Request.PatternId);
            if (Index < 0)
            {
                throw new ArgumentException($"Pattern '{Request.PatternId}' does not exist.", nameof(Request));
            }

            var Pattern = Patterns[Index];
            var Notes = Request.Mode switch
            {
                "Append" => Pattern.NoteEvents.Concat(Materialized.Notes).ToArray(),
                "ReplaceAll" => Materialized.Notes,
                "ReplaceRange" => ReplaceChordRange(Pattern.NoteEvents, Materialized.Notes),
                _ => throw new ArgumentException("Mode must be Append, ReplaceAll, or ReplaceRange.", nameof(Request)),
            };
            Patterns[Index] = Pattern with { NoteEvents = Notes };
            return (Project with { Patterns = Patterns }, (IReadOnlyList<string>)[
                $"{Request.Mode} materialized {Request.Chords.Count} chords as {Materialized.Notes.Count} explicit notes in {Request.PatternId}.",
                .. Materialized.Warnings,
            ]);
        });
    }

    public ProjectMutationResult TransformMusic(MusicTransformRequest Request)
    {
        return Mutate(Request.ProjectPath, Request.ExpectedRevision, Request.DryRun, Project =>
        {
            var Patterns = Project.Patterns.ToList();
            var Index = Patterns.FindIndex(Item => Item.Id == Request.PatternId);
            if (Index < 0)
            {
                throw new ArgumentException($"Pattern '{Request.PatternId}' does not exist.", nameof(Request));
            }

            var Result = PatternTransformer.Transform(Patterns[Index], Project.TimeBase.PulsesPerQuarter, new PatternTransformOptions(
                Request.TransposeSemitones,
                Request.VelocityScale,
                Request.StartQ,
                Request.EndQ,
                Request.QuantizeGridQ,
                Request.InvertAroundPitch,
                Request.HumanizeTicks,
                Request.HumanizeVelocity,
                Request.Seed,
                Request.RepeatCount,
                Request.RepeatEveryQ,
                Request.ExtendPattern));
            Patterns[Index] = Result.Pattern;
            return (Project with { Patterns = Patterns }, (IReadOnlyList<string>)[
                $"Transformed {Result.AffectedNotes} notes and {Result.AffectedDrumHits} drum hits and created {Result.CreatedEvents} repeated events in {Request.PatternId}."
            ]);
        });
    }

    public MidiInspection InspectMidi(string MidiPath)
    {
        var FullPath = Workspace.ResolveFile(MidiPath);
        Workspace.RevalidateExistingFile(FullPath);
        return MidiImporter.Inspect(FullPath);
    }

    public MidiImportResult ImportMidi(MidiImportRequest Request)
    {
        var MidiPath = Workspace.ResolveFile(Request.MidiPath);
        var SourceSha256 = MusicMcp.IO.FileHash.GetSha256(MidiPath);
        Workspace.RevalidateExistingFile(MidiPath);
        var Imported = MidiImporter.ImportNotes(MidiPath, Request.SourceTrackIndex, Request.Channel, Request.IdPrefix);
        Workspace.RevalidateExistingFile(MidiPath);
        if (!string.Equals(SourceSha256, MusicMcp.IO.FileHash.GetSha256(MidiPath), StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("The MIDI source changed while it was being imported; retry against a stable file.");
        }

        var Mutation = Mutate(Request.ProjectPath, Request.ExpectedRevision, Request.DryRun, Project =>
        {
            var Patterns = Project.Patterns.ToList();
            var Index = Patterns.FindIndex(Item => Item.Id == Request.PatternId);
            if (Index < 0)
            {
                throw new ArgumentException($"Pattern '{Request.PatternId}' does not exist.", nameof(Request));
            }

            var Pattern = Patterns[Index];
            var CurrentLength = Rational.Parse(Pattern.LengthQ);
            var RequiredLength = Rational.Parse(Imported.RequiredPatternLengthQ);
            if (!Request.ExpandPattern && RequiredLength > CurrentLength)
            {
                throw new InvalidOperationException($"Imported notes require pattern length {RequiredLength}; enable ExpandPattern or import into a longer pattern.");
            }

            var Notes = Request.Mode switch
            {
                "Append" => Pattern.NoteEvents.Concat(Imported.Notes).ToArray(),
                "ReplaceAll" => Imported.Notes,
                _ => throw new ArgumentException("Mode must be Append or ReplaceAll.", nameof(Request)),
            };
            Patterns[Index] = Pattern with
            {
                LengthQ = Request.ExpandPattern && RequiredLength > CurrentLength ? RequiredLength.ToString() : Pattern.LengthQ,
                NoteEvents = Notes,
            };
            return (Project with { Patterns = Patterns }, (IReadOnlyList<string>)[
                $"{Request.Mode} imported {Imported.Notes.Count} notes from MIDI track {Imported.Source.TrackIndex}, channel {Imported.Source.Channel}, into {Request.PatternId}.",
                .. Imported.Warnings,
            ]);
        });
        return new MidiImportResult(Mutation, Imported.Source, Imported.Notes.Count, SourceSha256, Imported.Warnings);
    }

    public MidiExportResult ExportMidi(MidiExportRequest Request)
    {
        var ProjectPath = Workspace.ResolveFile(Request.ProjectPath);
        var OutputPath = Workspace.ResolveFile(Request.OutputPath, false);
        if (File.Exists(OutputPath))
        {
            throw new IOException($"MIDI output already exists: {Request.OutputPath}");
        }
        var Project = ProjectLoader.Load(ProjectPath);
        var Plan = ProjectCompiler.Compile(Project, Request.ProfileId);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(OutputPath)!);
        Workspace.RevalidateNewFile(OutputPath);
        MidiExporter.WriteSong(Plan, OutputPath);
        return new MidiExportResult(Workspace.GetRelativePath(OutputPath), ProjectLoader.GetCompositionHash(Project), Plan.Tracks.Count);
    }

    public InterchangeCapabilities GetInterchangeCapabilities() => InterchangeExporter.GetCapabilities();

    public InterchangeImportInspection InspectInterchange(InterchangeImportInspectRequest Request)
    {
        var SourcePath = Workspace.ResolveFile(Request.SourcePath);
        Workspace.RevalidateExistingFile(SourcePath);
        var Result = GetImporter().Inspect(Request.Format, SourcePath);
        Workspace.RevalidateExistingFile(SourcePath);
        return Result;
    }

    public InterchangeImportResult ImportInterchange(InterchangeImportRequest Request)
    {
        var SourcePath = Workspace.ResolveFile(Request.SourcePath);
        var OutputPath = Workspace.ResolveFile(Request.ProjectPath, false);
        if (File.Exists(OutputPath))
        {
            throw new IOException($"Project already exists: {Request.ProjectPath}");
        }

        var SourceHash = FileHash.GetSha256(SourcePath);
        Workspace.RevalidateExistingFile(SourcePath);
        var Imported = GetImporter().Import(Request.Format, SourcePath);
        Workspace.RevalidateExistingFile(SourcePath);
        if (!string.Equals(SourceHash, FileHash.GetSha256(SourcePath), StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("The interchange source changed while it was being imported; retry against a stable file.");
        }

        var Project = string.IsNullOrWhiteSpace(Request.ProjectId) ? Imported.Project : Imported.Project with { ProjectId = Request.ProjectId };
        var Validation = ProjectValidator.Validate(Project, OutputPath);
        if (!Validation.IsValid)
        {
            return new InterchangeImportResult(Request.ProjectPath, ProjectLoader.GetCompositionHash(Project), Imported.Inspection, Validation.Diagnostics);
        }

        WriteAtomic(OutputPath, Project, false);
        return new InterchangeImportResult(Workspace.GetRelativePath(OutputPath), ProjectLoader.GetCompositionHash(Project), Imported.Inspection, Validation.Diagnostics);
    }

    public InterchangeExportResult ExportInterchange(InterchangeExportRequest Request)
    {
        var ProjectPath = Workspace.ResolveFile(Request.ProjectPath);
        var OutputPath = Workspace.ResolveFile(Request.OutputPath, false);
        var RequiredExtension = Request.Format switch
        {
            "MusicXml" => ".musicxml",
            "DawProject" => ".dawproject",
            _ => throw new ArgumentException("Format must be MusicXml or DawProject.", nameof(Request)),
        };
        if (!Path.GetExtension(OutputPath).Equals(RequiredExtension, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"{Request.Format} output must use the {RequiredExtension} extension.", nameof(Request));
        }

        if (File.Exists(OutputPath))
        {
            throw new IOException($"Interchange output already exists: {Request.OutputPath}");
        }

        var Project = ProjectLoader.Load(ProjectPath);
        var Revision = ProjectLoader.GetCompositionHash(Project);
        if (!string.Equals(Revision, Request.ExpectedRevision, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Revision conflict: expected '{Request.ExpectedRevision}', current revision is '{Revision}'. Inspect the project and retry intentionally.");
        }

        var Plan = ProjectCompiler.Compile(Project, Request.ProfileId);
        Directory.CreateDirectory(Path.GetDirectoryName(OutputPath)!);
        Workspace.RevalidateNewFile(OutputPath);
        var Extension = RequiredExtension;
        var TemporaryPath = OutputPath[..^Extension.Length] + $".{Guid.NewGuid():N}.tmp" + Extension;
        try
        {
            Workspace.RevalidateNewFile(TemporaryPath);
            var Artifact = InterchangeExporter.Export(Project, Plan, Path.GetDirectoryName(ProjectPath)!, Request.Format, TemporaryPath);
            Workspace.RevalidateExistingFile(ProjectPath);
            var CurrentRevision = ProjectLoader.GetCompositionHash(ProjectLoader.Load(ProjectPath));
            if (!string.Equals(Revision, CurrentRevision, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("The project changed while interchange was being exported; retry against a stable revision.");
            }

            Workspace.RevalidateExistingFile(TemporaryPath);
            Workspace.RevalidateNewFile(OutputPath);
            File.Move(TemporaryPath, OutputPath, false);
            return new InterchangeExportResult(
                Workspace.GetRelativePath(OutputPath),
                Revision,
                FileHash.GetSha256(OutputPath),
                new FileInfo(OutputPath).Length,
                Artifact with { IncludedFiles = Artifact.IncludedFiles.Select(Item => Item == Path.GetFileName(TemporaryPath) ? Path.GetFileName(OutputPath) : Item).ToArray() });
        }
        finally
        {
            if (File.Exists(TemporaryPath))
            {
                File.Delete(TemporaryPath);
            }
        }
    }

    public AssetCatalog GetCatalog(string ProjectPath) => new AssetCatalogService(ProjectLoader).GetCatalog(Workspace.ResolveFile(ProjectPath));

    public AudioAssetInspection InspectAudioAssets(AudioAssetInspectRequest Request)
    {
        var FullProjectPath = Workspace.ResolveFile(Request.ProjectPath);
        return SamplerAuthoring.InspectAudioAssets(FullProjectPath, Request);
    }

    public SamplerMapGenerateResult GenerateSamplerMap(SamplerMapGenerateRequest Request)
    {
        IReadOnlyList<SamplerZone> GeneratedZones = [];
        var Mutation = Mutate(Request.ProjectPath, Request.ExpectedRevision, Request.DryRun, Project =>
        {
            GeneratedZones = SamplerAuthoring.GenerateZones(Project, Request.Sources, Request.AutoKeyRanges);
            var Updated = SetSamplerBinding(Project, Request.ProfileId, Request.PaletteRef, Request.Mode, GeneratedZones, Request.Parameters);
            return (Updated, (IReadOnlyList<string>)[
                $"{Request.Mode} generated {GeneratedZones.Count} deterministic sampler zones for {Request.ProfileId}/{Request.PaletteRef}."
            ]);
        });
        return new SamplerMapGenerateResult(Mutation, GeneratedZones.Count, GeneratedZones);
    }

    public SfzInspection InspectSfz(SfzInspectRequest Request)
    {
        var FullProjectPath = Workspace.ResolveFile(Request.ProjectPath);
        return SamplerAuthoring.InspectSfz(FullProjectPath, Request);
    }

    public SfzImportResult ImportSfz(SfzImportRequest Request)
    {
        var FullProjectPath = Workspace.ResolveFile(Request.ProjectPath);
        var Plan = SamplerAuthoring.ReadSfz(FullProjectPath, Request);
        var AddedAssetCount = 0;
        var Mutation = Mutate(Request.ProjectPath, Request.ExpectedRevision, Request.DryRun, Project =>
        {
            var Assets = Project.Assets.ToList();
            var ExistingByPath = Assets.ToDictionary(Item => Item.Path.Replace('\\', '/'), OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var ExistingById = Assets.ToDictionary(Item => Item.Id, StringComparer.Ordinal);
            var AssetIdMap = new Dictionary<string, string>(StringComparer.Ordinal);
            AddedAssetCount = 0;
            foreach (var Asset in Plan.Assets)
            {
                if (ExistingByPath.TryGetValue(Asset.Path.Replace('\\', '/'), out var ExistingPathAsset))
                {
                    if (!string.IsNullOrWhiteSpace(ExistingPathAsset.Sha256) && !string.Equals(ExistingPathAsset.Sha256, Asset.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException($"Existing asset '{ExistingPathAsset.Id}' declares the same path with a different hash.");
                    }

                    AssetIdMap[Asset.Id] = ExistingPathAsset.Id;
                    continue;
                }

                if (ExistingById.ContainsKey(Asset.Id))
                {
                    throw new InvalidOperationException($"Generated SFZ asset ID '{Asset.Id}' collides with an existing asset; choose a different AssetIdPrefix.");
                }

                Assets.Add(Asset);
                ExistingById.Add(Asset.Id, Asset);
                ExistingByPath.Add(Asset.Path.Replace('\\', '/'), Asset);
                AssetIdMap[Asset.Id] = Asset.Id;
                AddedAssetCount++;
            }

            var Zones = Plan.Regions.Select(Item => Item.Zone with { AssetRef = AssetIdMap[Item.Zone.AssetRef] }).ToArray();
            var WithAssets = Project with { Assets = Assets };
            var Updated = SetSamplerBinding(WithAssets, Request.ProfileId, Request.PaletteRef, Request.Mode, Zones, Plan.Parameters);
            return (Updated, (IReadOnlyList<string>)[
                $"{Request.Mode} imported {Zones.Length} SFZ regions into {Request.ProfileId}/{Request.PaletteRef}.",
                $"Added {AddedAssetCount} content-addressed audio asset declarations from {Plan.RelativeSfzPath}."
            ]);
        });
        return new SfzImportResult(Mutation, Plan.Sha256, Plan.Regions.Count, AddedAssetCount, Plan.Warnings);
    }

    public InstrumentCatalog GetInstrumentCatalog() => new([
        new InstrumentBackendCatalogItem(
            "BuiltinSynth",
            false,
            "StrictOnPinnedRuntime",
            [
                new("Init", "Pure sine initialization preset."),
                new("WarmPad", "Slow, detuned stereo pad."),
                new("Bass", "Filtered square/sine bass."),
                new("Pluck", "Fast-decay saw/pulse pluck."),
                new("Lead", "Detuned pulse/saw lead."),
            ],
            BuiltinSynthDefinition.ParameterRanges.OrderBy(Item => Item.Key, StringComparer.Ordinal).Select(Item => new InstrumentParameterCatalogItem(Item.Key, Item.Value.Minimum, Item.Value.Maximum)).ToArray()),
        new InstrumentBackendCatalogItem(
            "FluidSynth",
            true,
            "StrictOnPinnedRuntime",
            [],
            []),
        new InstrumentBackendCatalogItem(
            LayeredSamplerDefinition.Backend,
            true,
            "StrictOnPinnedRuntime",
            [],
            LayeredSamplerDefinition.ParameterRanges.OrderBy(Item => Item.Key, StringComparer.Ordinal).Select(Item => new InstrumentParameterCatalogItem(Item.Key, Item.Value.Minimum, Item.Value.Maximum)).ToArray(),
            ["LogicalArticulations", "KeyZones", "VelocityLayers", "RoundRobin", "ChokeGroups", "PitchMapping", "ForwardLoops", "AdsrEnvelope", "OneShot"]),
        new InstrumentBackendCatalogItem(
            WavetableSynthDefinition.Backend,
            false,
            "StrictOnPinnedRuntime",
            WavetableSynthDefinition.Presets.OrderBy(Item => Item, StringComparer.Ordinal).Select(Item => new InstrumentPresetCatalogItem(Item, "Mip-selected harmonic wavetable preset.")).ToArray(),
            WavetableSynthDefinition.ParameterRanges.OrderBy(Item => Item.Key, StringComparer.Ordinal).Select(Item => new InstrumentParameterCatalogItem(Item.Key, Item.Value.Minimum, Item.Value.Maximum)).ToArray(),
            ["MipSelectedWavetables", "SeededStereoPhase", "Polyphony", "AdsrEnvelope"]),
    ]);

    private static ProjectDocument SetSamplerBinding(
        ProjectDocument Project,
        string ProfileId,
        string PaletteRef,
        string Mode,
        IReadOnlyList<SamplerZone> NewZones,
        IReadOnlyDictionary<string, double>? Parameters)
    {
        if (Mode is not ("Replace" or "Merge"))
        {
            throw new ArgumentException("Sampler map Mode must be Replace or Merge.", nameof(Mode));
        }

        if (!Project.Palette.Any(Item => Item.Id == PaletteRef))
        {
            throw new ArgumentException($"Palette entry '{PaletteRef}' does not exist.", nameof(PaletteRef));
        }

        var Profiles = Project.RenderProfiles.ToList();
        var ProfileIndex = Profiles.FindIndex(Item => Item.Id == ProfileId);
        if (ProfileIndex < 0)
        {
            throw new ArgumentException($"Render profile '{ProfileId}' does not exist.", nameof(ProfileId));
        }

        var Profile = Profiles[ProfileIndex];
        var Bindings = Profile.Bindings.ToList();
        var BindingIndex = Bindings.FindIndex(Item => Item.PaletteRef == PaletteRef);
        var Existing = BindingIndex < 0 ? null : Bindings[BindingIndex];
        var Zones = Mode == "Merge" ? (Existing?.Sampler?.Zones ?? []).Concat(NewZones).ToArray() : NewZones.ToArray();
        if (Zones.Select(Item => Item.Id).Distinct(StringComparer.Ordinal).Count() != Zones.Length)
        {
            throw new InvalidOperationException("The merged sampler map contains duplicate zone IDs; use distinct IDs or Replace mode.");
        }

        if (Zones.Length is < 1 or > 1_024)
        {
            throw new InvalidOperationException("The resulting sampler map must contain between 1 and 1024 zones.");
        }

        var Binding = new RenderBinding
        {
            PaletteRef = PaletteRef,
            Backend = LayeredSamplerDefinition.Backend,
            Parameters = Parameters ?? Existing?.Parameters,
            Sampler = new SamplerDefinition { Zones = Zones },
            DrumMap = Existing?.DrumMap ?? new Dictionary<string, int>(),
        };
        if (BindingIndex < 0)
        {
            Bindings.Add(Binding);
        }
        else
        {
            Bindings[BindingIndex] = Binding;
        }

        Profiles[ProfileIndex] = Profile with { Bindings = Bindings };
        return Project with
        {
            Schema = "https://musicmcp.local/schema/project-0.4.json",
            SchemaVersion = "0.4.0",
            RenderProfiles = Profiles,
        };
    }

    private ProjectMutationResult Mutate(
        string ProjectPath,
        string ExpectedRevision,
        bool DryRun,
        Func<ProjectDocument, (ProjectDocument Project, IReadOnlyList<string> Changes)> Action)
    {
        var FullPath = Workspace.ResolveFile(ProjectPath);
        var Gate = ProjectLocks.GetOrAdd(FullPath, _ => new SemaphoreSlim(1, 1));
        Gate.Wait();
        try
        {
            var Current = ProjectLoader.Load(FullPath);
            var PreviousRevision = ProjectLoader.GetCompositionHash(Current);
            if (!string.Equals(PreviousRevision, ExpectedRevision, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Revision conflict: expected '{ExpectedRevision}', current revision is '{PreviousRevision}'. Inspect the project and retry intentionally.");
            }

            var (Updated, Changes) = Action(Current);
            Updated = Updated with { Metadata = Updated.Metadata with { ModifiedAtUtc = DateTimeOffset.UtcNow.ToString("O") } };
            var Validation = ProjectValidator.Validate(Updated, FullPath);
            var NewRevision = ProjectLoader.GetCompositionHash(Updated);
            if (Validation.IsValid && !DryRun)
            {
                WriteAtomic(FullPath, Updated, true);
            }

            return new ProjectMutationResult(Validation.IsValid && !DryRun, ProjectPath, PreviousRevision, NewRevision, Changes, Validation.Diagnostics);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static ProjectDocument ApplyOperation(ProjectDocument Project, ProjectOperation Operation, List<string> Changes)
    {
        switch (Operation.Type)
        {
            case "SetTempo":
                var At = Operation.At ?? new MusicalPosition();
                var Tempos = Project.TempoMap.Where(Item => Item.At != At).Append(new TempoChange { At = At, Bpm = Operation.Bpm ?? throw Missing("Bpm") })
                    .OrderBy(Item => Item.At.Bar).ThenBy(Item => Item.At.Beat).ThenBy(Item => Item.At.Tick).ToArray();
                Changes.Add($"Set tempo at {At.Bar}:{At.Beat}:{At.Tick}.");
                return Project with { TempoMap = Tempos };
            case "AddPattern":
                var PatternId = Required(Operation.Id, "Id");
                Changes.Add($"Added pattern {PatternId}.");
                return Project with { Patterns = Project.Patterns.Append(new Pattern { Id = PatternId, LengthQ = Required(Operation.LengthQ, "LengthQ") }).ToArray() };
            case "RemovePattern":
                Changes.Add($"Removed pattern {Operation.Id}.");
                return Project with { Patterns = Project.Patterns.Where(Item => Item.Id != Required(Operation.Id, "Id")).ToArray() };
            case "AddTrack":
                var TrackId = Required(Operation.Id, "Id");
                Changes.Add($"Added track {TrackId}.");
                return Project with { Tracks = Project.Tracks.Append(new Track { Id = TrackId, Name = Operation.Name ?? TrackId, Kind = Operation.Kind ?? "Instrument", InstrumentRef = Operation.InstrumentRef }).ToArray() };
            case "RemoveTrack":
                Changes.Add($"Removed track {Operation.Id}.");
                return Project with { Tracks = Project.Tracks.Where(Item => Item.Id != Required(Operation.Id, "Id")).ToArray() };
            case "SetMixer":
                var MixerTrackId = Required(Operation.Id, "Id");
                var Tracks = Project.Tracks.Select(Item => Item.Id == MixerTrackId ? Item with
                {
                    Mixer = Item.Mixer with { VolumeDb = Operation.VolumeDb ?? Item.Mixer.VolumeDb, Pan = Operation.Pan ?? Item.Mixer.Pan },
                } : Item).ToArray();
                if (!Tracks.Any(Item => Item.Id == MixerTrackId))
                {
                    throw new ArgumentException($"Track '{MixerTrackId}' does not exist.");
                }

                Changes.Add($"Updated mixer for {MixerTrackId}.");
                return Project with { Tracks = Tracks };
            case "AddSection":
                var SectionId = Required(Operation.Id, "Id");
                var Section = new Section { Id = SectionId, Name = Operation.Name ?? SectionId, At = Operation.At ?? throw Missing("At"), LengthBars = Operation.LengthBars ?? throw Missing("LengthBars") };
                Changes.Add($"Added section {SectionId}.");
                return Project with { Arrangement = Project.Arrangement with { Sections = Project.Arrangement.Sections.Append(Section).ToArray() } };
            default:
                throw new ArgumentException($"Unsupported project operation '{Operation.Type}'.");
        }
    }

    private void WriteAtomic(string Path, ProjectDocument Project, bool Overwrite)
    {
        Workspace.RevalidateNewFile(Path);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        Workspace.RevalidateNewFile(Path);
        var TemporaryPath = Path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            Workspace.RevalidateNewFile(TemporaryPath);
            File.WriteAllText(TemporaryPath, ProjectLoader.Format(Project));
            Workspace.RevalidateExistingFile(TemporaryPath);
            Workspace.RevalidateNewFile(Path);
            File.Move(TemporaryPath, Path, Overwrite);
        }
        finally
        {
            if (File.Exists(TemporaryPath))
            {
                File.Delete(TemporaryPath);
            }
        }
    }

    private static IReadOnlyList<NoteEvent> ReplaceChordRange(IReadOnlyList<NoteEvent> Existing, IReadOnlyList<NoteEvent> Replacement)
    {
        var Start = Replacement.Min(Item => Rational.Parse(Item.OffsetQ));
        var End = Replacement.Max(Item => Rational.Parse(Item.OffsetQ) + Rational.Parse(Item.DurationQ));
        return Existing.Where(Item =>
        {
            var ItemStart = Rational.Parse(Item.OffsetQ);
            var ItemEnd = ItemStart + Rational.Parse(Item.DurationQ);
            return ItemEnd <= Start || ItemStart >= End;
        }).Concat(Replacement).ToArray();
    }

    private static string Required(string? Value, string Name) => string.IsNullOrWhiteSpace(Value) ? throw Missing(Name) : Value;

    private InterchangeImporter GetImporter() => Importer ?? new InterchangeImporter(new MusicXmlImporter(), new DawProjectImporter());

    private static ArgumentException Missing(string Name) => new($"Operation field '{Name}' is required.");
}
