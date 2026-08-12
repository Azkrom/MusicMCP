using MusicMcp.Compiler;

namespace MusicMcp.Audio;

public interface IAudioBlockProcessor
{
    void Process(Span<float> Left, Span<float> Right);
}

public sealed class EffectChain : IAudioBlockProcessor
{
    private readonly IReadOnlyList<IAudioBlockProcessor> Processors;

    public EffectChain(int SampleRate, IReadOnlyList<CompiledEffect> Effects)
    {
        Processors = Effects.SelectMany(Item => CreateProcessors(SampleRate, Item)).ToArray();
    }

    public void Process(Span<float> Left, Span<float> Right)
    {
        foreach (var Processor in Processors)
        {
            Processor.Process(Left, Right);
        }
    }

    private static IEnumerable<IAudioBlockProcessor> CreateProcessors(int SampleRate, CompiledEffect Effect)
    {
        switch (Effect.Type)
        {
            case "Builtin.Gain":
                return [new GainProcessor(Get(Effect, "GainDb", 0))];
            case "Builtin.Eq3":
                return new[]
                    {
                        (Frequency: 120d, Gain: Get(Effect, "LowDb", 0)),
                        (Frequency: 1_000d, Gain: Get(Effect, "MidDb", 0)),
                        (Frequency: 8_000d, Gain: Get(Effect, "HighDb", 0)),
                    }
                    .Where(Item => Math.Abs(Item.Gain) >= 1e-9)
                    .Select(Item => BiquadProcessor.GetPeaking(SampleRate, Item.Frequency, Item.Gain, 0.707));
            case "Builtin.LowPass":
                return [BiquadProcessor.GetFilter(SampleRate, Get(Effect, "FrequencyHz", 8_000), Get(Effect, "Q", 0.707), true)];
            case "Builtin.HighPass":
                return [BiquadProcessor.GetFilter(SampleRate, Get(Effect, "FrequencyHz", 40), Get(Effect, "Q", 0.707), false)];
            case "Builtin.Compressor":
                return [new CompressorProcessor(SampleRate, Effect)];
            case "Builtin.Delay":
                return [new DelayProcessor(SampleRate, Effect)];
            case "Builtin.RoomReverb":
                return [new RoomReverbProcessor(SampleRate, Effect)];
            case "Builtin.PeakLimiter":
                return [new LimiterProcessor(SampleRate, Effect)];
            default:
                throw new InvalidOperationException($"Unsupported built-in effect '{Effect.Type}'.");
        }
    }

    private static double Get(CompiledEffect Effect, string Name, double DefaultValue) => Effect.Parameters.TryGetValue(Name, out var Value) ? Value : DefaultValue;

    private sealed class GainProcessor(double GainDb) : IAudioBlockProcessor
    {
        private readonly float Gain = (float)Math.Pow(10, GainDb / 20d);

        public void Process(Span<float> Left, Span<float> Right)
        {
            for (var Index = 0; Index < Left.Length; Index++)
            {
                Left[Index] *= Gain;
                Right[Index] *= Gain;
            }
        }
    }

    private sealed class BiquadProcessor(double B0, double B1, double B2, double A1, double A2) : IAudioBlockProcessor
    {
        private double LeftX1;
        private double LeftX2;
        private double LeftY1;
        private double LeftY2;
        private double RightX1;
        private double RightX2;
        private double RightY1;
        private double RightY2;

        public static BiquadProcessor GetPeaking(int SampleRate, double Frequency, double GainDb, double Q)
        {
            var A = Math.Pow(10, GainDb / 40d);
            var Omega = 2 * Math.PI * Math.Clamp(Frequency, 10, SampleRate * 0.49) / SampleRate;
            var Alpha = Math.Sin(Omega) / (2 * Q);
            var A0 = 1 + (Alpha / A);
            return new BiquadProcessor((1 + (Alpha * A)) / A0, (-2 * Math.Cos(Omega)) / A0, (1 - (Alpha * A)) / A0, (-2 * Math.Cos(Omega)) / A0, (1 - (Alpha / A)) / A0);
        }

