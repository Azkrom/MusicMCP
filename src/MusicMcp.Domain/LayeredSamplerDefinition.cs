namespace MusicMcp.Domain;

public static class LayeredSamplerDefinition
{
    public const string Backend = "LayeredSampler";

    public static readonly IReadOnlyDictionary<string, (double Minimum, double Maximum)> ParameterRanges =
        new Dictionary<string, (double Minimum, double Maximum)>(StringComparer.Ordinal)
        {
            ["GainDb"] = (-120, 24),
            ["AttackMs"] = (0, 10_000),
            ["DecayMs"] = (0, 10_000),
            ["Sustain"] = (0, 1),
            ["ReleaseMs"] = (0, 30_000),
            ["LoopCrossfadeMs"] = (0, 500),
            ["ChokeReleaseMs"] = (0, 1_000),
            ["VoiceLimit"] = (1, 256),
        };
}
