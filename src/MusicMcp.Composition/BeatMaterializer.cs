using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using MusicMcp.Domain;

namespace MusicMcp.Composition;

public sealed record BeatLaneInput(
    string Sound,
    string Sequence,
    int Velocity = 96,
    int AccentVelocity = 118,
    int GhostVelocity = 55,
    string Articulation = "Default",
    IReadOnlyList<int>? VelocityCycle = null,
    IReadOnlyList<BeatStepOverride>? Overrides = null);

public sealed record BeatStepOverride(
    int Step,
    bool? Enabled = null,
    int? Velocity = null,
    int OffsetTicks = 0,
    int RatchetCount = 1,
    int? FlamTicks = null,
    double Probability = 1,
    double GainDb = 0,
    double Pan = 0,
    double TuneCents = 0,
    long SampleStartOffsetSamples = 0,
    double? DecayMs = null);

public sealed record GrooveInput(
    IReadOnlyList<int> OffsetTicks,
    IReadOnlyList<int>? VelocityDelta = null,
    double Strength = 1);

public sealed record BeatMaterializeOptions(
    string ProjectId,
    string PatternId,
    string PatternLengthQ,
    int PulsesPerQuarter,
    string StepQ,
    IReadOnlyList<BeatLaneInput> Lanes,
    double SwingPercent = 50,
    string? StartQ = null,
    string? EndQ = null,
    int Seed = 0,
    string IdPrefix = "Beat",
    GrooveInput? Groove = null);

public sealed record BeatTimingSummary(
    string StartQ,
    string EndQ,
    string StepQ,
    int StepTicks,
    int StepCount,
    double SwingPercent);

public sealed record BeatMaterialization(
    IReadOnlyList<DrumHit> Hits,
    IReadOnlyList<string> OmittedByProbability,
    BeatTimingSummary Timing);

public sealed class BeatMaterializer
{
    public const int MaximumLanes = 64;
    public const int MaximumStepsPerLane = 4_096;
    public const int MaximumGeneratedHits = 100_000;
    public const int MaximumRatchetCount = 8;

