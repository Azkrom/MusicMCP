using System.Text.Json.Serialization;

namespace MusicMcp.Domain;

public sealed record ProjectDocument
{
    [JsonPropertyName("$Schema")]
    public string Schema { get; init; } = "https://musicmcp.local/schema/project-0.1.json";

    public required string SchemaVersion { get; init; }

    public required string ProjectId { get; init; }

    public ProjectMetadata Metadata { get; init; } = new();

    public TimeBase TimeBase { get; init; } = new();

    public required IReadOnlyList<TempoChange> TempoMap { get; init; }

    public required IReadOnlyList<MeterChange> MeterMap { get; init; }

    public IReadOnlyList<PaletteEntry> Palette { get; init; } = [];

    public required IReadOnlyList<Pattern> Patterns { get; init; }

    public required IReadOnlyList<Track> Tracks { get; init; }

    public IReadOnlyList<Bus> Buses { get; init; } = [];

    public IReadOnlyList<AutomationLane> Automation { get; init; } = [];

    public Arrangement Arrangement { get; init; } = new();

    public required IReadOnlyList<RenderProfile> RenderProfiles { get; init; }

    public IReadOnlyList<ProjectAsset> Assets { get; init; } = [];
}

public sealed record ProjectMetadata
{
    public string Title { get; init; } = "Untitled";

    public string? Artist { get; init; }

    public string? CreatedAtUtc { get; init; }

    public string? ModifiedAtUtc { get; init; }
}

public sealed record TimeBase
{
    public int PulsesPerQuarter { get; init; } = 960;
}

public sealed record MusicalPosition
{
    public int Bar { get; init; } = 1;

    public int Beat { get; init; } = 1;

    public int Tick { get; init; }
}

public sealed record TempoChange
{
    public required MusicalPosition At { get; init; }

    public double Bpm { get; init; }

    public string Curve { get; init; } = "Step";
}

public sealed record MeterChange
{
    public required MusicalPosition At { get; init; }

    public int Numerator { get; init; }

    public int Denominator { get; init; }
}

public sealed record PaletteEntry
{
    public required string Id { get; init; }

    public string Family { get; init; } = "Instrument";

    public string Role { get; init; } = "Unspecified";
}

public sealed record Pattern
{
    public required string Id { get; init; }

    public required string LengthQ { get; init; }

    public IReadOnlyList<NoteEvent> NoteEvents { get; init; } = [];

    public IReadOnlyList<DrumHit> DrumHits { get; init; } = [];
}

public sealed record NoteEvent
{
    public required string Id { get; init; }

    public required string Pitch { get; init; }

    public required string OffsetQ { get; init; }

    public required string DurationQ { get; init; }

    public int Velocity { get; init; } = 80;

    public string? Articulation { get; init; }
}

public sealed record DrumHit
{
    public required string Id { get; init; }

    public required string Sound { get; init; }

    public required string OffsetQ { get; init; }

    public string DurationQ { get; init; } = "1/8";

    public int Velocity { get; init; } = 90;

