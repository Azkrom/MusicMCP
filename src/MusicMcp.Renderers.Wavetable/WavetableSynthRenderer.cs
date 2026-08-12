using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using MusicMcp.Audio;
using MusicMcp.Compiler;
using MusicMcp.Domain;
using MusicMcp.Renderers.Abstractions;

namespace MusicMcp.Renderers.Wavetable;

public sealed class WavetableSynthRenderer : IInstrumentRenderer
{
    public string Backend => WavetableSynthDefinition.Backend;

    public Task<IInstrumentRendererSession> OpenSessionAsync(InstrumentRendererSessionRequest Request, CancellationToken CancellationToken)
    {
        CancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IInstrumentRendererSession>(new Session(Request));
    }

    private sealed class Session(InstrumentRendererSessionRequest Request) : IInstrumentRendererSession
    {
        public RendererBackendInfo Info { get; } = new(WavetableSynthDefinition.Backend, "1.0.0", "StrictOnPinnedRuntime", GetAssemblyHash());

        public InstrumentRenderDescriptor DescribeTrack(CompiledTrack Track)
        {
            var Config = Configuration.Create(Track.Binding ?? throw new InvalidOperationException($"Track '{Track.Id}' has no render binding."), Request.Plan.SampleRate);
            return new([], new InstrumentRenderProvenance(WavetableSynthDefinition.Backend, Config.Preset, Config.Hash));
        }

        public Task<RenderedInstrumentSource> OpenTrackAsync(CompiledTrack Track, CancellationToken CancellationToken)
        {
            CancellationToken.ThrowIfCancellationRequested();
            var Config = Configuration.Create(Track.Binding ?? throw new InvalidOperationException($"Track '{Track.Id}' has no render binding."), Request.Plan.SampleRate);
            IAudioBlockSource Source = new Source(Request.Plan.SampleRate, Request.Plan.LengthSamples, Track.Notes, Config, Request.Plan.Seed);
            return Task.FromResult(new RenderedInstrumentSource(Source, [], new InstrumentRenderProvenance(WavetableSynthDefinition.Backend, Config.Preset, Config.Hash)));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static string GetAssemblyHash()
        {
            using var Stream = File.OpenRead(typeof(WavetableSynthRenderer).Assembly.Location);
            return Convert.ToHexStringLower(SHA256.HashData(Stream));
        }
    }

    private sealed class Source : IAudioBlockSource
    {
        private readonly IReadOnlyList<CompiledNote> Notes;
        private readonly Configuration Configuration;
        private readonly int Seed;
        private readonly List<Voice> Voices = [];
        private int Cursor;
        private long Position;

        public Source(int SampleRate, long PlanLength, IReadOnlyList<CompiledNote> Notes, Configuration Configuration, int Seed)
        {
            this.SampleRate = SampleRate;
            this.Notes = Notes.OrderBy(Item => Item.StartSample).ThenBy(Item => Item.Id, StringComparer.Ordinal).ToArray();
            this.Configuration = Configuration;
            this.Seed = Seed;
            Length = Math.Max(PlanLength, Notes.Count == 0 ? 0 : Notes.Max(Item => Item.StartSample + Item.DurationSamples + Configuration.ReleaseSamples));
        }

        public int SampleRate { get; }
        public long Length { get; }

        public int ReadBlock(long StartFrame, Span<float> Left, Span<float> Right)
        {
            SilentBlockSource.ValidateSpans(Left, Right);
            Left.Clear(); Right.Clear();
            if (StartFrame < 0 || StartFrame >= Length) return 0;
            Seek(StartFrame);
            var Count = checked((int)Math.Min(Left.Length, Length - StartFrame));
            Render(Left[..Count], Right[..Count]);
            return Count;
        }

        public void Dispose() => Voices.Clear();

        private void Seek(long Target)
        {
            if (Target < Position) { Position = 0; Cursor = 0; Voices.Clear(); }
            Span<float> Left = stackalloc float[512]; Span<float> Right = stackalloc float[512];
            while (Position < Target) Render(Left[..checked((int)Math.Min(512, Target - Position))], Right[..checked((int)Math.Min(512, Target - Position))]);
        }

