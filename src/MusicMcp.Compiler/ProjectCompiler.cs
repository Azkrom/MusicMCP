using MusicMcp.Domain;
using MusicMcp.Validation;

namespace MusicMcp.Compiler;

public sealed class ProjectCompiler(ProjectValidator Validator)
{
    public RenderPlan Compile(ProjectDocument Project, string? ProfileId = null)
    {
        var SelectedProfile = ProfileId is null
            ? Project.RenderProfiles.FirstOrDefault()
            : Project.RenderProfiles.FirstOrDefault(Item => Item.Id == ProfileId);
        var Validation = Validator.Validate(Project, ProfileId: SelectedProfile?.Id ?? ProfileId);
        if (!Validation.IsValid)
        {
            throw new ProjectCompilationException(Validation.Diagnostics);
        }

        var Profile = SelectedProfile ?? throw new ArgumentException($"Render profile '{ProfileId ?? "<default>"}' does not exist.", nameof(ProfileId));
        var PositionCalculator = new MusicalPositionCalculator(Project.MeterMap, Project.TimeBase.PulsesPerQuarter);
        var TempoTimeline = new TempoTimeline(Project.TempoMap, PositionCalculator, Profile.SampleRate);
        var Patterns = Project.Patterns.ToDictionary(Item => Item.Id, StringComparer.Ordinal);
        var Assets = Project.Assets.ToDictionary(Item => Item.Id, StringComparer.Ordinal);
        var Bindings = Profile.Bindings.ToDictionary(Item => Item.PaletteRef, StringComparer.Ordinal);
        var CompiledTracks = new List<CompiledTrack>(Project.Tracks.Count);

        foreach (var Track in Project.Tracks.OrderBy(Item => Item.Id, StringComparer.Ordinal))
        {
            RenderBinding? Binding = null;
            if (!string.Equals(Track.Kind, "Audio", StringComparison.Ordinal))
            {
                if (Track.InstrumentRef is null || !Bindings.TryGetValue(Track.InstrumentRef, out Binding))
                {
                    throw new ProjectCompilationException([
                        new Diagnostic("MUSIC_BINDING_MISSING", DiagnosticSeverity.Error, "/RenderProfiles", $"No binding exists for track '{Track.Id}' in profile '{Profile.Id}'.")
                    ]);
                }
            }

            var Notes = CompileNotes(Track, Binding, Patterns, PositionCalculator, TempoTimeline, Project.TimeBase.PulsesPerQuarter);
            var AudioClips = CompileAudioClips(Track, PositionCalculator, TempoTimeline);
            var NoteLength = Notes.Count == 0 ? 0 : Notes.Max(Item => Item.StartSample + Item.DurationSamples);
            var AudioLength = GetEstimatedAudioLength(AudioClips, Assets, Profile.SampleRate);
            CompiledTracks.Add(new CompiledTrack(
                Track.Id,
                Track.Name,
                Track.Kind,
                Track.InstrumentRef,
                CompileMixer(Track.Mixer),
                Binding,
                Notes,
                AudioClips,
                Math.Max(NoteLength, AudioLength)));
        }

        var CompiledTempo = Project.TempoMap
            .Select(Item =>
            {
                var Quarter = PositionCalculator.ToQuarter(Item.At);
                return new CompiledTempoChange(ToTick(Quarter, Project.TimeBase.PulsesPerQuarter), Quarter, Item.Bpm);
            })
            .OrderBy(Item => Item.Tick)
            .ToArray();
        var CompiledMeter = Project.MeterMap
            .Select(Item =>
            {
                var Quarter = PositionCalculator.ToQuarter(Item.At);
                return new CompiledMeterChange(ToTick(Quarter, Project.TimeBase.PulsesPerQuarter), Quarter, Item.Numerator, Item.Denominator);
            })
            .OrderBy(Item => Item.Tick)
            .ToArray();
        var Buses = Project.Buses.Select(Item => new CompiledBus(Item.Id, Item.Name, CompileMixer(Item.Mixer))).ToArray();
        var Automation = Project.Automation.Select(Item => new CompiledAutomationLane(
            Item.Id,
            Item.Target,
            Item.Interpolation,
            Item.Points.Select(Point => new CompiledAutomationPoint(TempoTimeline.ToSample(PositionCalculator.ToQuarter(Point.At)), Point.Value)).ToArray())).ToArray();
        var Sections = Project.Arrangement.Sections.Select(Item =>
        {
            var StartQuarter = PositionCalculator.ToQuarter(Item.At);
            var EndQuarter = PositionCalculator.ToQuarter(new MusicalPosition { Bar = Item.At.Bar + Item.LengthBars, Beat = 1, Tick = 0 });
            return new CompiledSection(Item.Id, Item.Name, TempoTimeline.ToSample(StartQuarter), TempoTimeline.ToSample(EndQuarter));
        }).ToArray();
        var TrackLength = CompiledTracks.Count == 0 ? 0 : CompiledTracks.Max(Item => Item.LengthSamples);
        var SectionLength = Sections.Length == 0 ? 0 : Sections.Max(Item => Item.EndSample);
        return new RenderPlan(
            Project.ProjectId,
            Project.TimeBase.PulsesPerQuarter,
            Profile.SampleRate,
            Profile.Id,
            Profile.Seed,
            checked((long)Math.Round(Profile.MaximumTailSeconds * Profile.SampleRate, MidpointRounding.ToEven)),
            CompiledTempo,
            CompiledMeter,
            CompiledTracks,
            Buses,
            Automation,
            Sections,
            Math.Max(TrackLength, SectionLength));
    }