    public string? Articulation { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double GainDb { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double Pan { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double TuneCents { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long SampleStartOffsetSamples { get; init; }

    public double? DecayMs { get; init; }
}

public sealed record Track
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public string Kind { get; init; } = "Instrument";

    public string? InstrumentRef { get; init; }

    public IReadOnlyList<PatternClip> Clips { get; init; } = [];

    public IReadOnlyList<AudioClip> AudioClips { get; init; } = [];

    public MixerChannel Mixer { get; init; } = new();
}

public sealed record PatternClip
{
    public required string Id { get; init; }

    public required string PatternRef { get; init; }

    public required MusicalPosition At { get; init; }

    public int Repetitions { get; init; } = 1;

    public int Transpose { get; init; }
}

public sealed record AudioClip
{
    public required string Id { get; init; }

    public required string AssetRef { get; init; }

    public required MusicalPosition At { get; init; }

    public int SourceOffsetSamples { get; init; }

    public int? DurationSamples { get; init; }

    public double GainDb { get; init; }

    public int FadeInSamples { get; init; }

    public int FadeOutSamples { get; init; }
}

public sealed record MixerChannel
{
    public double VolumeDb { get; init; }

    public double Pan { get; init; }

    public IReadOnlyList<EffectDefinition> Inserts { get; init; } = [];

    public IReadOnlyList<SendDefinition> Sends { get; init; } = [];

    public string OutputBusRef { get; init; } = "Bus.Master";
}

public sealed record EffectDefinition
{
    public required string Id { get; init; }

    public required string Type { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Bypass { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Mix { get; init; }

    public IReadOnlyDictionary<string, double> Parameters { get; init; } = new Dictionary<string, double>();

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PluginRenderBinding? Plugin { get; init; }
}

public sealed record SendDefinition
{
    public required string BusRef { get; init; }

    public double LevelDb { get; init; } = -12;

    public string Position { get; init; } = "PostFader";
}

public sealed record Bus
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public MixerChannel Mixer { get; init; } = new();
}

public sealed record AutomationLane
{
    public required string Id { get; init; }

    public required string Target { get; init; }

    public string Interpolation { get; init; } = "Linear";

    public required IReadOnlyList<AutomationPoint> Points { get; init; }
}

public sealed record AutomationPoint
{
    public required MusicalPosition At { get; init; }

    public double Value { get; init; }
}

public sealed record Arrangement
{
    public IReadOnlyList<Section> Sections { get; init; } = [];

    public IReadOnlyList<Marker> Markers { get; init; } = [];
}

public sealed record Section
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public required MusicalPosition At { get; init; }

    public int LengthBars { get; init; }
}

public sealed record Marker
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public required MusicalPosition At { get; init; }
}

public sealed record RenderProfile
{
    public required string Id { get; init; }

    public int SampleRate { get; init; } = 48_000;

    public int BlockSize { get; init; } = 512;

    public int BitDepth { get; init; } = 24;

    public int Seed { get; init; }

    public double MaximumTailSeconds { get; init; } = 4;

    public required IReadOnlyList<RenderBinding> Bindings { get; init; }
}

public sealed record RenderBinding
{
    public required string PaletteRef { get; init; }

    public string Backend { get; init; } = "FluidSynth";

    public string? AssetRef { get; init; }

    public string? Preset { get; init; }

    public IReadOnlyDictionary<string, double>? Parameters { get; init; }

    public SamplerDefinition? Sampler { get; init; }

    public PluginRenderBinding? Plugin { get; init; }

    public int Bank { get; init; }

    public int Program { get; init; }

    public IReadOnlyDictionary<string, int> DrumMap { get; init; } = new Dictionary<string, int>();
}

public sealed record PluginRenderBinding
{
    public required string Format { get; init; }

    public required string PluginId { get; init; }

    public string? ClassId { get; init; }

    public required string PackageSha256 { get; init; }

    public required string BinarySha256 { get; init; }

    public string PackageManifestFormat { get; init; } = "MusicMcpPluginPackageManifestV1";

    public string DescriptorFormat { get; init; } = "MusicMcpPluginDescriptorV1";

    public required string DescriptorSha256 { get; init; }

    public string? StateAssetRef { get; init; }

    public IReadOnlyDictionary<string, double> Parameters { get; init; } = new Dictionary<string, double>();
}

public sealed record SamplerDefinition
{
    public required IReadOnlyList<SamplerZone> Zones { get; init; }
}

public sealed record SamplerZone
{
    public required string Id { get; init; }

    public required string AssetRef { get; init; }

    public required string RootPitch { get; init; }

    public string LowPitch { get; init; } = "C-1";

    public string HighPitch { get; init; } = "G9";

    public int MinimumVelocity { get; init; } = 1;

    public int MaximumVelocity { get; init; } = 127;

    public string Articulation { get; init; } = "Default";

    public string? RoundRobinGroup { get; init; }

    public int RoundRobinIndex { get; init; }

    public string? ChokeGroup { get; init; }

    public bool OneShot { get; init; }

    public double GainDb { get; init; }

    public double TuneCents { get; init; }

    public double Pan { get; init; }

    public int SourceStartSample { get; init; }

    public int? SourceEndSample { get; init; }

    public int? LoopStartSample { get; init; }

    public int? LoopEndSample { get; init; }
}

public sealed record ProjectAsset
{
    public required string Id { get; init; }

    public required string Kind { get; init; }

    public required string Path { get; init; }

    public string? Sha256 { get; init; }

    public string? License { get; init; }

    public string? Source { get; init; }

    public int? SampleRate { get; init; }

    public int? Channels { get; init; }
}
