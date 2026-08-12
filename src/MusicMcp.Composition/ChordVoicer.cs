using MusicMcp.Domain;

namespace MusicMcp.Composition;

public sealed record ChordInput(string Id, string Symbol, string OffsetQ, string DurationQ, int Velocity = 80);

public sealed record ChordVoicingOptions(
    int LowestMidiNote = 48,
    int HighestMidiNote = 76,
    int VoiceCount = 4,
    int Inversion = 0,
    string Spread = "Close",
    bool VoiceLeading = true);

public sealed record ChordMaterializationResult(IReadOnlyList<NoteEvent> Notes, IReadOnlyList<string> Warnings);

public sealed class ChordVoicer
{
    private static readonly IReadOnlyDictionary<string, int[]> Qualities = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase)
    {
        [""] = [0, 4, 7],
        ["m"] = [0, 3, 7],
        ["min"] = [0, 3, 7],
        ["dim"] = [0, 3, 6],
        ["aug"] = [0, 4, 8],
        ["+"] = [0, 4, 8],
        ["sus2"] = [0, 2, 7],
        ["sus4"] = [0, 5, 7],
        ["6"] = [0, 4, 7, 9],
        ["m6"] = [0, 3, 7, 9],
        ["7"] = [0, 4, 7, 10],
        ["maj7"] = [0, 4, 7, 11],
        ["m7"] = [0, 3, 7, 10],
        ["min7"] = [0, 3, 7, 10],
        ["dim7"] = [0, 3, 6, 9],
        ["m7b5"] = [0, 3, 6, 10],
        ["add9"] = [0, 4, 7, 14],
        ["madd9"] = [0, 3, 7, 14],
        ["9"] = [0, 4, 7, 10, 14],
        ["maj9"] = [0, 4, 7, 11, 14],
        ["m9"] = [0, 3, 7, 10, 14],
    };

    public ChordMaterializationResult Materialize(IReadOnlyList<ChordInput> Chords, ChordVoicingOptions Options)
    {
        ValidateOptions(Options);
        if (Chords.Count is < 1 or > 1_000)
        {
            throw new ArgumentOutOfRangeException(nameof(Chords), "A chord write must contain between 1 and 1000 chords.");
        }

        if (Chords.Select(Item => Item.Id).Distinct(StringComparer.Ordinal).Count() != Chords.Count)
        {
            throw new ArgumentException("Chord IDs must be unique within one write.", nameof(Chords));
        }

        var Result = new List<NoteEvent>(checked(Chords.Count * Options.VoiceCount));
        int[]? Previous = null;
        foreach (var Chord in Chords.OrderBy(Item => Rational.Parse(Item.OffsetQ)).ThenBy(Item => Item.Id, StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(Chord.Id))
            {
                throw new ArgumentException("Every chord requires a stable ID.", nameof(Chords));
            }

            var Offset = Rational.Parse(Chord.OffsetQ);
            var Duration = Rational.Parse(Chord.DurationQ);
            if (Offset < Rational.Zero || Duration <= Rational.Zero || Chord.Velocity is < 1 or > 127)
            {
                throw new ArgumentException($"Chord '{Chord.Id}' has an invalid offset, duration, or velocity.", nameof(Chords));
            }

            var Parsed = Parse(Chord.Symbol);
            var Candidates = GetCandidates(Parsed, Options).ToArray();
            if (Candidates.Length == 0)
            {
                throw new InvalidOperationException($"Chord '{Chord.Symbol}' cannot fit {Options.VoiceCount} voices in MIDI range {Options.LowestMidiNote}..{Options.HighestMidiNote}.");
            }

            var Voicing = Options.VoiceLeading && Previous is not null
                ? Candidates.OrderBy(Item => GetVoiceLeadingCost(Previous, Item)).ThenBy(Item => string.Join(',', Item), StringComparer.Ordinal).First()
                : Candidates[0];
            Previous = Voicing;
            for (var Voice = 0; Voice < Voicing.Length; Voice++)
            {
                Result.Add(new NoteEvent
                {
                    Id = $"{Chord.Id}.Voice.{Voice + 1}",
                    Pitch = GetPitchName(Voicing[Voice]),
                    OffsetQ = Offset.ToString(),
                    DurationQ = Duration.ToString(),
                    Velocity = Chord.Velocity,
                });
            }
        }

        return new ChordMaterializationResult(Result, ["Chord symbols were deterministically materialized as explicit notes; rendering does not reinterpret chord symbols."]);
    }

    private static IEnumerable<int[]> GetCandidates(ParsedChord Chord, ChordVoicingOptions Options)
    {
        var TonePitchClasses = Chord.Intervals.Select(Item => Mod12(Chord.RootPitchClass + Item)).Distinct().ToArray();
        var BassPitchClass = Chord.BassPitchClass ?? TonePitchClasses[Mod(Options.Inversion, TonePitchClasses.Length)];
        for (var Bass = Options.LowestMidiNote; Bass <= Options.HighestMidiNote; Bass++)
        {
            if (Mod12(Bass) != BassPitchClass)
            {
                continue;
            }

            var PitchClasses = new List<int> { BassPitchClass };
            PitchClasses.AddRange(TonePitchClasses.Where(Item => Item != BassPitchClass).OrderBy(Item => Mod12(Item - BassPitchClass)));
            var Notes = new List<int> { Bass };
            var PitchClassIndex = 1;
            while (Notes.Count < Options.VoiceCount)
            {
                var PitchClass = PitchClasses[PitchClassIndex % PitchClasses.Count];
                var Next = Notes[^1] + 1;
                while (Next <= Options.HighestMidiNote && Mod12(Next) != PitchClass)
                {
                    Next++;
                }

                if (Next > Options.HighestMidiNote)
                {
                    break;
                }

                Notes.Add(Next);
                PitchClassIndex++;
            }

            if (Notes.Count != Options.VoiceCount)
            {
                continue;
            }

            if (Options.Spread == "Open")
            {
                for (var Index = 1; Index < Notes.Count; Index += 2)
                {
                    if (Notes[Index] + 12 <= Options.HighestMidiNote)
                    {
                        Notes[Index] += 12;
                    }
                }

                Notes.Sort();
            }

            yield return Notes.ToArray();
        }
    }

    private static ParsedChord Parse(string Symbol)
    {
        if (string.IsNullOrWhiteSpace(Symbol))
        {
            throw new FormatException("A chord symbol is required.");
        }

        var Parts = Symbol.Trim().Split('/');
        if (Parts.Length is < 1 or > 2)
        {
            throw new FormatException($"Chord symbol '{Symbol}' has an invalid slash-bass form.");
        }

        var (Root, Consumed) = ParsePitchClass(Parts[0]);
        var Quality = Parts[0][Consumed..];
        if (!Qualities.TryGetValue(Quality, out var Intervals))
        {
            throw new FormatException($"Chord quality '{Quality}' in '{Symbol}' is unsupported.");
        }

        int? Bass = null;
        if (Parts.Length == 2)
        {
            var ParsedBass = ParsePitchClass(Parts[1]);
            if (ParsedBass.Consumed != Parts[1].Length)
            {
                throw new FormatException($"Slash bass '{Parts[1]}' in '{Symbol}' is invalid.");
            }

            Bass = ParsedBass.PitchClass;
        }

        return new ParsedChord(Root, Intervals, Bass);
    }

    private static (int PitchClass, int Consumed) ParsePitchClass(string Value)
    {
        if (Value.Length == 0 || "CDEFGAB".IndexOf(char.ToUpperInvariant(Value[0])) < 0)
        {
            throw new FormatException($"'{Value}' does not begin with a pitch class.");
        }

        var Natural = char.ToUpperInvariant(Value[0]) switch
        {
            'C' => 0,
            'D' => 2,
            'E' => 4,
            'F' => 5,
            'G' => 7,
            'A' => 9,
            'B' => 11,
            _ => throw new InvalidOperationException("Unexpected pitch class."),
        };
        var Consumed = 1;
        if (Value.Length > 1 && Value[1] is '#' or 'b')
        {
            Natural += Value[1] == '#' ? 1 : -1;
            Consumed++;
        }

        return (Mod12(Natural), Consumed);
    }

    private static void ValidateOptions(ChordVoicingOptions Options)
    {
        if (Options.LowestMidiNote is < 0 or > 127 || Options.HighestMidiNote is < 0 or > 127 || Options.LowestMidiNote >= Options.HighestMidiNote)
        {
            throw new ArgumentOutOfRangeException(nameof(Options), "The voicing range must be an increasing MIDI-note range inside 0..127.");
        }

        if (Options.VoiceCount is < 2 or > 6 || Options.Inversion is < 0 or > 5 || Options.Spread is not ("Close" or "Open"))
        {
            throw new ArgumentOutOfRangeException(nameof(Options), "VoiceCount must be 2..6, Inversion 0..5, and Spread Close or Open.");
        }
    }

    private static int GetVoiceLeadingCost(int[] Previous, int[] Current)
    {
        var Count = Math.Min(Previous.Length, Current.Length);
        var Cost = 0;
        for (var Index = 0; Index < Count; Index++)
        {
            Cost += Math.Abs(Previous[Index] - Current[Index]);
        }

        return Cost + (Math.Abs(Previous[0] - Current[0]) * 2);
    }

    private static string GetPitchName(int MidiNote)
    {
        string[] Names = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];
        return $"{Names[MidiNote % 12]}{(MidiNote / 12) - 1}";
    }

    private static int Mod12(int Value) => Mod(Value, 12);

    private static int Mod(int Value, int Modulus) => ((Value % Modulus) + Modulus) % Modulus;

    private sealed record ParsedChord(int RootPitchClass, IReadOnlyList<int> Intervals, int? BassPitchClass);
}