    private static IReadOnlyList<CompiledNote> CompileNotes(
        Track Track,
        RenderBinding? Binding,
        IReadOnlyDictionary<string, Pattern> Patterns,
        MusicalPositionCalculator PositionCalculator,
        TempoTimeline TempoTimeline,
        int PulsesPerQuarter)
    {
        if (Binding is null)
        {
            return [];
        }

        var Notes = new List<CompiledNote>();
        foreach (var Clip in Track.Clips.OrderBy(Item => PositionCalculator.ToQuarter(Item.At)).ThenBy(Item => Item.Id, StringComparer.Ordinal))
        {
            var Pattern = Patterns[Clip.PatternRef];
            var PatternLength = Rational.Parse(Pattern.LengthQ);
            var ClipStart = PositionCalculator.ToQuarter(Clip.At);
            for (var Repetition = 0; Repetition < Clip.Repetitions; Repetition++)
            {
                var RepetitionStart = ClipStart + (PatternLength * Repetition);
                foreach (var Note in Pattern.NoteEvents)
                {
                    AddNote(Notes, Track.Id, Clip, Repetition, Note.Id, Pitch.ParseMidiNote(Note.Pitch) + Clip.Transpose, Note.Velocity, Note.Articulation ?? "Default", RepetitionStart + Rational.Parse(Note.OffsetQ), Rational.Parse(Note.DurationQ), TempoTimeline, PulsesPerQuarter);
                }

                foreach (var DrumHit in Pattern.DrumHits)
                {
                    if (!Binding.DrumMap.TryGetValue(DrumHit.Sound, out var MidiNote))
                    {
                        throw new ProjectCompilationException([
                            new Diagnostic("MUSIC_DRUM_MAP_MISSING", DiagnosticSeverity.Error, "/RenderProfiles", $"Drum sound '{DrumHit.Sound}' has no mapping for track '{Track.Id}'.")
                        ]);
                    }

                    AddNote(
                        Notes,
                        Track.Id,
                        Clip,
                        Repetition,
                        DrumHit.Id,
                        MidiNote,
                        DrumHit.Velocity,
                        DrumHit.Articulation ?? "Default",
                        RepetitionStart + Rational.Parse(DrumHit.OffsetQ),
                        Rational.Parse(DrumHit.DurationQ),
                        TempoTimeline,
                        PulsesPerQuarter,
                        CompiledEventKind.Drum,
                        DrumHit.Sound,
                        new CompiledEventExpression(DrumHit.GainDb, DrumHit.Pan, DrumHit.TuneCents, DrumHit.SampleStartOffsetSamples, DrumHit.DecayMs));
                }
            }
        }

        return Notes.OrderBy(Item => Item.StartTick).ThenBy(Item => Item.MidiNote).ThenBy(Item => Item.Id, StringComparer.Ordinal).ToArray();
    }