    public BeatMaterialization Materialize(BeatMaterializeOptions Options)
    {
        ArgumentNullException.ThrowIfNull(Options);
        if (string.IsNullOrWhiteSpace(Options.ProjectId) || string.IsNullOrWhiteSpace(Options.PatternId))
        {
            throw new ArgumentException("ProjectId and PatternId are required.", nameof(Options));
        }

        if (Options.Lanes.Count is < 1 or > MaximumLanes)
        {
            throw new ArgumentOutOfRangeException(nameof(Options), $"Beat writes require between 1 and {MaximumLanes} lanes.");
        }

        if (Options.PulsesPerQuarter is < 24 or > 32_767)
        {
            throw new ArgumentOutOfRangeException(nameof(Options), "PulsesPerQuarter must be between 24 and 32767.");
        }

        if (!double.IsFinite(Options.SwingPercent) || Options.SwingPercent is < 50 or > 75)
        {
            throw new ArgumentOutOfRangeException(nameof(Options), "SwingPercent must be finite and between 50 and 75.");
        }

        ValidateIdPrefix(Options.IdPrefix);
        var PatternLength = ParsePositive(Options.PatternLengthQ, nameof(Options.PatternLengthQ));
        var Step = ParsePositive(Options.StepQ, nameof(Options.StepQ));
        var Start = Options.StartQ is null ? Rational.Zero : ParseNonNegative(Options.StartQ, nameof(Options.StartQ));
        var End = Options.EndQ is null ? PatternLength : ParsePositive(Options.EndQ, nameof(Options.EndQ));
        if (Start >= End || End > PatternLength)
        {
            throw new ArgumentException("The beat selection must satisfy 0 <= StartQ < EndQ <= PatternLengthQ.", nameof(Options));
        }

        var StepTicks = ToExactTicks(Step, Options.PulsesPerQuarter, nameof(Options.StepQ));
        var StartTicks = ToExactTicks(Start, Options.PulsesPerQuarter, nameof(Options.StartQ));
        var EndTicks = ToExactTicks(End, Options.PulsesPerQuarter, nameof(Options.EndQ));
        var PatternEndTicks = ToExactTicks(PatternLength, Options.PulsesPerQuarter, nameof(Options.PatternLengthQ));
        var SelectionTicks = checked(EndTicks - StartTicks);
        if (SelectionTicks % StepTicks != 0)
        {
            throw new ArgumentException("The selected range must contain an exact whole number of steps.", nameof(Options));
        }

        var StepCount = checked((int)(SelectionTicks / StepTicks));
        if (StepCount is < 1 or > MaximumStepsPerLane)
        {
            throw new ArgumentOutOfRangeException(nameof(Options), $"Each lane must contain between 1 and {MaximumStepsPerLane} steps.");
        }

        ValidateGroove(Options.Groove);
        var Hits = new List<DrumHit>();
        var Omitted = new List<string>();
        for (var LaneIndex = 0; LaneIndex < Options.Lanes.Count; LaneIndex++)
        {
            MaterializeLane(Options, Options.Lanes[LaneIndex], LaneIndex, StartTicks, EndTicks, PatternEndTicks, StepTicks, StepCount, Hits, Omitted);
        }

        if (Hits.Count > MaximumGeneratedHits)
        {
            throw new InvalidOperationException($"BeatWrite generated {Hits.Count} hits, exceeding the {MaximumGeneratedHits} hit limit.");
        }

        var Ordered = Hits
            .OrderBy(Item => Rational.Parse(Item.OffsetQ))
            .ThenBy(Item => Item.Sound, StringComparer.Ordinal)
            .ThenBy(Item => Item.Id, StringComparer.Ordinal)
            .ToArray();
        if (Ordered.Select(Item => Item.Id).Distinct(StringComparer.Ordinal).Count() != Ordered.Length)
        {
            throw new InvalidOperationException("BeatWrite produced duplicate event IDs. Use distinct lanes or a different IdPrefix.");
        }

        return new BeatMaterialization(
            Ordered,
            Omitted,
            new BeatTimingSummary(Start.ToString(), End.ToString(), Step.ToString(), checked((int)StepTicks), StepCount, Options.SwingPercent));
    }

