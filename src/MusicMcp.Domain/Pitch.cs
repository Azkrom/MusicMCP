namespace MusicMcp.Domain;

public static class Pitch
{
    private static readonly IReadOnlyDictionary<char, int> NaturalSemitones = new Dictionary<char, int>
    {
        ['C'] = 0,
        ['D'] = 2,
        ['E'] = 4,
        ['F'] = 5,
        ['G'] = 7,
        ['A'] = 9,
        ['B'] = 11,
    };

    public static int ParseMidiNote(string Value)
    {
        if (!TryParseMidiNote(Value, out var MidiNote))
        {
            throw new FormatException($"'{Value}' is not a valid scientific pitch name in the MIDI range.");
        }

        return MidiNote;
    }

    public static bool TryParseMidiNote(string? Value, out int MidiNote)
    {
        MidiNote = 0;
        if (string.IsNullOrWhiteSpace(Value) || Value.Length < 2)
        {
            return false;
        }

        var Letter = char.ToUpperInvariant(Value[0]);
        if (!NaturalSemitones.TryGetValue(Letter, out var Semitone))
        {
            return false;
        }

        var OctaveIndex = 1;
        if (Value.Length > 2 && Value[1] is '#' or 'b')
        {
            Semitone += Value[1] == '#' ? 1 : -1;
            OctaveIndex++;
        }

        if (!int.TryParse(Value.AsSpan(OctaveIndex), out var Octave))
        {
            return false;
        }

        MidiNote = ((Octave + 1) * 12) + Semitone;
        return MidiNote is >= 0 and <= 127;
    }
}