    private static void AddNote(
        List<CompiledNote> Notes,
        string TrackId,
        PatternClip Clip,
        int Repetition,
        string EventId,
        int MidiNote,
        int Velocity,
        string Articulation,
        Rational StartQuarter,
        Rational DurationQuarter,
        TempoTimeline TempoTimeline,
        int PulsesPerQuarter,
        CompiledEventKind EventKind = CompiledEventKind.Note,
        string? LogicalSound = null,
        CompiledEventExpression? Expression = null)
    {
        if (MidiNote is < 0 or > 127)
        {
            throw new ProjectCompilationException([
                new Diagnostic("MUSIC_PITCH_TRANSPOSE_RANGE", DiagnosticSeverity.Error, $"/Tracks/{TrackId}", $"Event '{EventId}' is outside MIDI range.")
            ]);
        }

        var EndQuarter = StartQuarter + DurationQuarter;
        var StartTick = ToTick(StartQuarter, PulsesPerQuarter);
        var EndTick = ToTick(EndQuarter, PulsesPerQuarter);
        var StartSample = TempoTimeline.ToSample(StartQuarter);
        var EndSample = TempoTimeline.ToSample(EndQuarter);
        Notes.Add(new CompiledNote(
            $"{TrackId}/{Clip.Id}/{Repetition}/{EventId}",
            MidiNote,
            Velocity,
            StartTick,
            Math.Max(1, EndTick - StartTick),
            StartSample,
            Math.Max(1, EndSample - StartSample),
            Articulation,
            EventKind,
            LogicalSound,
            Expression));
    }

    private static IReadOnlyList<CompiledAudioClip> CompileAudioClips(Track Track, MusicalPositionCalculator PositionCalculator, TempoTimeline TempoTimeline) =>
        Track.AudioClips
            .Select(Item => new CompiledAudioClip(
                Item.Id,
                Item.AssetRef,
                TempoTimeline.ToSample(PositionCalculator.ToQuarter(Item.At)),
                Item.SourceOffsetSamples,
                Item.DurationSamples,
                Item.GainDb,
                Item.FadeInSamples,
                Item.FadeOutSamples))
            .OrderBy(Item => Item.StartSample)
            .ThenBy(Item => Item.Id, StringComparer.Ordinal)
            .ToArray();

    private static long GetEstimatedAudioLength(IReadOnlyList<CompiledAudioClip> Clips, IReadOnlyDictionary<string, ProjectAsset> Assets, int OutputSampleRate)
    {
        long Result = 0;
        foreach (var Clip in Clips)
        {
            if (Clip.DurationSamples is not int Duration || !Assets.TryGetValue(Clip.AssetRef, out var Asset) || Asset.SampleRate is not int SourceSampleRate)
            {
                continue;
            }

            var OutputDuration = checked((long)Math.Round(Duration * (OutputSampleRate / (double)SourceSampleRate), MidpointRounding.ToEven));
            Result = Math.Max(Result, Clip.StartSample + OutputDuration);
        }

        return Result;
    }

