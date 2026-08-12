using MusicMcp.Domain;
using MusicMcp.Validation;

namespace MusicMcp.Compiler;

public sealed record RenderPlan(
    string ProjectId,
    int PulsesPerQuarter,
    int SampleRate,
    string ProfileId,
    int Seed,
    long MaximumTailSamples,
    IReadOnlyList<CompiledTempoChange> TempoMap,
    IReadOnlyList<CompiledMeterChange> MeterMap,
    IReadOnlyList<CompiledTrack> Tracks,
    IReadOnlyList<CompiledBus> Buses,
    IReadOnlyList<CompiledAutomationLane> Automation,
    IReadOnlyList<CompiledSection> Sections,
    long LengthSamples);

public sealed record CompiledTempoChange(long Tick, Rational Quarter, double Bpm);

public sealed record CompiledMeterChange(long Tick, Rational Quarter, int Numerator, int Denominator);

public sealed record CompiledTrack(
    string Id,
    string Name,
    string Kind,
    string? InstrumentRef,
    CompiledMixerChannel Mixer,
    RenderBinding? Binding,
    IReadOnlyList<CompiledNote> Notes,
    IReadOnlyList<CompiledAudioClip> AudioClips,
    long LengthSamples);

public sealed record CompiledNote(
    string Id,
    int MidiNote,
    int Velocity,
    long StartTick,
    long DurationTicks,
    long StartSample,
    long DurationSamples,
    string Articulation,
    CompiledEventKind EventKind = CompiledEventKind.Note,
    string? LogicalSound = null,
    CompiledEventExpression? Expression = null)
{
    public CompiledEventExpression Performance => Expression ?? CompiledEventExpression.Default;
}

public enum CompiledEventKind
{
    Note,
    Drum,
}

public sealed record CompiledEventExpression(
    double GainDb = 0,
    double Pan = 0,
    double TuneCents = 0,
    long SampleStartOffsetSamples = 0,
    double? DecayMs = null)
{
    public static CompiledEventExpression Default { get; } = new();

    public bool IsDefault => GainDb == 0 && Pan == 0 && TuneCents == 0 && SampleStartOffsetSamples == 0 && DecayMs is null;
}

public sealed record CompiledAudioClip(
    string Id,
    string AssetRef,
    long StartSample,
    int SourceOffsetSamples,
    int? DurationSamples,
    double GainDb,
    int FadeInSamples,
    int FadeOutSamples);

public sealed record CompiledMixerChannel(
    double VolumeDb,
    double Pan,
    IReadOnlyList<CompiledEffect> Inserts,
    IReadOnlyList<CompiledSend> Sends,
    string OutputBusRef);

public sealed record CompiledEffect(
    string Id,
    string Type,
    IReadOnlyDictionary<string, double> Parameters,
    bool Bypass = false,
    double Mix = 1,
    PluginRenderBinding? Plugin = null);

public sealed record CompiledSend(string BusRef, double LevelDb, string Position);

public sealed record CompiledBus(string Id, string Name, CompiledMixerChannel Mixer);

public sealed record CompiledAutomationLane(string Id, string Target, string Interpolation, IReadOnlyList<CompiledAutomationPoint> Points);

public sealed record CompiledAutomationPoint(long Sample, double Value);

public sealed record CompiledSection(string Id, string Name, long StartSample, long EndSample);

public sealed class ProjectCompilationException : Exception
{
    public ProjectCompilationException(IReadOnlyList<Diagnostic> Diagnostics)
        : base("The project cannot be compiled because validation failed.")
    {
        this.Diagnostics = Diagnostics;
    }

    public IReadOnlyList<Diagnostic> Diagnostics { get; }
}
