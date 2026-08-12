using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using MusicMcp.Domain;

namespace MusicMcp.Composition;

public sealed record PatternTransformOptions(
    int TransposeSemitones = 0,
    double VelocityScale = 1,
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

public sealed record PatternTransformResult(Pattern Pattern, int AffectedNotes, int AffectedDrumHits, int CreatedEvents);

public sealed class PatternTransformer
{
    public PatternTransformResult Transform(Pattern Pattern, int PulsesPerQuarter, PatternTransformOptions Options)
    {
        Validate(Options, PulsesPerQuarter);
        var PatternLength = Rational.Parse(Pattern.LengthQ);
        var Start = Options.StartQ is null ? Rational.Zero : Rational.Parse(Options.StartQ);
        var End = Options.EndQ is null ? PatternLength : Rational.Parse(Options.EndQ);
        if (Start < Rational.Zero || End <= Start || End > PatternLength)
        {
            throw new ArgumentOutOfRangeException(nameof(Options), "The transform selection must satisfy 0 <= StartQ < EndQ <= pattern length.");
        }

        var Grid = Options.QuantizeGridQ is null ? (Rational?)null : Rational.Parse(Options.QuantizeGridQ);
        if (Grid is not null && Grid <= Rational.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(Options), "QuantizeGridQ must be positive.");
        }

        var RepeatEvery = Options.RepeatEveryQ is null ? End - Start : Rational.Parse(Options.RepeatEveryQ);
        if (Options.RepeatCount > 1 && RepeatEvery <= Rational.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(Options), "RepeatEveryQ must be positive when repeating events.");
        }

        var Pivot = Options.InvertAroundPitch is null ? (int?)null : Pitch.ParseMidiNote(Options.InvertAroundPitch);
        var Notes = new List<NoteEvent>();
        var Hits = new List<DrumHit>();
        var SelectedNotes = 0;
        var SelectedHits = 0;
        var Created = 0;
        var NewLength = PatternLength;
        foreach (var Note in Pattern.NoteEvents)
        {
            var Offset = Rational.Parse(Note.OffsetQ);
            if (Offset < Start || Offset >= End)
            {
                Notes.Add(Note);
                continue;
            }

            SelectedNotes++;
            var Duration = Rational.Parse(Note.DurationQ);
            var Transformed = Note with
            {
                Pitch = TransformPitch(Note.Pitch, Pivot, Options.TransposeSemitones),
                OffsetQ = TransformOffset(Offset, Duration, PatternLength, Grid, Options, PulsesPerQuarter, Note.Id).ToString(),
                Velocity = TransformVelocity(Note.Velocity, Options, Note.Id),
            };
            AddRepeated(Transformed, Duration, Notes, ref NewLength, ref Created, Options, RepeatEvery);
        }

        foreach (var Hit in Pattern.DrumHits)
        {
            var Offset = Rational.Parse(Hit.OffsetQ);
            if (Offset < Start || Offset >= End)
            {
                Hits.Add(Hit);
                continue;
            }

            SelectedHits++;
            var Duration = Rational.Parse(Hit.DurationQ);
            var Transformed = Hit with
            {
                OffsetQ = TransformOffset(Offset, Duration, PatternLength, Grid, Options, PulsesPerQuarter, Hit.Id).ToString(),
                Velocity = TransformVelocity(Hit.Velocity, Options, Hit.Id),
            };
            AddRepeated(Transformed, Duration, Hits, ref NewLength, ref Created, Options, RepeatEvery);
        }

        if (!Options.ExtendPattern && NewLength > PatternLength)
        {
            throw new InvalidOperationException("The repeated events exceed the pattern; enable ExtendPattern or use a smaller repeat interval/count.");
        }

        EnsureUniqueIds(Notes.Select(Item => Item.Id).Concat(Hits.Select(Item => Item.Id)));
        var Updated = Pattern with
        {
            LengthQ = (Options.ExtendPattern ? NewLength : PatternLength).ToString(),
            NoteEvents = Notes.OrderBy(Item => Rational.Parse(Item.OffsetQ)).ThenBy(Item => Pitch.ParseMidiNote(Item.Pitch)).ThenBy(Item => Item.Id, StringComparer.Ordinal).ToArray(),
            DrumHits = Hits.OrderBy(Item => Rational.Parse(Item.OffsetQ)).ThenBy(Item => Item.Sound, StringComparer.Ordinal).ThenBy(Item => Item.Id, StringComparer.Ordinal).ToArray(),
        };
        return new PatternTransformResult(Updated, SelectedNotes, SelectedHits, Created);
    }

    private static void AddRepeated(NoteEvent Item, Rational Duration, List<NoteEvent> Destination, ref Rational NewLength, ref int Created, PatternTransformOptions Options, Rational RepeatEvery)
    {
        Destination.Add(Item);
        var Offset = Rational.Parse(Item.OffsetQ);
        NewLength = Max(NewLength, Offset + Duration);
        for (var Repeat = 1; Repeat < Options.RepeatCount; Repeat++)
        {
            var RepeatedOffset = Offset + (RepeatEvery * Repeat);
            Destination.Add(Item with { Id = $"{Item.Id}.Repeat.{Repeat}", OffsetQ = RepeatedOffset.ToString() });
            NewLength = Max(NewLength, RepeatedOffset + Duration);
            Created++;
        }
    }

    private static void AddRepeated(DrumHit Item, Rational Duration, List<DrumHit> Destination, ref Rational NewLength, ref int Created, PatternTransformOptions Options, Rational RepeatEvery)
    {
        Destination.Add(Item);
        var Offset = Rational.Parse(Item.OffsetQ);
        NewLength = Max(NewLength, Offset + Duration);
        for (var Repeat = 1; Repeat < Options.RepeatCount; Repeat++)
        {
            var RepeatedOffset = Offset + (RepeatEvery * Repeat);
            Destination.Add(Item with { Id = $"{Item.Id}.Repeat.{Repeat}", OffsetQ = RepeatedOffset.ToString() });
            NewLength = Max(NewLength, RepeatedOffset + Duration);
            Created++;
        }
    }

    private static Rational TransformOffset(Rational Offset, Rational Duration, Rational PatternLength, Rational? Grid, PatternTransformOptions Options, int PulsesPerQuarter, string Id)
    {
        var Result = Grid is null ? Offset : Quantize(Offset, Grid.Value);
        if (Options.HumanizeTicks > 0)
        {
            Result += new Rational(GetDeterministicOffset(Options.Seed, Id, "Time", Options.HumanizeTicks), PulsesPerQuarter);
        }

        return Min(Max(Rational.Zero, Result), PatternLength - Duration);
    }

    private static string TransformPitch(string PitchName, int? Pivot, int Transpose)
    {
        var Note = Pitch.ParseMidiNote(PitchName);
        if (Pivot is int PivotNote)
        {
            Note = checked((2 * PivotNote) - Note);
        }

        Note = checked(Note + Transpose);
        if (Note is < 0 or > 127)
        {
            throw new ArgumentOutOfRangeException(nameof(PitchName), $"Transforming '{PitchName}' moved it outside the MIDI range.");
        }

        string[] Names = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];
        return $"{Names[Note % 12]}{(Note / 12) - 1}";
    }

    private static int TransformVelocity(int Velocity, PatternTransformOptions Options, string Id)
    {
        var Scaled = (int)Math.Round(Velocity * Options.VelocityScale, MidpointRounding.ToEven);
        var Humanized = Options.HumanizeVelocity == 0 ? 0 : GetDeterministicOffset(Options.Seed, Id, "Velocity", Options.HumanizeVelocity);
        return Math.Clamp(Scaled + Humanized, 1, 127);
    }

    private static Rational Quantize(Rational Value, Rational Grid)
    {
        var Numerator = (BigInteger)Value.Numerator * Grid.Denominator;
        var Denominator = (BigInteger)Value.Denominator * Grid.Numerator;
        var Quotient = BigInteger.DivRem(Numerator, Denominator, out var Remainder);
        var TwiceRemainder = BigInteger.Abs(Remainder) * 2;
        if (TwiceRemainder > BigInteger.Abs(Denominator) || TwiceRemainder == BigInteger.Abs(Denominator) && !Quotient.IsEven)
        {
            Quotient += Numerator.Sign * Denominator.Sign;
        }

        return Grid * checked((long)Quotient);
    }

    private static int GetDeterministicOffset(int Seed, string Id, string Field, int Maximum)
    {
        var Hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{Seed}:{Id}:{Field}"));
        var Value = BitConverter.ToUInt32(Hash, 0);
        return checked((int)(Value % (uint)((Maximum * 2) + 1))) - Maximum;
    }

    private static void Validate(PatternTransformOptions Options, int PulsesPerQuarter)
    {
        if (PulsesPerQuarter is < 24 or > 32_767 || Options.TransposeSemitones is < -127 or > 127 || !double.IsFinite(Options.VelocityScale) || Options.VelocityScale is <= 0 or > 16 ||
            Options.HumanizeTicks is < 0 or > 32_767 || Options.HumanizeVelocity is < 0 or > 126 || Options.RepeatCount is < 1 or > 128)
        {
            throw new ArgumentOutOfRangeException(nameof(Options), "Transform parameters exceed their supported deterministic bounds.");
        }
    }

    private static void EnsureUniqueIds(IEnumerable<string> Ids)
    {
        var Seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var Id in Ids)
        {
            if (!Seen.Add(Id))
            {
                throw new InvalidOperationException($"The transform would create duplicate event ID '{Id}'.");
            }
        }
    }

    private static Rational Min(Rational Left, Rational Right) => Left <= Right ? Left : Right;

    private static Rational Max(Rational Left, Rational Right) => Left >= Right ? Left : Right;
}