    private static CompiledMixerChannel CompileMixer(MixerChannel Mixer) => new(
        Mixer.VolumeDb,
        Mixer.Pan,
        Mixer.Inserts.Select(Item => new CompiledEffect(Item.Id, Item.Type, Item.Parameters, Item.Bypass, Item.Mix ?? 1, Item.Plugin)).ToArray(),
        Mixer.Sends.Select(Item => new CompiledSend(Item.BusRef, Item.LevelDb, Item.Position)).ToArray(),
        Mixer.OutputBusRef);

    private static long ToTick(Rational Quarter, int PulsesPerQuarter) => (Quarter * PulsesPerQuarter).RoundToInt64();
}

public sealed class MusicalPositionCalculator
{
    private readonly MeterChange[] MeterMap;
    private readonly int PulsesPerQuarter;

    public MusicalPositionCalculator(IReadOnlyList<MeterChange> MeterMap, int PulsesPerQuarter)
    {
        this.MeterMap = MeterMap.OrderBy(Item => Item.At.Bar).ToArray();
        this.PulsesPerQuarter = PulsesPerQuarter;
    }

    public Rational ToQuarter(MusicalPosition Position)
    {
        if (Position.Bar < 1 || Position.Beat < 1 || Position.Tick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(Position), "Musical positions use one-based bars/beats and a non-negative tick.");
        }

        var Result = Rational.Zero;
        for (var Bar = 1; Bar < Position.Bar; Bar++)
        {
            var Meter = GetMeterAtBar(Bar);
            Result += new Rational(Meter.Numerator * 4L, Meter.Denominator);
        }

        var CurrentMeter = GetMeterAtBar(Position.Bar);
        if (Position.Beat > CurrentMeter.Numerator)
        {
            throw new ArgumentOutOfRangeException(nameof(Position), $"Beat {Position.Beat} exceeds meter {CurrentMeter.Numerator}/{CurrentMeter.Denominator} at bar {Position.Bar}.");
        }

        var BeatLength = new Rational(4, CurrentMeter.Denominator);
        var TicksPerBeat = (BeatLength * PulsesPerQuarter).RoundToInt64();
        if (Position.Tick >= TicksPerBeat)
        {
            throw new ArgumentOutOfRangeException(nameof(Position), $"Tick {Position.Tick} exceeds the beat resolution at bar {Position.Bar}.");
        }

        return Result + (BeatLength * (Position.Beat - 1)) + new Rational(Position.Tick, PulsesPerQuarter);
    }

    private MeterChange GetMeterAtBar(int Bar) => MeterMap.Last(Item => Item.At.Bar <= Bar);
}

public sealed class TempoTimeline
{
    private readonly TempoSegment[] Segments;
    private readonly int SampleRate;

    public TempoTimeline(IReadOnlyList<TempoChange> TempoMap, MusicalPositionCalculator PositionCalculator, int SampleRate)
    {
        Segments = TempoMap
            .Select(Item => new TempoSegment(PositionCalculator.ToQuarter(Item.At), Item.Bpm))
            .OrderBy(Item => Item.Quarter)
            .ToArray();
        this.SampleRate = SampleRate;
    }

    public long ToSample(Rational TargetQuarter)
    {
        decimal Seconds = 0;
        for (var Index = 0; Index < Segments.Length; Index++)
        {
            var Segment = Segments[Index];
            var NextQuarter = Index + 1 < Segments.Length ? Segments[Index + 1].Quarter : TargetQuarter;
            if (TargetQuarter <= Segment.Quarter)
            {
                break;
            }

            var EndQuarter = TargetQuarter < NextQuarter ? TargetQuarter : NextQuarter;
            var QuarterCount = EndQuarter - Segment.Quarter;
            Seconds += QuarterCount.ToDecimal() * (60m / (decimal)Segment.Bpm);
            if (TargetQuarter <= NextQuarter)
            {
                break;
            }
        }

        return decimal.ToInt64(decimal.Round(Seconds * SampleRate, 0, MidpointRounding.ToEven));
    }

    private sealed record TempoSegment(Rational Quarter, double Bpm);
}