    private static void MaterializeLane(
        BeatMaterializeOptions Options,
        BeatLaneInput Lane,
        int LaneIndex,
        long StartTicks,
        long EndTicks,
        long PatternEndTicks,
        long StepTicks,
        int StepCount,
        List<DrumHit> Hits,
        List<string> Omitted)
    {
        if (string.IsNullOrWhiteSpace(Lane.Sound) || Lane.Sound.Length > 128)
        {
            throw new ArgumentException($"Lane {LaneIndex} Sound must be non-empty and at most 128 characters.", nameof(Options));
        }

        ValidateVelocity(Lane.Velocity, $"lane {LaneIndex} Velocity");
        ValidateVelocity(Lane.AccentVelocity, $"lane {LaneIndex} AccentVelocity");
        ValidateVelocity(Lane.GhostVelocity, $"lane {LaneIndex} GhostVelocity");
        if (string.IsNullOrWhiteSpace(Lane.Articulation) || Lane.Articulation.Length > 128)
        {
            throw new ArgumentException($"Lane {LaneIndex} Articulation must be non-empty and at most 128 characters.", nameof(Options));
        }

        if (Lane.VelocityCycle is { Count: 0 })
        {
            throw new ArgumentException($"Lane {LaneIndex} VelocityCycle cannot be empty.", nameof(Options));
        }

        foreach (var Velocity in Lane.VelocityCycle ?? [])
        {
            ValidateVelocity(Velocity, $"lane {LaneIndex} VelocityCycle");
        }

        var Tokens = ParseSequence(Lane.Sequence, LaneIndex);
        if (StepCount % Tokens.Count != 0)
        {
            throw new ArgumentException($"Lane {LaneIndex} sequence has {Tokens.Count} steps and does not evenly divide the {StepCount}-step selection.", nameof(Options));
        }

        var Overrides = new Dictionary<int, BeatStepOverride>();
        foreach (var Override in Lane.Overrides ?? [])
        {
            ValidateOverride(Override, LaneIndex, StepCount, StepTicks);
            if (!Overrides.TryAdd(Override.Step, Override))
            {
                throw new ArgumentException($"Lane {LaneIndex} has more than one override for step {Override.Step}.", nameof(Options));
            }
        }

        var SoundId = GetSafeIdSegment(Lane.Sound);
        for (var StepIndex = 0; StepIndex < StepCount; StepIndex++)
        {
            var Token = Tokens[StepIndex % Tokens.Count];
            Overrides.TryGetValue(StepIndex, out var Override);
            var Enabled = Override?.Enabled ?? Token != '-';
            if (!Enabled)
            {
                continue;
            }

            var Velocity = Override?.Velocity ?? Token switch
            {
                'X' => Lane.AccentVelocity,
                'g' => Lane.GhostVelocity,
                _ when Lane.VelocityCycle is { Count: > 0 } => Lane.VelocityCycle[StepIndex % Lane.VelocityCycle.Count],
                _ => Lane.Velocity,
            };
            ValidateVelocity(Velocity, $"lane {LaneIndex} step {StepIndex} velocity");
            var Probability = Override?.Probability ?? 1;
            if (!ShouldInclude(Probability, Options, Lane.Sound, LaneIndex, StepIndex))
            {
                Omitted.Add($"Lane:{LaneIndex}/Sound:{Lane.Sound}/Step:{StepIndex}");
                continue;
            }

            var BaseTick = checked(StartTicks + (StepIndex * StepTicks));
            var SwingOffset = StepIndex % 2 == 1
                ? checked((long)Math.Round((2d * StepTicks * Options.SwingPercent / 100d) - StepTicks, MidpointRounding.ToEven))
                : 0;
            var GrooveOffset = GetGrooveOffset(Options.Groove, StepIndex);
            var ManualOffset = Override?.OffsetTicks ?? 0;
            var HitVelocity = GetGrooveVelocity(Options.Groove, StepIndex, Velocity);
            var PrimaryTick = checked(BaseTick + SwingOffset + GrooveOffset + ManualOffset);
            var RatchetCount = Override?.RatchetCount ?? 1;
            var SubdivisionTicks = StepTicks / RatchetCount;
            for (var RatchetIndex = 0; RatchetIndex < RatchetCount; RatchetIndex++)
            {
                var HitTick = checked(PrimaryTick + (RatchetIndex * SubdivisionTicks));
                AddHit(Options, Lane, Override, LaneIndex, StepIndex, SoundId, $"R{RatchetIndex}", HitTick, HitVelocity, SubdivisionTicks, EndTicks, PatternEndTicks, Hits);
            }

            if (Override?.FlamTicks is int FlamTicks)
            {
                AddHit(Options, Lane, Override, LaneIndex, StepIndex, SoundId, "F", checked(PrimaryTick + FlamTicks), HitVelocity, StepTicks, EndTicks, PatternEndTicks, Hits);
            }
        }
    }

    private static void AddHit(
        BeatMaterializeOptions Options,
        BeatLaneInput Lane,
        BeatStepOverride? Override,
        int LaneIndex,
        int StepIndex,
        string SoundId,
        string Suffix,
        long HitTick,
        int Velocity,
        long AvailableTicks,
        long SelectionEndTicks,
        long PatternEndTicks,
        List<DrumHit> Hits)
    {
        if (HitTick < 0 || HitTick >= PatternEndTicks || HitTick >= SelectionEndTicks)
        {
            throw new ArgumentException($"Lane {LaneIndex} step {StepIndex} produces a hit outside the pattern or selected range.", nameof(Options));
        }

        var NominalDuration = Math.Max(1L, Math.Min(AvailableTicks, Math.Max(1, Options.PulsesPerQuarter / 8)));
        var DurationTicks = Math.Min(NominalDuration, PatternEndTicks - HitTick);
        var Id = $"{Options.IdPrefix}.{LaneIndex}.{SoundId}.{StepIndex:D4}.{Suffix}";
        if (Id.Length > 128)
        {
            throw new ArgumentException("The generated event ID exceeds 128 characters; shorten IdPrefix or Sound.", nameof(Options));
        }

        if (Hits.Count >= MaximumGeneratedHits)
        {
            throw new InvalidOperationException($"BeatWrite exceeds the {MaximumGeneratedHits} hit limit.");
        }

        Hits.Add(new DrumHit
        {
            Id = Id,
            Sound = Lane.Sound,
            OffsetQ = new Rational(HitTick, Options.PulsesPerQuarter).ToString(),
            DurationQ = new Rational(DurationTicks, Options.PulsesPerQuarter).ToString(),
            Velocity = Velocity,
            Articulation = Lane.Articulation,
            GainDb = Override?.GainDb ?? 0,
            Pan = Override?.Pan ?? 0,
            TuneCents = Override?.TuneCents ?? 0,
            SampleStartOffsetSamples = Override?.SampleStartOffsetSamples ?? 0,
            DecayMs = Override?.DecayMs,
        });
    }

