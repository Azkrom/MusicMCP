using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using MusicMcp.Domain;
using ProjectNoteEvent = MusicMcp.Domain.NoteEvent;

namespace MusicMcp.Midi;

public sealed record MidiTempoSummary(long Tick, double Bpm);

public sealed record MidiMeterSummary(long Tick, int Numerator, int Denominator);

public sealed record MidiTrackSummary(
    int TrackIndex,
    string Name,
    int Channel,
    bool IsDrums,
    int NoteCount,
    long StartTick,
    long EndTick,
    int? Program);

public sealed record MidiInspection(
    int PulsesPerQuarter,
    int PhysicalTrackCount,
    int NoteCount,
    IReadOnlyList<MidiTrackSummary> Tracks,
    IReadOnlyList<MidiTempoSummary> TempoMap,
    IReadOnlyList<MidiMeterSummary> MeterMap,
    IReadOnlyList<string> Warnings);

public sealed record MidiNoteImport(
    IReadOnlyList<ProjectNoteEvent> Notes,
    string RequiredPatternLengthQ,
    MidiTrackSummary Source,
    IReadOnlyList<string> Warnings);

public sealed class MidiImporter
{
    public const long MaximumMidiBytes = 64L * 1024 * 1024;
    public const int MaximumMidiEvents = 1_000_000;
    public const int MaximumImportedNotes = 100_000;

    public MidiInspection Inspect(string Path)
    {
        var File = Read(Path);
        var PulsesPerQuarter = GetPulsesPerQuarter(File);
        var Chunks = File.GetTrackChunks().ToArray();
        var TrackSummaries = GetTrackSummaries(Chunks);
        var Tempo = new List<MidiTempoSummary>();
        var Meter = new List<MidiMeterSummary>();
        foreach (var Chunk in Chunks)
        {
            long Tick = 0;
            foreach (var Event in Chunk.Events)
            {
                Tick = checked(Tick + Event.DeltaTime);
                if (Event is SetTempoEvent TempoEvent)
                {
                    Tempo.Add(new MidiTempoSummary(Tick, 60_000_000d / TempoEvent.MicrosecondsPerQuarterNote));
                }
                else if (Event is TimeSignatureEvent MeterEvent)
                {
                    Meter.Add(new MidiMeterSummary(Tick, MeterEvent.Numerator, MeterEvent.Denominator));
                }
            }
        }

        var Warnings = new List<string>();
        if (Tempo.Count == 0)
        {
            Warnings.Add("The MIDI file contains no tempo event; MIDI convention implies 120 BPM.");
        }

        if (Meter.Count == 0)
        {
            Warnings.Add("The MIDI file contains no time-signature event; MIDI convention implies 4/4.");
        }

        return new MidiInspection(
            PulsesPerQuarter,
            Chunks.Length,
            TrackSummaries.Sum(Item => Item.NoteCount),
            TrackSummaries,
            Tempo.OrderBy(Item => Item.Tick).ThenBy(Item => Item.Bpm).ToArray(),
            Meter.OrderBy(Item => Item.Tick).ThenBy(Item => Item.Numerator).ThenBy(Item => Item.Denominator).ToArray(),
            Warnings);
    }

