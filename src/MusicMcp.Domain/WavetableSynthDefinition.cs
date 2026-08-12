namespace MusicMcp.Domain;

public static class WavetableSynthDefinition
{
    public const string Backend = "WavetableSynth";

    public static readonly IReadOnlySet<string> Presets = new HashSet<string>(StringComparer.Ordinal)
    {
        "AnalogMorph", "Glass", "Hollow", "Sub",
    };

    public static readonly IReadOnlyDictionary<string, (double Minimum, double Maximum)> ParameterRanges =
        new Dictionary<string, (double Minimum, double Maximum)>(StringComparer.Ordinal)
        {
            ["GainDb"] = (-60, 6),
            ["Morph"] = (0, 1),
            ["AttackMs"] = (0, 10_000),
            ["ReleaseMs"] = (0, 20_000),
            ["DetuneCents"] = (-50, 50),
            ["StereoWidth"] = (0, 1),
            ["VoiceLimit"] = (1, 256),
        };
}