        private void Render(Span<float> Left, Span<float> Right)
        {
            for (var Index = 0; Index < Left.Length; Index++, Position++)
            {
                while (Cursor < Notes.Count && Notes[Cursor].StartSample <= Position) { AddVoice(Notes[Cursor]); Cursor++; }
                double SumLeft = 0, SumRight = 0;
                for (var VoiceIndex = Voices.Count - 1; VoiceIndex >= 0; VoiceIndex--)
                {
                    var Voice = Voices[VoiceIndex];
                    var Age = Position - Voice.Note.StartSample;
                    var Envelope = GetEnvelope(Age, Voice.Note.DurationSamples);
                    if (Envelope <= 0 && Age >= Voice.Note.DurationSamples) { Voices.RemoveAt(VoiceIndex); continue; }
                    var A = WavetableBank.Read(Voice.Phase, Voice.Harmonics, Configuration.Morph);
                    var B = WavetableBank.Read(Voice.SecondPhase, Voice.SecondHarmonics, Configuration.Morph);
                    Voice.Phase = Wrap(Voice.Phase + Voice.Increment);
                    Voice.SecondPhase = Wrap(Voice.SecondPhase + Voice.SecondIncrement);
                    var Sample = (A + B) * 0.5 * Envelope * Configuration.Gain * Voice.Note.Velocity / 127d;
                    var Angle = (Voice.Pan + 1) * Math.PI / 4;
                    SumLeft += Sample * Math.Cos(Angle) * Math.Sqrt(2);
                    SumRight += Sample * Math.Sin(Angle) * Math.Sqrt(2);
                }
                Left[Index] = (float)SumLeft; Right[Index] = (float)SumRight;
            }
        }

        private double GetEnvelope(long Age, long Duration)
        {
            if (Age < 0) return 0;
            if (Age < Configuration.AttackSamples) return Age / (double)Math.Max(1, Configuration.AttackSamples);
            if (Age < Duration) return 1;
            var ReleaseAge = Age - Duration;
            return ReleaseAge >= Configuration.ReleaseSamples ? 0 : 1 - ReleaseAge / (double)Math.Max(1, Configuration.ReleaseSamples);
        }

        private void AddVoice(CompiledNote Note)
        {
            if (Voices.Count >= Configuration.VoiceLimit) Voices.RemoveAt(0);
            var Frequency = 440 * Math.Pow(2, (Note.MidiNote - 69) / 12d);
            var SecondFrequency = Frequency * Math.Pow(2, Configuration.DetuneCents / 1_200d);
            var Hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{Seed}:{Note.Id}"));
            var Phase = BinaryPrimitives.ReadUInt32LittleEndian(Hash) / (double)uint.MaxValue;
            var Pan = ((BinaryPrimitives.ReadUInt32LittleEndian(Hash.AsSpan(4)) / (double)uint.MaxValue) * 2 - 1) * Configuration.StereoWidth;
            Voices.Add(new Voice(Note, Phase, Wrap(Phase + 0.381966), Frequency / SampleRate, SecondFrequency / SampleRate, Pan,
                Math.Max(1, (int)Math.Floor(SampleRate * 0.5 / Frequency)), Math.Max(1, (int)Math.Floor(SampleRate * 0.5 / SecondFrequency))));
        }

        private static double Wrap(double Value) => Value - Math.Floor(Value);
    }

    private sealed class Voice(CompiledNote Note, double Phase, double SecondPhase, double Increment, double SecondIncrement, double Pan, int Harmonics, int SecondHarmonics)
    {
        public CompiledNote Note { get; } = Note; public double Phase { get; set; } = Phase; public double SecondPhase { get; set; } = SecondPhase;
        public double Increment { get; } = Increment; public double SecondIncrement { get; } = SecondIncrement; public double Pan { get; } = Pan;
        public int Harmonics { get; } = Harmonics; public int SecondHarmonics { get; } = SecondHarmonics;
    }

