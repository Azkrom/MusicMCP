using MusicMcp.Compiler;

namespace MusicMcp.Audio;

public static class BuiltinEffects
{
    public static bool HasTail(IEnumerable<CompiledEffect> Effects) => Effects.Any(Item => Item.Type is "Builtin.Delay" or "Builtin.RoomReverb");

    public static void Process(FloatStereoBuffer Buffer, IReadOnlyList<CompiledEffect> Effects)
    {
        foreach (var Effect in Effects)
        {
            switch (Effect.Type)
            {
                case "Builtin.Gain":
                    ApplyGain(Buffer, Get(Effect, "GainDb", 0));
                    break;
                case "Builtin.Eq3":
                    ApplyPeakingEq(Buffer, 120, Get(Effect, "LowDb", 0), 0.707);
                    ApplyPeakingEq(Buffer, 1_000, Get(Effect, "MidDb", 0), 0.707);
                    ApplyPeakingEq(Buffer, 8_000, Get(Effect, "HighDb", 0), 0.707);
                    break;
                case "Builtin.LowPass":
                    ApplyFilter(Buffer, Get(Effect, "FrequencyHz", 8_000), Get(Effect, "Q", 0.707), true);
                    break;
                case "Builtin.HighPass":
                    ApplyFilter(Buffer, Get(Effect, "FrequencyHz", 40), Get(Effect, "Q", 0.707), false);
                    break;
                case "Builtin.Compressor":
                    ApplyCompressor(Buffer, Effect);
                    break;
                case "Builtin.Delay":
                    ApplyDelay(Buffer, Effect);
                    break;
                case "Builtin.RoomReverb":
                    ApplyRoomReverb(Buffer, Effect);
                    break;
                case "Builtin.PeakLimiter":
                    ApplyLimiter(Buffer, Effect);
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported built-in effect '{Effect.Type}'.");
            }
        }
    }

    private static void ApplyGain(FloatStereoBuffer Buffer, double GainDb)
    {
        var Gain = Math.Pow(10, GainDb / 20d);
        for (var Index = 0; Index < Buffer.Length; Index++)
        {
            Buffer.Left[Index] = (float)(Buffer.Left[Index] * Gain);
            Buffer.Right[Index] = (float)(Buffer.Right[Index] * Gain);
        }
    }

    private static void ApplyPeakingEq(FloatStereoBuffer Buffer, double Frequency, double GainDb, double Q)
    {
        if (Math.Abs(GainDb) < 1e-9)
        {
            return;
        }

        var A = Math.Pow(10, GainDb / 40d);
        var Omega = 2 * Math.PI * Math.Clamp(Frequency, 10, Buffer.SampleRate * 0.49) / Buffer.SampleRate;
        var Alpha = Math.Sin(Omega) / (2 * Q);
        var B0 = 1 + (Alpha * A);
        var B1 = -2 * Math.Cos(Omega);
        var B2 = 1 - (Alpha * A);
        var A0 = 1 + (Alpha / A);
        var A1 = -2 * Math.Cos(Omega);
        var A2 = 1 - (Alpha / A);
        ApplyBiquad(Buffer, B0 / A0, B1 / A0, B2 / A0, A1 / A0, A2 / A0);
    }

    private static void ApplyFilter(FloatStereoBuffer Buffer, double Frequency, double Q, bool LowPass)
    {
        Frequency = Math.Clamp(Frequency, 10, Buffer.SampleRate * 0.49);
        Q = Math.Clamp(Q, 0.1, 20);
        var Omega = 2 * Math.PI * Frequency / Buffer.SampleRate;
        var Cosine = Math.Cos(Omega);
        var Alpha = Math.Sin(Omega) / (2 * Q);
        var B0 = LowPass ? (1 - Cosine) / 2 : (1 + Cosine) / 2;
        var B1 = LowPass ? 1 - Cosine : -(1 + Cosine);
        var B2 = B0;
        var A0 = 1 + Alpha;
        ApplyBiquad(Buffer, B0 / A0, B1 / A0, B2 / A0, (-2 * Cosine) / A0, (1 - Alpha) / A0);
    }

    private static void ApplyBiquad(FloatStereoBuffer Buffer, double B0, double B1, double B2, double A1, double A2)
    {
        ProcessChannel(Buffer.Left);
        ProcessChannel(Buffer.Right);

        void ProcessChannel(float[] Samples)
        {
            double X1 = 0;
            double X2 = 0;
            double Y1 = 0;
            double Y2 = 0;
            for (var Index = 0; Index < Samples.Length; Index++)
            {
                var X0 = Samples[Index];
                var Y0 = (B0 * X0) + (B1 * X1) + (B2 * X2) - (A1 * Y1) - (A2 * Y2);
                Samples[Index] = float.IsFinite((float)Y0) ? (float)Y0 : 0;
                X2 = X1;
                X1 = X0;
                Y2 = Y1;
                Y1 = Y0;
            }
        }
    }

