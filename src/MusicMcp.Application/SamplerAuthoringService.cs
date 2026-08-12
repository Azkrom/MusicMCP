using System.Globalization;
using System.Text.RegularExpressions;
using MusicMcp.Analysis;
using MusicMcp.Audio;
using MusicMcp.Domain;
using MusicMcp.IO;
using MusicMcp.ProjectModel;

namespace MusicMcp.Application;

public sealed class SamplerAuthoringService(ProjectLoader ProjectLoader, AudioAnalyzer AudioAnalyzer)
{
    private const int MaximumAudioAssets = 256;
    private const int MaximumAnalyzedAssets = 16;
    private const double MaximumAnalyzedSeconds = 600;
    private const int MaximumSamplerZones = 1_024;
    private const int MaximumSfzBytes = 2 * 1024 * 1024;
    private static readonly Regex HeaderPattern = new("<(control|global|group|region)>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex OpcodePattern = new(
        @"(?<Key>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?<Value>.*?)(?=\s+[A-Za-z_][A-Za-z0-9_]*\s*=|$)",
        RegexOptions.Singleline | RegexOptions.CultureInvariant);
    private static readonly HashSet<string> SupportedOpcodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "default_path", "sample", "key", "lokey", "hikey", "pitch_keycenter", "lovel", "hivel",
        "musicmcp_articulation", "sw_label", "seq_length", "seq_position", "group", "off_by",
        "loop_mode", "loop_start", "loop_end", "volume", "tune", "pan", "offset", "end",
        "ampeg_attack", "ampeg_decay", "ampeg_sustain", "ampeg_release",
    };

    public AudioAssetInspection InspectAudioAssets(string FullProjectPath, AudioAssetInspectRequest Request)
    {
        var Project = ProjectLoader.Load(FullProjectPath);
        var RequestedIds = Request.AssetIds?.ToHashSet(StringComparer.Ordinal);
        if (RequestedIds is not null)
        {
            var Missing = RequestedIds.Except(Project.Assets.Select(Item => Item.Id), StringComparer.Ordinal).OrderBy(Item => Item, StringComparer.Ordinal).ToArray();
            if (Missing.Length > 0)
            {
                throw new ArgumentException($"Unknown asset IDs: {string.Join(", ", Missing)}.", nameof(Request));
            }
        }

        var Matches = Project.Assets
            .Where(Item => Item.Kind == "Audio" && (RequestedIds is null || RequestedIds.Contains(Item.Id)))
            .OrderBy(Item => Item.Id, StringComparer.Ordinal)
            .ToArray();
        if (Request.AnalyzeSignal && Matches.Length > MaximumAnalyzedAssets)
        {
            throw new ArgumentException($"Signal analysis is limited to {MaximumAnalyzedAssets} matched assets; select AssetIds or disable AnalyzeSignal.", nameof(Request));
        }

        var Limit = Math.Clamp(Request.MaximumAssets, 0, MaximumAudioAssets);
        var FileSystem = GetProjectFileSystem(FullProjectPath);
        var Items = Matches.Take(Limit).Select(Item => InspectAudioAsset(Item, FileSystem, Request.AnalyzeSignal)).ToArray();
        return new AudioAssetInspection(
            Project.ProjectId,
            ProjectLoader.GetCompositionHash(Project),
            Matches.Length,
            Items.Length,
            Items.Length < Matches.Length,
            Items);
    }

    public IReadOnlyList<SamplerZone> GenerateZones(ProjectDocument Project, IReadOnlyList<SamplerZoneSource> Sources, bool AutoKeyRanges)
    {
        if (Sources.Count is < 1 or > MaximumSamplerZones)
        {
            throw new ArgumentOutOfRangeException(nameof(Sources), $"Sampler maps require between 1 and {MaximumSamplerZones} sources.");
        }

        var Assets = Project.Assets.ToDictionary(Item => Item.Id, StringComparer.Ordinal);
        var Parsed = Sources.Select((Source, Index) =>
        {
            if (!Assets.TryGetValue(Source.AssetRef, out var Asset) || Asset.Kind != "Audio")
            {
                throw new ArgumentException($"Sampler source '{Source.AssetRef}' is not a declared Audio asset.", nameof(Sources));
            }

            var Root = Pitch.ParseMidiNote(Source.RootPitch);
            ValidateSource(Source);
            return new ParsedSource(Source, Index, Root,
                Source.LowPitch is null ? null : Pitch.ParseMidiNote(Source.LowPitch),
                Source.HighPitch is null ? null : Pitch.ParseMidiNote(Source.HighPitch));
        }).ToArray();

        var AutomaticRanges = new Dictionary<int, (int Low, int High)>();
        if (AutoKeyRanges)
        {
            foreach (var Group in Parsed.GroupBy(Item => new
            {
                Item.Source.Articulation,
                Item.Source.MinimumVelocity,
                Item.Source.MaximumVelocity,
                Item.Source.RoundRobinGroup,
            }))
            {
                var Roots = Group.Select(Item => Item.Root).Distinct().OrderBy(Item => Item).ToArray();
                for (var RootIndex = 0; RootIndex < Roots.Length; RootIndex++)
                {
                    var Low = RootIndex == 0 ? 0 : ((Roots[RootIndex - 1] + Roots[RootIndex]) / 2) + 1;
                    var High = RootIndex == Roots.Length - 1 ? 127 : (Roots[RootIndex] + Roots[RootIndex + 1]) / 2;
                    foreach (var Item in Group.Where(Item => Item.Root == Roots[RootIndex]))
                    {
                        AutomaticRanges[Item.Index] = (Low, High);
                    }
                }
            }
        }

        var Ids = new HashSet<string>(StringComparer.Ordinal);
        return Parsed.Select(Item =>
        {
            var Source = Item.Source;
            var Range = AutomaticRanges.GetValueOrDefault(Item.Index, (0, 127));
            var Low = Item.Low ?? Range.Item1;
            var High = Item.High ?? Range.Item2;
            if (Low > Item.Root || Item.Root > High)
            {
                throw new ArgumentException($"Sampler source '{Source.Id ?? (Item.Index + 1).ToString(CultureInfo.InvariantCulture)}' must satisfy LowPitch <= RootPitch <= HighPitch.", nameof(Sources));
            }

            var Id = Source.Id ?? $"Zone.Generated.{Item.Index + 1:D4}";
            if (string.IsNullOrWhiteSpace(Id) || !Ids.Add(Id))
            {
                throw new ArgumentException($"Sampler zone ID '{Id}' is empty or duplicated.", nameof(Sources));
            }

            return new SamplerZone
            {
                Id = Id,
                AssetRef = Source.AssetRef,
                RootPitch = FormatMidiNote(Item.Root),
                LowPitch = FormatMidiNote(Low),
                HighPitch = FormatMidiNote(High),
                MinimumVelocity = Source.MinimumVelocity,
                MaximumVelocity = Source.MaximumVelocity,
                Articulation = Source.Articulation,
                RoundRobinGroup = Source.RoundRobinGroup,
                RoundRobinIndex = Source.RoundRobinIndex,
                ChokeGroup = Source.ChokeGroup,
                OneShot = Source.OneShot,
                GainDb = Source.GainDb,
                TuneCents = Source.TuneCents,
                Pan = Source.Pan,
                SourceStartSample = Source.SourceStartSample,
                SourceEndSample = Source.SourceEndSample,
                LoopStartSample = Source.LoopStartSample,
                LoopEndSample = Source.LoopEndSample,
            };
        }).ToArray();
    }

    public SfzInspection InspectSfz(string FullProjectPath, SfzInspectRequest Request)
    {
        var Parsed = ParseSfz(FullProjectPath, Request.SfzPath, "Asset.Sfz", "Zone.Sfz");
        var Limit = Math.Clamp(Request.MaximumRegions, 0, MaximumSamplerZones);
        var Regions = Parsed.Regions.Take(Limit).Select(Item => new SfzRegionInspection(
            Item.Index,
            Item.SamplePath,
            Item.Zone.RootPitch,
            Item.Zone.LowPitch,
            Item.Zone.HighPitch,
            Item.Zone.MinimumVelocity,
            Item.Zone.MaximumVelocity,
            Item.Zone.Articulation,
            Item.SequenceLength,
            Item.SequencePosition,
            Item.Group,
            Item.OffBy)).ToArray();
        return new SfzInspection(
            Parsed.RelativeSfzPath,
            Parsed.Sha256,
            Parsed.Regions.Count,
            Regions.Length,
            Regions.Length < Parsed.Regions.Count,
            Regions,
            Parsed.Warnings);
    }

    internal SfzImportPlan ReadSfz(string FullProjectPath, SfzImportRequest Request) =>
        ParseSfz(FullProjectPath, Request.SfzPath, Request.AssetIdPrefix, Request.ZoneIdPrefix);

    private AudioAssetInspectionItem InspectAudioAsset(ProjectAsset Asset, WorkspaceFileSystem FileSystem, bool AnalyzeSignal)
    {
        var FullPath = FileSystem.ResolveExistingFile(Asset.Path);
        if (!Path.GetExtension(FullPath).Equals(".wav", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Audio asset '{Asset.Id}' is not a WAV file; the phase-nine inspector currently supports WAV only.");
        }

        var Hash = FileHash.GetSha256(FullPath);
        FileSystem.RevalidateExistingFile(FullPath);
        using var Source = new WavBlockSource(FullPath);
        var Item = new AudioAssetInspectionItem(
            Asset.Id,
            Asset.Path,
            Hash,
            string.IsNullOrWhiteSpace(Asset.Sha256) ? null : string.Equals(Hash, Asset.Sha256, StringComparison.OrdinalIgnoreCase),
            new FileInfo(FullPath).Length,
            Source.SampleRate,
            Source.Channels,
            Source.BitsPerSample,
            Source.SampleFormat,
            Source.Length,
            Source.Length / (double)Source.SampleRate,
            null);
        FileSystem.RevalidateExistingFile(FullPath);
        if (!AnalyzeSignal)
        {
            return Item;
        }

        if (Item.DurationSeconds > MaximumAnalyzedSeconds)
        {
            throw new InvalidDataException($"Audio asset '{Asset.Id}' exceeds the {MaximumAnalyzedSeconds}-second signal-analysis limit.");
        }

        var Analysis = AudioAnalyzer.AnalyzeFile(FullPath);
        FileSystem.RevalidateExistingFile(FullPath);
        if (!string.Equals(Hash, FileHash.GetSha256(FullPath), StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException($"Audio asset '{Asset.Id}' changed while it was being inspected; retry against a stable file.");
        }

        return Item with { Analysis = Analysis };
    }

    private static void ValidateSource(SamplerZoneSource Source)
    {
        if (Source.MinimumVelocity is < 1 or > 127 || Source.MaximumVelocity is < 1 or > 127 || Source.MinimumVelocity > Source.MaximumVelocity)
        {
            throw new ArgumentException("Sampler source velocity ranges must satisfy 1 <= MinimumVelocity <= MaximumVelocity <= 127.");
        }

        if (string.IsNullOrWhiteSpace(Source.Articulation) || Source.Articulation.Length > 128)
        {
            throw new ArgumentException("Sampler source articulations must be non-empty and at most 128 characters.");
        }

        if (Source.RoundRobinIndex is < 0 or > 1_023 || Source.RoundRobinGroup is null && Source.RoundRobinIndex != 0)
        {
            throw new ArgumentException("RoundRobinIndex must be 0..1023 and requires RoundRobinGroup.");
        }

        if (!double.IsFinite(Source.GainDb) || !double.IsFinite(Source.TuneCents) || !double.IsFinite(Source.Pan))
        {
            throw new ArgumentException("Sampler source gain, tuning, and pan must be finite.");
        }
    }

    private static SfzImportPlan ParseSfz(string FullProjectPath, string SfzPath, string AssetIdPrefix, string ZoneIdPrefix)
    {
        ValidatePrefix(AssetIdPrefix, nameof(AssetIdPrefix));
        ValidatePrefix(ZoneIdPrefix, nameof(ZoneIdPrefix));
        var FileSystem = GetProjectFileSystem(FullProjectPath);
        var FullSfzPath = FileSystem.ResolveExistingFile(SfzPath);
        var Info = new FileInfo(FullSfzPath);
        if (Info.Length > MaximumSfzBytes)
        {
            throw new InvalidDataException($"SFZ files are limited to {MaximumSfzBytes} bytes.");
        }

        var Sha256 = FileHash.GetSha256(FullSfzPath);
        FileSystem.RevalidateExistingFile(FullSfzPath);
        var Text = File.ReadAllText(FullSfzPath);
        FileSystem.RevalidateExistingFile(FullSfzPath);
        if (!string.Equals(Sha256, FileHash.GetSha256(FullSfzPath), StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("The SFZ source changed while it was being read; retry against a stable file.");
        }

        if (Text.Contains("#include", StringComparison.OrdinalIgnoreCase) || Text.Contains("#define", StringComparison.OrdinalIgnoreCase) || Text.Contains("/*", StringComparison.Ordinal))
        {
            throw new InvalidDataException("SFZ includes, macros, and block comments are not supported.");
        }

        Text = Regex.Replace(Text, @"//[^\r\n]*", string.Empty, RegexOptions.CultureInvariant);
        var HeaderMatches = HeaderPattern.Matches(Text);
        if (HeaderMatches.Count == 0)
        {
            throw new InvalidDataException("SFZ contains no supported headers.");
        }

        var Control = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var Global = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var Group = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var RegionOpcodes = new List<Dictionary<string, string>>();
        var Warnings = new List<string>();
        var WarnedOpcodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var GroupOrdinal = 0;
        for (var Index = 0; Index < HeaderMatches.Count; Index++)
        {
            var Header = HeaderMatches[Index].Groups[1].Value.ToLowerInvariant();
            var Start = HeaderMatches[Index].Index + HeaderMatches[Index].Length;
            var End = Index + 1 < HeaderMatches.Count ? HeaderMatches[Index + 1].Index : Text.Length;
            var Opcodes = ParseOpcodes(Text[Start..End], WarnedOpcodes, Warnings);
            switch (Header)
            {
                case "control":
                    MergeInto(Control, Opcodes);
                    break;
                case "global":
                    MergeInto(Global, Opcodes);
                    break;
                case "group":
                    GroupOrdinal++;
                    Group = new Dictionary<string, string>(Opcodes, StringComparer.OrdinalIgnoreCase);
                    break;
                case "region":
                    var Effective = new Dictionary<string, string>(Global, StringComparer.OrdinalIgnoreCase);
                    MergeInto(Effective, Group);
                    MergeInto(Effective, Opcodes);
                    Effective["__musicmcp_group_ordinal"] = GroupOrdinal.ToString(CultureInfo.InvariantCulture);
                    RegionOpcodes.Add(Effective);
                    if (RegionOpcodes.Count > MaximumSamplerZones)
                    {
                        throw new InvalidDataException($"SFZ files are limited to {MaximumSamplerZones} regions.");
                    }
                    break;
            }
        }

        if (RegionOpcodes.Count == 0)
        {
            throw new InvalidDataException("SFZ contains no regions.");
        }

        var TargetedGroups = RegionOpcodes.Select(Item => GetNullableInt(Item, "off_by")).Where(Item => Item.HasValue).Select(Item => Item!.Value).ToHashSet();
        var AssetsByPath = new Dictionary<string, ProjectAsset>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var ParsedRegions = new List<SfzParsedRegion>();
        var Parameters = GetEnvelopeParameters(RegionOpcodes, Warnings);
        for (var Index = 0; Index < RegionOpcodes.Count; Index++)
        {
            var Opcodes = RegionOpcodes[Index];
            var Sample = GetRequired(OpcodeValue(Opcodes, "sample"), "Every SFZ region requires sample.");
            var DefaultPath = OpcodeValue(Control, "default_path") ?? string.Empty;
            var CombinedPath = Path.Combine(DefaultPath.Replace('\\', Path.DirectorySeparatorChar), Sample.Replace('\\', Path.DirectorySeparatorChar));
            var FullSamplePath = FileSystem.ResolveExistingFile(CombinedPath);
            if (!Path.GetExtension(FullSamplePath).Equals(".wav", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"SFZ region {Index + 1} references '{Sample}'; only WAV samples are supported.");
            }

            var RelativeSamplePath = FileSystem.GetRelativePath(FullSamplePath);
            if (!AssetsByPath.TryGetValue(RelativeSamplePath, out var Asset))
            {
                var AssetHash = FileHash.GetSha256(FullSamplePath);
                FileSystem.RevalidateExistingFile(FullSamplePath);
                using var Source = new WavBlockSource(FullSamplePath);
                Asset = new ProjectAsset
                {
                    Id = $"{AssetIdPrefix}.{AssetHash[..12]}",
                    Kind = "Audio",
                    Path = RelativeSamplePath,
                    Sha256 = AssetHash,
                    Source = $"Imported from {FileSystem.GetRelativePath(FullSfzPath)}",
                    SampleRate = Source.SampleRate,
                    Channels = Source.Channels,
                };
                FileSystem.RevalidateExistingFile(FullSamplePath);
                if (!string.Equals(AssetHash, FileHash.GetSha256(FullSamplePath), StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException($"SFZ sample '{RelativeSamplePath}' changed while it was being inspected; retry against stable files.");
                }

                AssetsByPath.Add(RelativeSamplePath, Asset);
            }

            var Key = GetNullableNote(Opcodes, "key");
            var Root = GetNullableNote(Opcodes, "pitch_keycenter") ?? Key ?? 60;
            var Low = GetNullableNote(Opcodes, "lokey") ?? Key ?? 0;
            var High = GetNullableNote(Opcodes, "hikey") ?? Key ?? 127;
            var SequenceLength = GetNullableInt(Opcodes, "seq_length");
            var SequencePosition = GetNullableInt(Opcodes, "seq_position");
            if (SequenceLength is not null && (SequenceLength is < 1 or > 1_024) || SequencePosition is not null && (SequencePosition is < 1 || SequencePosition > (SequenceLength ?? 1_024)))
            {
                throw new InvalidDataException($"SFZ region {Index + 1} has an invalid sequence range.");
            }

            var GroupNumber = GetNullableInt(Opcodes, "group");
            var EnclosingGroup = GetInt(Opcodes, "__musicmcp_group_ordinal", 0);
            var OffBy = GetNullableInt(Opcodes, "off_by");
            var ChokeNumber = OffBy ?? (GroupNumber is int ExistingGroup && TargetedGroups.Contains(ExistingGroup) ? ExistingGroup : null);
            var LoopMode = OpcodeValue(Opcodes, "loop_mode")?.ToLowerInvariant();
            var LoopStart = GetNullableInt(Opcodes, "loop_start");
            var LoopEnd = GetNullableInt(Opcodes, "loop_end");
            var OneShot = LoopMode == "one_shot";
            if (OneShot)
            {
                LoopStart = null;
                LoopEnd = null;
            }
            else if (LoopStart.HasValue != LoopEnd.HasValue)
            {
                throw new InvalidDataException($"SFZ region {Index + 1} must provide loop_start and loop_end together.");
            }

            var Articulation = OpcodeValue(Opcodes, "musicmcp_articulation") ?? OpcodeValue(Opcodes, "sw_label") ?? "Default";
            var MinimumVelocity = GetInt(Opcodes, "lovel", 1);
            var MaximumVelocity = GetInt(Opcodes, "hivel", 127);
            var GainDb = GetDouble(Opcodes, "volume", 0);
            var TuneCents = GetDouble(Opcodes, "tune", 0);
            var SfzPan = GetDouble(Opcodes, "pan", 0);
            var SourceStart = GetInt(Opcodes, "offset", 0);
            int? SourceEndExclusive = GetNullableInt(Opcodes, "end") is int SourceEnd ? checked(SourceEnd + 1) : null;
            if (Low > Root || Root > High || MinimumVelocity is < 1 or > 127 || MaximumVelocity is < 1 or > 127 || MinimumVelocity > MaximumVelocity ||
                GainDb is < -120 or > 24 || TuneCents is < -2_400 or > 2_400 || SfzPan is < -100 or > 100 || SourceStart < 0 || SourceEndExclusive is int EndExclusive && EndExclusive <= SourceStart)
            {
                throw new InvalidDataException($"SFZ region {Index + 1} has a pitch, velocity, gain, tuning, pan, or sample range outside LayeredSampler limits.");
            }

            var Zone = new SamplerZone
            {
                Id = $"{ZoneIdPrefix}.{Index + 1:D4}",
                AssetRef = Asset.Id,
                RootPitch = FormatMidiNote(Root),
                LowPitch = FormatMidiNote(Low),
                HighPitch = FormatMidiNote(High),
                MinimumVelocity = MinimumVelocity,
                MaximumVelocity = MaximumVelocity,
                Articulation = Articulation,
                RoundRobinGroup = SequenceLength is > 1 ? $"Sfz.Sequence.Group{EnclosingGroup}" : null,
                RoundRobinIndex = SequenceLength is > 1 ? (SequencePosition ?? 1) - 1 : 0,
                ChokeGroup = ChokeNumber is null ? null : $"Sfz.Choke.{ChokeNumber.Value}",
                OneShot = OneShot,
                GainDb = GainDb,
                TuneCents = TuneCents,
                Pan = SfzPan / 100,
                SourceStartSample = SourceStart,
                SourceEndSample = SourceEndExclusive,
                LoopStartSample = LoopStart,
                LoopEndSample = LoopEnd is int LoopEndValue ? checked(LoopEndValue + 1) : null,
            };
            ParsedRegions.Add(new SfzParsedRegion(Index + 1, RelativeSamplePath, Zone, SequenceLength, SequencePosition, GroupNumber, OffBy));
        }

        if (RegionOpcodes.Any(Item => GetNullableInt(Item, "off_by") is not null))
        {
            Warnings.Add("SFZ off_by/group behavior is represented as symmetric sampler choke groups; trigger and release nuances are not preserved.");
        }

        return new SfzImportPlan(
            FileSystem.GetRelativePath(FullSfzPath),
            Sha256,
            ParsedRegions,
            AssetsByPath.Values.OrderBy(Item => Item.Id, StringComparer.Ordinal).ToArray(),
            Parameters,
            Warnings.Distinct(StringComparer.Ordinal).Take(64).ToArray());
    }

    private static IReadOnlyDictionary<string, double>? GetEnvelopeParameters(IReadOnlyList<Dictionary<string, string>> Regions, List<string> Warnings)
    {
        var Mapping = new Dictionary<string, (string Opcode, double Scale)>(StringComparer.Ordinal)
        {
            ["AttackMs"] = ("ampeg_attack", 1_000),
            ["DecayMs"] = ("ampeg_decay", 1_000),
            ["Sustain"] = ("ampeg_sustain", 0.01),
            ["ReleaseMs"] = ("ampeg_release", 1_000),
        };
        var Result = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var Pair in Mapping)
        {
            var Values = Regions.Where(Item => Item.ContainsKey(Pair.Value.Opcode)).Select(Item => GetDouble(Item, Pair.Value.Opcode, 0) * Pair.Value.Scale).Distinct().ToArray();
            if (Values.Length > 0)
            {
                Result[Pair.Key] = Values[0];
                if (Values.Length > 1)
                {
                    Warnings.Add($"Per-region {Pair.Value.Opcode} values differ; the first value is applied globally by LayeredSampler.");
                }
            }
        }

        return Result.Count == 0 ? null : Result;
    }

    private static Dictionary<string, string> ParseOpcodes(string Text, HashSet<string> WarnedOpcodes, List<string> Warnings)
    {
        var Result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match Match in OpcodePattern.Matches(Text))
        {
            var Key = Match.Groups["Key"].Value;
            var Value = Match.Groups["Value"].Value.Trim();
            if (!SupportedOpcodes.Contains(Key))
            {
                if (WarnedOpcodes.Add(Key) && Warnings.Count < 64)
                {
                    Warnings.Add($"Ignored unsupported SFZ opcode '{Key}'.");
                }

                continue;
            }

            Result[Key] = Value;
        }

        return Result;
    }

    private static void MergeInto(Dictionary<string, string> Target, IReadOnlyDictionary<string, string> Source)
    {
        foreach (var Pair in Source)
        {
            Target[Pair.Key] = Pair.Value;
        }
    }

    private static int? GetNullableNote(IReadOnlyDictionary<string, string> Opcodes, string Key)
    {
        var Value = OpcodeValue(Opcodes, Key);
        if (Value is null)
        {
            return null;
        }

        if (int.TryParse(Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var MidiNote) && MidiNote is >= 0 and <= 127)
        {
            return MidiNote;
        }

        return Pitch.ParseMidiNote(Value);
    }

    private static int GetInt(IReadOnlyDictionary<string, string> Opcodes, string Key, int Default) => GetNullableInt(Opcodes, Key) ?? Default;

    private static int? GetNullableInt(IReadOnlyDictionary<string, string> Opcodes, string Key)
    {
        var Value = OpcodeValue(Opcodes, Key);
        if (Value is null)
        {
            return null;
        }

        return int.TryParse(Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var Parsed)
            ? Parsed
            : throw new InvalidDataException($"SFZ opcode '{Key}' requires an integer, received '{Value}'.");
    }

    private static double GetDouble(IReadOnlyDictionary<string, string> Opcodes, string Key, double Default)
    {
        var Value = OpcodeValue(Opcodes, Key);
        if (Value is null)
        {
            return Default;
        }

        return double.TryParse(Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var Parsed) && double.IsFinite(Parsed)
            ? Parsed
            : throw new InvalidDataException($"SFZ opcode '{Key}' requires a finite number, received '{Value}'.");
    }

    private static string? OpcodeValue(IReadOnlyDictionary<string, string> Opcodes, string Key) => Opcodes.TryGetValue(Key, out var Value) ? Value : null;

    private static string GetRequired(string? Value, string Message) => string.IsNullOrWhiteSpace(Value) ? throw new InvalidDataException(Message) : Value;

    private static void ValidatePrefix(string Prefix, string Name)
    {
        if (string.IsNullOrWhiteSpace(Prefix) || Prefix.Length > 96 || Prefix.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException("ID prefixes must be non-empty, contain no whitespace, and be at most 96 characters.", Name);
        }
    }

    private static WorkspaceFileSystem GetProjectFileSystem(string FullProjectPath) =>
        new(Path.GetDirectoryName(Path.GetFullPath(FullProjectPath)) ?? throw new InvalidOperationException("Project path has no directory."));

    private static string FormatMidiNote(int MidiNote)
    {
        if (MidiNote is < 0 or > 127)
        {
            throw new ArgumentOutOfRangeException(nameof(MidiNote), "MIDI notes must be between 0 and 127.");
        }

        string[] Names = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];
        return $"{Names[MidiNote % 12]}{(MidiNote / 12) - 1}";
    }

    private sealed record ParsedSource(SamplerZoneSource Source, int Index, int Root, int? Low, int? High);
}

internal sealed record SfzParsedRegion(
    int Index,
    string SamplePath,
    SamplerZone Zone,
    int? SequenceLength,
    int? SequencePosition,
    int? Group,
    int? OffBy);

internal sealed record SfzImportPlan(
    string RelativeSfzPath,
    string Sha256,
    IReadOnlyList<SfzParsedRegion> Regions,
    IReadOnlyList<ProjectAsset> Assets,
    IReadOnlyDictionary<string, double>? Parameters,
    IReadOnlyList<string> Warnings);