    private static IReadOnlyList<char> ParseSequence(string Sequence, int LaneIndex)
    {
        if (string.IsNullOrWhiteSpace(Sequence))
        {
            throw new ArgumentException($"Lane {LaneIndex} Sequence is required.", nameof(Sequence));
        }

        var Result = new List<char>();
        foreach (var Character in Sequence)
        {
            if (Character is 'x' or 'X' or 'g' or '-')
            {
                Result.Add(Character);
            }
            else if (!char.IsWhiteSpace(Character) && Character != '|')
            {
                throw new ArgumentException($"Lane {LaneIndex} Sequence contains unsupported token '{Character}'.", nameof(Sequence));
            }
        }

        if (Result.Count > MaximumStepsPerLane || Sequence.Length > 16_384)
        {
            throw new ArgumentOutOfRangeException(nameof(Sequence), $"A lane sequence is limited to {MaximumStepsPerLane} tokens and 16384 characters.");
        }

        return Result.Count == 0 ? throw new ArgumentException($"Lane {LaneIndex} Sequence contains no steps.", nameof(Sequence)) : Result;
    }

    private static void ValidateOverride(BeatStepOverride Override, int LaneIndex, int StepCount, long StepTicks)
    {
        if (Override.Step < 0 || Override.Step >= StepCount)
        {
            throw new ArgumentOutOfRangeException(nameof(Override), $"Lane {LaneIndex} override Step must be between 0 and {StepCount - 1}.");
        }

        if (Override.Velocity is int Velocity)
        {
            ValidateVelocity(Velocity, $"lane {LaneIndex} override velocity");
        }

        if (Override.RatchetCount is < 1 or > MaximumRatchetCount || StepTicks % Override.RatchetCount != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(Override), $"RatchetCount must be 1..{MaximumRatchetCount} and divide the step's {StepTicks} ticks exactly.");
        }

        if (Math.Abs((long)Override.OffsetTicks) >= StepTicks)
        {
            throw new ArgumentOutOfRangeException(nameof(Override), "OffsetTicks must remain within one step.");
        }

        if (Override.FlamTicks is int Flam && (Override.RatchetCount != 1 || Flam == 0 || Math.Abs((long)Flam) >= StepTicks))
        {
            throw new ArgumentException("FlamTicks must be non-zero, remain within one step, and cannot be combined with ratchets.", nameof(Override));
        }