    private sealed record Configuration(string Preset, double Gain, double Morph, long AttackSamples, long ReleaseSamples, double DetuneCents, double StereoWidth, int VoiceLimit, string Hash)
    {
        public static Configuration Create(RenderBinding Binding, int SampleRate)
        {
            var Preset = Binding.Preset ?? "AnalogMorph";
            var Defaults = Preset switch
            {
                "Glass" => (-18d, 0.05, 4d, 900d, 3d, 0.55, 96d),
                "Hollow" => (-16d, 0.35, 15d, 450d, 7d, 0.4, 64d),
                "Sub" => (-12d, 0d, 3d, 180d, 0d, 0.1, 32d),
                _ => (-17d, 0.72, 8d, 550d, 6d, 0.35, 64d),
            };
            var Values = Binding.Parameters ?? new Dictionary<string, double>();
            double Get(string Name, double Fallback) => Values.GetValueOrDefault(Name, Fallback);
            var Canonical = $"{Preset}|{Get("GainDb", Defaults.Item1):R}|{Get("Morph", Defaults.Item2):R}|{Get("AttackMs", Defaults.Item3):R}|{Get("ReleaseMs", Defaults.Item4):R}|{Get("DetuneCents", Defaults.Item5):R}|{Get("StereoWidth", Defaults.Item6):R}|{Get("VoiceLimit", Defaults.Item7):R}|{SampleRate}";
            return new(Preset, Math.Pow(10, Get("GainDb", Defaults.Item1) / 20), Get("Morph", Defaults.Item2),
                ToSamples(Get("AttackMs", Defaults.Item3), SampleRate), ToSamples(Get("ReleaseMs", Defaults.Item4), SampleRate),
                Get("DetuneCents", Defaults.Item5), Get("StereoWidth", Defaults.Item6), checked((int)Get("VoiceLimit", Defaults.Item7)),
                Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical))));
        }
        private static long ToSamples(double Milliseconds, int SampleRate) => checked((long)Math.Round(Milliseconds * SampleRate / 1_000, MidpointRounding.ToEven));
    }

    private static class WavetableBank
    {
        private const int Size = 2_048;
        private static readonly int[] Levels = [1, 2, 4, 8, 16, 32, 64, 128, 256, 512];
        private static readonly IReadOnlyDictionary<int, (float[] Triangle, float[] Saw)> Tables = Levels.ToDictionary(Item => Item, Build);

        public static double Read(double Phase, int MaximumHarmonics, double Morph)
        {
            var Level = Levels.LastOrDefault(Item => Item <= MaximumHarmonics);
            if (Level == 0) Level = 1;
            var TablesAtLevel = Tables[Level];
            var Position = Phase * Size; var Index = (int)Position; var Next = (Index + 1) & (Size - 1); var Fraction = Position - Index;
            var Triangle = TablesAtLevel.Triangle[Index] + (TablesAtLevel.Triangle[Next] - TablesAtLevel.Triangle[Index]) * Fraction;
            var Saw = TablesAtLevel.Saw[Index] + (TablesAtLevel.Saw[Next] - TablesAtLevel.Saw[Index]) * Fraction;
            return Triangle + (Saw - Triangle) * Morph;
        }

        private static (float[] Triangle, float[] Saw) Build(int Harmonics)
        {
            var Triangle = new float[Size]; var Saw = new float[Size];
            for (var Index = 0; Index < Size; Index++)
            {
                var Phase = Index * 2 * Math.PI / Size; double TriangleValue = 0, SawValue = 0;
                for (var Harmonic = 1; Harmonic <= Harmonics; Harmonic++)
                {
                    SawValue += Math.Sin(Phase * Harmonic) / Harmonic;
                    if ((Harmonic & 1) == 1) TriangleValue += Math.Sin(Phase * Harmonic) * (((Harmonic - 1) / 2 & 1) == 0 ? 1 : -1) / (Harmonic * Harmonic);
                }
                Saw[Index] = (float)(-2 * SawValue / Math.PI); Triangle[Index] = (float)(8 * TriangleValue / (Math.PI * Math.PI));
            }
            return (Triangle, Saw);
        }
    }
}