    private static void ApplyCompressor(FloatStereoBuffer Buffer, CompiledEffect Effect)
    {
        var Threshold = Math.Pow(10, Get(Effect, "ThresholdDb", -18) / 20d);
        var Ratio = Math.Clamp(Get(Effect, "Ratio", 3), 1, 40);
        var Attack = GetCoefficient(Get(Effect, "AttackMs", 15), Buffer.SampleRate);
        var Release = GetCoefficient(Get(Effect, "ReleaseMs", 120), Buffer.SampleRate);
        var Makeup = Math.Pow(10, Get(Effect, "MakeupDb", 0) / 20d);
        double Envelope = 0;
        for (var Index = 0; Index < Buffer.Length; Index++)
        {
            var Peak = Math.Max(Math.Abs(Buffer.Left[Index]), Math.Abs(Buffer.Right[Index]));
            var Coefficient = Peak > Envelope ? Attack : Release;
            Envelope = (Coefficient * Envelope) + ((1 - Coefficient) * Peak);
            var Gain = 1d;
            if (Envelope > Threshold)
            {
                var Compressed = Threshold * Math.Pow(Envelope / Threshold, 1 / Ratio);
                Gain = Compressed / Math.Max(Envelope, 1e-12);
            }

            Buffer.Left[Index] = (float)(Buffer.Left[Index] * Gain * Makeup);
            Buffer.Right[Index] = (float)(Buffer.Right[Index] * Gain * Makeup);
        }
    }

    private static void ApplyDelay(FloatStereoBuffer Buffer, CompiledEffect Effect)
    {
        var DelaySamples = Math.Max(1, (int)Math.Round(Get(Effect, "TimeMs", 250) * Buffer.SampleRate / 1_000d));
        var Feedback = Math.Clamp(Get(Effect, "Feedback", 0.3), 0, 0.95);
        var Wet = Math.Clamp(Get(Effect, "Wet", 0.2), 0, 1);
        var DelayLeft = new float[DelaySamples];
        var DelayRight = new float[DelaySamples];
        for (var Index = 0; Index < Buffer.Length; Index++)
        {
            var Slot = Index % DelaySamples;
            var DelayedLeft = DelayLeft[Slot];
            var DelayedRight = DelayRight[Slot];
            DelayLeft[Slot] = (float)(Buffer.Left[Index] + (DelayedLeft * Feedback));
            DelayRight[Slot] = (float)(Buffer.Right[Index] + (DelayedRight * Feedback));
            Buffer.Left[Index] += (float)(DelayedLeft * Wet);
            Buffer.Right[Index] += (float)(DelayedRight * Wet);
        }
    }

    private static void ApplyRoomReverb(FloatStereoBuffer Buffer, CompiledEffect Effect)
    {
        var Size = Math.Clamp(Get(Effect, "Size", 0.35), 0, 1);
        var Damping = Math.Clamp(Get(Effect, "Damping", 0.5), 0, 0.99);
        var Wet = Math.Clamp(Get(Effect, "Wet", 0.2), 0, 1);
        var Delays = new[] { 0.0297, 0.0371, 0.0411, 0.0437 };
        ProcessChannel(Buffer.Left, 0);
        ProcessChannel(Buffer.Right, 0.0031);

        void ProcessChannel(float[] Samples, double Offset)
        {
            var Lines = Delays.Select(Item => new float[Math.Max(1, (int)Math.Round((Item + Offset) * Buffer.SampleRate))]).ToArray();
            var LowPass = new double[Lines.Length];
            for (var Index = 0; Index < Samples.Length; Index++)
            {
                var Input = Samples[Index];
                double Sum = 0;
                for (var LineIndex = 0; LineIndex < Lines.Length; LineIndex++)
                {
                    var Line = Lines[LineIndex];
                    var Slot = Index % Line.Length;
                    var Delayed = Line[Slot];
                    LowPass[LineIndex] = ((1 - Damping) * Delayed) + (Damping * LowPass[LineIndex]);
                    Line[Slot] = (float)(Input + (LowPass[LineIndex] * (0.65 + (Size * 0.25))));
                    Sum += Delayed;
                }

                Samples[Index] = (float)(Input + ((Sum / Lines.Length) * Wet));
            }
        }
    }

    private static void ApplyLimiter(FloatStereoBuffer Buffer, CompiledEffect Effect)
    {
        var Ceiling = Math.Pow(10, Get(Effect, "CeilingDb", -1) / 20d);
        var Release = GetCoefficient(Get(Effect, "ReleaseMs", 80), Buffer.SampleRate);
        double Gain = 1;
        for (var Index = 0; Index < Buffer.Length; Index++)
        {
            var Peak = Math.Max(Math.Abs(Buffer.Left[Index]), Math.Abs(Buffer.Right[Index]));
            var RequiredGain = Peak > Ceiling ? Ceiling / Peak : 1;
            Gain = RequiredGain < Gain ? RequiredGain : (Release * Gain) + ((1 - Release) * RequiredGain);
            Buffer.Left[Index] = (float)(Buffer.Left[Index] * Gain);
            Buffer.Right[Index] = (float)(Buffer.Right[Index] * Gain);
        }
    }

    private static double GetCoefficient(double Milliseconds, int SampleRate) => Math.Exp(-1d / (Math.Max(0.01, Milliseconds) * 0.001 * SampleRate));

    private static double Get(CompiledEffect Effect, string Name, double DefaultValue) =>
        Effect.Parameters.TryGetValue(Name, out var Value) ? Value : DefaultValue;
}