        public static BiquadProcessor GetFilter(int SampleRate, double Frequency, double Q, bool LowPass)
        {
            Frequency = Math.Clamp(Frequency, 10, SampleRate * 0.49);
            Q = Math.Clamp(Q, 0.1, 20);
            var Omega = 2 * Math.PI * Frequency / SampleRate;
            var Cosine = Math.Cos(Omega);
            var Alpha = Math.Sin(Omega) / (2 * Q);
            var B0 = LowPass ? (1 - Cosine) / 2 : (1 + Cosine) / 2;
            var B1 = LowPass ? 1 - Cosine : -(1 + Cosine);
            var A0 = 1 + Alpha;
            return new BiquadProcessor(B0 / A0, B1 / A0, B0 / A0, (-2 * Cosine) / A0, (1 - Alpha) / A0);
        }

        public void Process(Span<float> Left, Span<float> Right)
        {
            for (var Index = 0; Index < Left.Length; Index++)
            {
                Left[Index] = ProcessSample(Left[Index], ref LeftX1, ref LeftX2, ref LeftY1, ref LeftY2);
                Right[Index] = ProcessSample(Right[Index], ref RightX1, ref RightX2, ref RightY1, ref RightY2);
            }
        }

        private float ProcessSample(float Input, ref double X1, ref double X2, ref double Y1, ref double Y2)
        {
            var Output = (B0 * Input) + (B1 * X1) + (B2 * X2) - (A1 * Y1) - (A2 * Y2);
            X2 = X1;
            X1 = Input;
            Y2 = Y1;
            Y1 = Output;
            return float.IsFinite((float)Output) ? (float)Output : 0;
        }
    }

    private sealed class CompressorProcessor : IAudioBlockProcessor
    {
        private readonly double Threshold;
        private readonly double Ratio;
        private readonly double Attack;
        private readonly double Release;
        private readonly double Makeup;
        private double Envelope;

        public CompressorProcessor(int SampleRate, CompiledEffect Effect)
        {
            Threshold = Math.Pow(10, Get(Effect, "ThresholdDb", -18) / 20d);
            Ratio = Math.Clamp(Get(Effect, "Ratio", 3), 1, 40);
            Attack = GetCoefficient(Get(Effect, "AttackMs", 15), SampleRate);
            Release = GetCoefficient(Get(Effect, "ReleaseMs", 120), SampleRate);
            Makeup = Math.Pow(10, Get(Effect, "MakeupDb", 0) / 20d);
        }

        public void Process(Span<float> Left, Span<float> Right)
        {
            for (var Index = 0; Index < Left.Length; Index++)
            {
                var Peak = Math.Max(Math.Abs(Left[Index]), Math.Abs(Right[Index]));
                var Coefficient = Peak > Envelope ? Attack : Release;
                Envelope = (Coefficient * Envelope) + ((1 - Coefficient) * Peak);
                var Gain = 1d;
                if (Envelope > Threshold)
                {
                    Gain = (Threshold * Math.Pow(Envelope / Threshold, 1 / Ratio)) / Math.Max(Envelope, 1e-12);
                }

                Left[Index] = (float)(Left[Index] * Gain * Makeup);
                Right[Index] = (float)(Right[Index] * Gain * Makeup);
            }
        }
    }

    private sealed class DelayProcessor : IAudioBlockProcessor
    {
        private readonly float[] LeftDelay;
        private readonly float[] RightDelay;
        private readonly double Feedback;
        private readonly double Wet;
        private int Position;

        public DelayProcessor(int SampleRate, CompiledEffect Effect)
        {
            var Length = Math.Max(1, (int)Math.Round(Get(Effect, "TimeMs", 250) * SampleRate / 1_000d));
            LeftDelay = new float[Length];
            RightDelay = new float[Length];
            Feedback = Math.Clamp(Get(Effect, "Feedback", 0.3), 0, 0.95);
            Wet = Math.Clamp(Get(Effect, "Wet", 0.2), 0, 1);
        }

