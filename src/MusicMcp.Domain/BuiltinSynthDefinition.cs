namespace MusicMcp.Domain;

public static class BuiltinSynthDefinition
{
    public const string Backend = "BuiltinSynth";

    public static readonly IReadOnlySet<string> Presets = new HashSet<string>(StringComparer.Ordinal)
    {
        "Init",
        "WarmPad",
        "Bass",
        "Pluck",
        "Lead",
    };

    public static readonly IReadOnlyDictionary<string, (double Minimum, double Maximum)> ParameterRanges =
        new Dictionary<string, (double Minimum, double Maximum)>(StringComparer.Ordinal)
        {
            ["GainDb"] = (-60, 12),
            ["AttackMs"] = (0.1, 10_000),
            ["DecayMs"] = (0.1, 10_000),
            ["Sustain"] = (0, 1),
            ["ReleaseMs"] = (1, 30_000),
            ["CutoffHz"] = (20, 20_000),
            ["DetuneCents"] = (0, 50),
            ["StereoWidth"] = (0, 1),
            ["PulseWidth"] = (0.05, 0.95),
            ["MasterTuneCents"] = (-100, 100),
            ["VoiceLimit"] = (1, 256),
        };
}