    public MidiNoteImport ImportNotes(string Path, int? TrackIndex = null, int? Channel = null, string IdPrefix = "Midi")
    {
        if (string.IsNullOrWhiteSpace(IdPrefix) || IdPrefix.Length > 80 || IdPrefix.Any(Character => !(char.IsLetterOrDigit(Character) || Character is '.' or '-' or '_')))
        {
            throw new ArgumentException("IdPrefix must contain 1..80 letters, digits, dots, dashes, or underscores.", nameof(IdPrefix));
        }

        var File = Read(Path);
        var PulsesPerQuarter = GetPulsesPerQuarter(File);
        var Chunks = File.GetTrackChunks().ToArray();
        var Sources = GetTrackSummaries(Chunks);
        var Candidates = Sources
            .Where(Item => TrackIndex is null || Item.TrackIndex == TrackIndex)
            .Where(Item => Channel is null || Item.Channel == Channel)
            .ToArray();
        if (Candidates.Length != 1)
        {
            var Available = string.Join(", ", Sources.Select(Item => $"track {Item.TrackIndex}/channel {Item.Channel} ({Item.NoteCount} notes)"));
            throw new ArgumentException($"MIDI source selection matched {Candidates.Length} note streams. Select exactly one from: {Available}.");
        }

        var Source = Candidates[0];
        var Notes = Chunks[Source.TrackIndex].GetNotes()
            .Where(Item => (byte)Item.Channel == Source.Channel)
            .OrderBy(Item => Item.Time)
            .ThenBy(Item => (byte)Item.NoteNumber)
            .ThenBy(Item => Item.Length)
            .ThenBy(Item => (byte)Item.Velocity)
            .ToArray();
        if (Notes.Length > MaximumImportedNotes)
        {
            throw new InvalidDataException($"The selected MIDI stream contains {Notes.Length} notes, above the {MaximumImportedNotes} note import limit.");
        }

        var Result = new ProjectNoteEvent[Notes.Length];
        var MaximumEnd = Rational.One;
        for (var Index = 0; Index < Notes.Length; Index++)
        {
            var Note = Notes[Index];
            var Offset = new Rational(Note.Time, PulsesPerQuarter);
            var Duration = new Rational(Math.Max(1, Note.Length), PulsesPerQuarter);
            MaximumEnd = MaximumEnd >= Offset + Duration ? MaximumEnd : Offset + Duration;
            Result[Index] = new ProjectNoteEvent
            {
                Id = $"{IdPrefix}.T{Source.TrackIndex}.C{Source.Channel}.N{Index + 1:D5}",
                Pitch = GetPitchName((byte)Note.NoteNumber),
                OffsetQ = Offset.ToString(),
                DurationQ = Duration.ToString(),
                Velocity = Math.Clamp((int)(byte)Note.Velocity, 1, 127),
            };
        }

        return new MidiNoteImport(
            Result,
            MaximumEnd.ToString(),
            Source,
            ["Tempo, meter, controllers, program changes, pitch bend, lyrics, and markers were inspected but not imported into the target pattern."]);
    }

    private static MidiFile Read(string Path)
    {
        var Information = new FileInfo(Path);
        if (!Information.Exists)
        {
            throw new FileNotFoundException("MIDI file was not found.", Path);
        }

        if (Information.Length > MaximumMidiBytes)
        {
            throw new InvalidDataException($"MIDI file size {Information.Length} exceeds the {MaximumMidiBytes} byte limit.");
        }

        var File = MidiFile.Read(Path);
        var EventCount = File.GetTrackChunks().Sum(Item => (long)Item.Events.Count);
        if (EventCount > MaximumMidiEvents)
        {
            throw new InvalidDataException($"MIDI event count {EventCount} exceeds the {MaximumMidiEvents} event inspection limit.");
        }

        return File;
    }

    private static int GetPulsesPerQuarter(MidiFile File)
    {
        return File.TimeDivision is TicksPerQuarterNoteTimeDivision Division
            ? Division.TicksPerQuarterNote
            : throw new NotSupportedException("SMPTE MIDI time division is not supported for project import.");
    }

    private static IReadOnlyList<MidiTrackSummary> GetTrackSummaries(IReadOnlyList<TrackChunk> Chunks)
    {
        var Result = new List<MidiTrackSummary>();
        for (var TrackIndex = 0; TrackIndex < Chunks.Count; TrackIndex++)
        {
            var Chunk = Chunks[TrackIndex];
            var Name = Chunk.Events.OfType<SequenceTrackNameEvent>().FirstOrDefault()?.Text ?? $"Track {TrackIndex}";
            var Programs = GetPrograms(Chunk);
            foreach (var Group in Chunk.GetNotes().GroupBy(Item => (int)(byte)Item.Channel).OrderBy(Item => Item.Key))
            {
                var Notes = Group.ToArray();
                Result.Add(new MidiTrackSummary(
                    TrackIndex,
                    Name,
                    Group.Key,
                    Group.Key == 9,
                    Notes.Length,
                    Notes.Min(Item => Item.Time),
                    Notes.Max(Item => checked(Item.Time + Item.Length)),
                    Programs.TryGetValue(Group.Key, out var Program) ? Program : null));
            }
        }

        return Result;
    }

    private static IReadOnlyDictionary<int, int> GetPrograms(TrackChunk Chunk)
    {
        var Result = new Dictionary<int, int>();
        foreach (var Event in Chunk.Events.OfType<ProgramChangeEvent>())
        {
            Result.TryAdd((byte)Event.Channel, (byte)Event.ProgramNumber);
        }

        return Result;
    }

    private static string GetPitchName(int MidiNote)
    {
        string[] Names = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];
        return $"{Names[MidiNote % 12]}{(MidiNote / 12) - 1}";
    }
}