        public void Process(Span<float> Left, Span<float> Right)
        {
            for (var Index = 0; Index < Left.Length; Index++)
            {
                var DelayedLeft = LeftDelay[Position];
                var DelayedRight = RightDelay[Position];
                LeftDelay[Position] = (float)(Left[Index] + (DelayedLeft * Feedback));
                RightDelay[Position] = (float)(Right[Index] + (DelayedRight * Feedback));
                Left[Index] += (float)(DelayedLeft * Wet);
                Right[Index] += (float)(DelayedRight * Wet);
                Position = (Position + 1) % LeftDelay.Length;
            }
        }
    }

    private sealed class RoomReverbProcessor : IAudioBlockProcessor
    {
        private readonly ReverbChannel Left;
        private readonly ReverbChannel Right;

        public RoomReverbProcessor(int SampleRate, CompiledEffect Effect)
        {
            var Size = Math.Clamp(Get(Effect, "Size", 0.35), 0, 1);
            var Damping = Math.Clamp(Get(Effect, "Damping", 0.5), 0, 0.99);
            var Wet = Math.Clamp(Get(Effect, "Wet", 0.2), 0, 1);
            Left = new ReverbChannel(SampleRate, 0, Size, Damping, Wet);
            Right = new ReverbChannel(SampleRate, 0.0031, Size, Damping, Wet);
        }

        public void Process(Span<float> LeftSamples, Span<float> RightSamples)
        {
            Left.Process(LeftSamples);
            Right.Process(RightSamples);
        }

        private sealed class ReverbChannel
        {
            private static readonly double[] DelaySeconds = [0.0297, 0.0371, 0.0411, 0.0437];
            private readonly float[][] Lines;
            private readonly double[] LowPass;
            private readonly double Feedback;
            private readonly double Damping;
            private readonly double Wet;
            private long Position;

            public ReverbChannel(int SampleRate, double Offset, double Size, double Damping, double Wet)
            {
                Lines = DelaySeconds.Select(Item => new float[Math.Max(1, (int)Math.Round((Item + Offset) * SampleRate))]).ToArray();
                LowPass = new double[Lines.Length];
                Feedback = 0.65 + (Size * 0.25);
                this.Damping = Damping;
                this.Wet = Wet;
            }

            public void Process(Span<float> Samples)
            {
                for (var Index = 0; Index < Samples.Length; Index++, Position++)
                {
                    var Input = Samples[Index];
                    double Sum = 0;
                    for (var LineIndex = 0; LineIndex < Lines.Length; LineIndex++)
                    {
                        var Line = Lines[LineIndex];
                        var Slot = (int)(Position % Line.Length);
                        var Delayed = Line[Slot];
                        LowPass[LineIndex] = ((1 - Damping) * Delayed) + (Damping * LowPass[LineIndex]);
                        Line[Slot] = (float)(Input + (LowPass[LineIndex] * Feedback));
                        Sum += Delayed;
                    }

                    Samples[Index] = (float)(Input + ((Sum / Lines.Length) * Wet));
                }
            }
        }
    }

    private sealed class LimiterProcessor : IAudioBlockProcessor
    {
        private readonly double Ceiling;
        private readonly double Release;
        private double Gain = 1;

        public LimiterProcessor(int SampleRate, CompiledEffect Effect)
        {
            Ceiling = Math.Pow(10, Get(Effect, "CeilingDb", -1) / 20d);
            Release = GetCoefficient(Get(Effect, "ReleaseMs", 80), SampleRate);
        }

        public void Process(Span<float> Left, Span<float> Right)
        {
            for (var Index = 0; Index < Left.Length; Index++)
            {
                var Peak = Math.Max(Math.Abs(Left[Index]), Math.Abs(Right[Index]));
                var RequiredGain = Peak > Ceiling ? Ceiling / Peak : 1;
                Gain = RequiredGain < Gain ? RequiredGain : (Release * Gain) + ((1 - Release) * RequiredGain);
                Left[Index] = (float)(Left[Index] * Gain);
                Right[Index] = (float)(Right[Index] * Gain);
            }
        }
    }

    private static double GetCoefficient(double Milliseconds, int SampleRate) => Math.Exp(-1d / (Math.Max(0.01, Milliseconds) * 0.001 * SampleRate));
}