        if (!double.IsFinite(Override.Probability) || Override.Probability is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(Override), "Probability must be finite and between 0 and 1.");
        }

        if (!double.IsFinite(Override.GainDb) || Override.GainDb is < -60 or > 24 ||
            !double.IsFinite(Override.Pan) || Override.Pan is < -1 or > 1 ||
            !double.IsFinite(Override.TuneCents) || Override.TuneCents is < -2_400 or > 2_400 ||
            Override.SampleStartOffsetSamples is < 0 or > 10_000_000 ||
            Override.DecayMs is double Decay && (!double.IsFinite(Decay) || Decay is < 0 or > 30_000))
        {
            throw new ArgumentOutOfRangeException(nameof(Override), "A per-hit expression value is outside its supported range.");
        }
    }

    private static void ValidateGroove(GrooveInput? Groove)
    {
        if (Groove is null)
        {
            return;
        }

        if (Groove.OffsetTicks.Count is < 1 or > 128 || Groove.VelocityDelta is { Count: 0 or > 128 } ||
            Groove.VelocityDelta is not null && Groove.VelocityDelta.Count != Groove.OffsetTicks.Count ||
            !double.IsFinite(Groove.Strength) || Groove.Strength is < 0 or > 1 ||
            Groove.OffsetTicks.Any(Item => Item is < -32_767 or > 32_767) ||
            (Groove.VelocityDelta?.Any(Item => Item is < -126 or > 126) ?? false))
        {
            throw new ArgumentException("Groove must contain 1..128 bounded offsets, matching velocity deltas, and Strength from 0 through 1.", nameof(Groove));
        }
    }

    private static long GetGrooveOffset(GrooveInput? Groove, int Step) => Groove is null
        ? 0
        : checked((long)Math.Round(Groove.OffsetTicks[Step % Groove.OffsetTicks.Count] * Groove.Strength, MidpointRounding.ToEven));

    private static int GetGrooveVelocity(GrooveInput? Groove, int Step, int Velocity)
    {
        if (Groove?.VelocityDelta is not { Count: > 0 } Deltas)
        {
            return Velocity;
        }

        var Delta = checked((int)Math.Round(Deltas[Step % Deltas.Count] * Groove.Strength, MidpointRounding.ToEven));
        return Math.Clamp(Velocity + Delta, 1, 127);
    }

    private static bool ShouldInclude(double Probability, BeatMaterializeOptions Options, string Sound, int LaneIndex, int StepIndex)
    {
        if (Probability <= 0)
        {
            return false;
        }

        if (Probability >= 1)
        {
            return true;
        }

        var Identity = $"{Options.Seed}\n{Options.ProjectId}\n{Options.PatternId}\n{Sound}\n{LaneIndex}\n{StepIndex}";
        var Hash = SHA256.HashData(Encoding.UTF8.GetBytes(Identity));
        var Value = BinaryPrimitives.ReadUInt64BigEndian(Hash);
        return Value / ((double)ulong.MaxValue + 1d) < Probability;
    }

    private static Rational ParsePositive(string Value, string Name)
    {
        var Result = Rational.Parse(Value);
        return Result > Rational.Zero ? Result : throw new ArgumentOutOfRangeException(Name, "Value must be a positive rational.");
    }

    private static Rational ParseNonNegative(string Value, string Name)
    {
        var Result = Rational.Parse(Value);
        return Result >= Rational.Zero ? Result : throw new ArgumentOutOfRangeException(Name, "Value must be a non-negative rational.");
    }

    private static long ToExactTicks(Rational Value, int PulsesPerQuarter, string Name)
    {
        var Scaled = checked(Value.Numerator * PulsesPerQuarter);
        if (Scaled % Value.Denominator != 0)
        {
            throw new ArgumentException($"{Name} must map exactly to integral project ticks.", Name);
        }

        return Scaled / Value.Denominator;
    }

    private static void ValidateVelocity(int Velocity, string Name)
    {
        if (Velocity is < 1 or > 127)
        {
            throw new ArgumentOutOfRangeException(Name, "Velocity must be between 1 and 127.");
        }
    }

    private static void ValidateIdPrefix(string IdPrefix)
    {
        if (string.IsNullOrWhiteSpace(IdPrefix) || IdPrefix.Length > 64 || IdPrefix.Any(Item => !(char.IsLetterOrDigit(Item) || Item is '.' or '_' or '-')))
        {
            throw new ArgumentException("IdPrefix must contain 1..64 letters, digits, periods, underscores, or hyphens.", nameof(IdPrefix));
        }
    }

    private static string GetSafeIdSegment(string Value)
    {
        var Result = new string(Value.Where(Item => char.IsLetterOrDigit(Item) || Item is '_' or '-').Take(32).ToArray());
        return string.IsNullOrEmpty(Result) ? "Sound" : Result;
    }
}
