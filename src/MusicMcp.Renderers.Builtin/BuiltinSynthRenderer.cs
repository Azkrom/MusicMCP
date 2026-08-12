using System.Security.Cryptography;
using System.Text;
using System.Buffers.Binary;
using MusicMcp.Audio;
using MusicMcp.Compiler;
using MusicMcp.Domain;
using MusicMcp.Renderers.Abstractions;

namespace MusicMcp.Renderers.Builtin;

public sealed class BuiltinSynthRenderer : IInstrumentRenderer
{
    public string Backend => BuiltinSynthDefinition.Backend;

    public Task<IInstrumentRendererSession> OpenSessionAsync(InstrumentRendererSessionRequest Request, CancellationToken CancellationToken)
    {
        CancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IInstrumentRendererSession>(new Session(Request));
    }

    private sealed class Session(InstrumentRendererSessionRequest Request) : IInstrumentRendererSession
    {
        public RendererBackendInfo Info { get; } = new(
            BuiltinSynthDefinition.Backend,
            typeof(BuiltinSynthRenderer).Assembly.GetName().Version?.ToString() ?? "unknown",
            "StrictOnPinnedRuntime",
            GetAssemblyHash());

        public InstrumentRenderDescriptor DescribeTrack(CompiledTrack Track)
        {
            var Binding = Track.Binding ?? throw new InvalidOperationException($"Track '{Track.Id}' has no render binding.");
            var Configuration = SynthConfiguration.Create(Binding, Request.Plan.SampleRate);
            return new InstrumentRenderDescriptor(
                [],
                new InstrumentRenderProvenance(BuiltinSynthDefinition.Backend, Configuration.Preset, Configuration.GetHash()));
        }

        public Task<RenderedInstrumentSource> OpenTrackAsync(CompiledTrack Track, CancellationToken CancellationToken)
        {
            CancellationToken.ThrowIfCancellationRequested();
            var Binding = Track.Binding ?? throw new InvalidOperationException($"Track '{Track.Id}' has no render binding.");
            var Configuration = SynthConfiguration.Create(Binding, Request.Plan.SampleRate);
            IAudioBlockSource Source = new SynthBlockSource(Request.Plan.SampleRate, Request.Plan.LengthSamples, Track.Notes, Configuration, Request.Plan.Seed);
            return Task.FromResult(new RenderedInstrumentSource(
                Source,
                [],
                new InstrumentRenderProvenance(BuiltinSynthDefinition.Backend, Configuration.Preset, Configuration.GetHash())));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static string GetAssemblyHash()
        {
            using var Stream = new FileStream(typeof(BuiltinSynthRenderer).Assembly.Location, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
            return Convert.ToHexStringLower(SHA256.HashData(Stream));
        }
    }

    private sealed class SynthBlockSource : IAudioBlockSource
    {
        private readonly IReadOnlyList<CompiledNote> Notes;
        private readonly SynthConfiguration Configuration;
        private readonly int Seed;
        private readonly List<Voice> ActiveVoices = [];
        private int NoteCursor;
        private long Position;

        public SynthBlockSource(int SampleRate, long PlanLength, IReadOnlyList<CompiledNote> Notes, SynthConfiguration Configuration, int Seed)
        {
            this.SampleRate = SampleRate;
            this.Notes = Notes.OrderBy(Item => Item.StartSample).ThenBy(Item => Item.Id, StringComparer.Ordinal).ToArray();
            this.Configuration = Configuration;
            this.Seed = Seed;
            var NoteLength = Notes.Count == 0 ? 0 : Notes.Max(Item => checked(Item.StartSample + Item.DurationSamples + Configuration.ReleaseSamples));
            Length = Math.Max(PlanLength, NoteLength);
        }

        public int SampleRate { get; }

        public long Length { get; }

        public int ReadBlock(long StartFrame, Span<float> Left, Span<float> Right)
        {
            SilentBlockSource.ValidateSpans(Left, Right);
            Left.Clear();
            Right.Clear();
            if (StartFrame < 0 || StartFrame >= Length)
            {
                return 0;
            }

            EnsurePosition(StartFrame);
            var Count = checked((int)Math.Min(Left.Length, Length - StartFrame));
            RenderSequential(Left[..Count], Right[..Count]);
            return Count;
        }

        public void Dispose()
        {
            ActiveVoices.Clear();
        }

        private void EnsurePosition(long Target)
        {
            if (Target < Position)
            {
                Reset();
            }

            Span<float> ScratchLeft = stackalloc float[1024];
            Span<float> ScratchRight = stackalloc float[1024];
            while (Position < Target)
            {
                var Count = checked((int)Math.Min(ScratchLeft.Length, Target - Position));
                RenderSequential(ScratchLeft[..Count], ScratchRight[..Count]);
            }
        }

        private void RenderSequential(Span<float> Left, Span<float> Right)
        {
            for (var Index = 0; Index < Left.Length; Index++, Position++)
            {
                while (NoteCursor < Notes.Count && Notes[NoteCursor].StartSample <= Position)
                {
                    AddVoice(Notes[NoteCursor]);
                    NoteCursor++;
                }

                double LeftSample = 0;
                double RightSample = 0;
                for (var VoiceIndex = ActiveVoices.Count - 1; VoiceIndex >= 0; VoiceIndex--)
                {
                    var Voice = ActiveVoices[VoiceIndex];
                    var Age = Position - Voice.Note.StartSample;
                    var Envelope = Configuration.GetEnvelope(Age, Voice.Note.DurationSamples);
                    if (Envelope <= 0.00001 && Age >= Voice.Note.DurationSamples)
                    {
                        ActiveVoices.RemoveAt(VoiceIndex);
                        continue;
                    }

                    var Oscillator = Configuration.GetOscillator(Voice.Phase, Voice.DetunedPhase);
                    Voice.Phase = WrapPhase(Voice.Phase + Voice.PhaseIncrement);
                    Voice.DetunedPhase = WrapPhase(Voice.DetunedPhase + Voice.DetunedPhaseIncrement);
                    var Sample = Oscillator * Envelope * (Voice.Note.Velocity / 127d) * Configuration.Gain;
                    var PanAngle = (Voice.Pan + 1) * Math.PI / 4;
                    var RawLeft = Sample * Math.Cos(PanAngle) * Math.Sqrt(2);
                    var RawRight = Sample * Math.Sin(PanAngle) * Math.Sqrt(2);
                    Voice.FilterLeft += Configuration.FilterCoefficient * (RawLeft - Voice.FilterLeft);
                    Voice.FilterRight += Configuration.FilterCoefficient * (RawRight - Voice.FilterRight);
                    LeftSample += Voice.FilterLeft;
                    RightSample += Voice.FilterRight;
                }

                Left[Index] = (float)LeftSample;
                Right[Index] = (float)RightSample;
            }
        }

        private void AddVoice(CompiledNote Note)
        {
            if (ActiveVoices.Count >= Configuration.VoiceLimit)
            {
                var Stolen = ActiveVoices
                    .OrderBy(Item => Configuration.GetEnvelope(Position - Item.Note.StartSample, Item.Note.DurationSamples))
                    .ThenBy(Item => Item.Note.StartSample)
                    .ThenBy(Item => Item.Note.Id, StringComparer.Ordinal)
                    .First();
                ActiveVoices.Remove(Stolen);
            }

            var Frequency = 440d * Math.Pow(2, (Note.MidiNote - 69 + (Configuration.MasterTuneCents / 100d)) / 12d);
            var PhaseIncrement = Frequency / SampleRate;
            var DetunedFrequency = Frequency * Math.Pow(2, Configuration.DetuneCents / 1_200d);
            var Hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{Seed}:{Note.Id}"));
            var InitialPhase = BinaryPrimitives.ReadUInt32LittleEndian(Hash) / (double)uint.MaxValue;
            var Pan = (((BinaryPrimitives.ReadUInt32LittleEndian(Hash.AsSpan(4)) / (double)uint.MaxValue) * 2) - 1) * Configuration.StereoWidth;
            ActiveVoices.Add(new Voice(Note, InitialPhase, WrapPhase(InitialPhase + 0.37), PhaseIncrement, DetunedFrequency / SampleRate, Pan));
        }

        private void Reset()
        {
            NoteCursor = 0;
            Position = 0;
            ActiveVoices.Clear();
        }

        private static double WrapPhase(double Phase) => Phase - Math.Floor(Phase);
    }

    private sealed class Voice(
        CompiledNote Note,
        double Phase,
        double DetunedPhase,
        double PhaseIncrement,
        double DetunedPhaseIncrement,
        double Pan)
    {
        public CompiledNote Note { get; } = Note;

        public double Phase { get; set; } = Phase;

        public double DetunedPhase { get; set; } = DetunedPhase;

        public double PhaseIncrement { get; } = PhaseIncrement;

        public double DetunedPhaseIncrement { get; } = DetunedPhaseIncrement;

        public double Pan { get; } = Pan;

        public double FilterLeft { get; set; }

        public double FilterRight { get; set; }
    }

    private sealed record SynthConfiguration(
        string Preset,
        Waveform Waveform,
        double Gain,
        long AttackSamples,
        long DecaySamples,
        double Sustain,
        long ReleaseSamples,
        double FilterCoefficient,
        double DetuneCents,
        double StereoWidth,
        double PulseWidth,
        double MasterTuneCents,
        int VoiceLimit)
    {
        public static SynthConfiguration Create(RenderBinding Binding, int SampleRate)
        {
            var Preset = Binding.Preset ?? "Init";
            var Defaults = Preset switch
            {
                "WarmPad" => new PresetDefaults(Waveform.Warm, -17, 80, 500, 0.72, 1_200, 2_800, 7, 0.65, 0.5, 96),
                "Bass" => new PresetDefaults(Waveform.Bass, -13, 3, 120, 0.68, 180, 850, 3, 0.15, 0.48, 48),
                "Pluck" => new PresetDefaults(Waveform.Pluck, -15, 2, 180, 0, 220, 3_800, 4, 0.3, 0.5, 64),
                "Lead" => new PresetDefaults(Waveform.Lead, -16, 8, 160, 0.62, 260, 4_800, 9, 0.35, 0.42, 64),
                _ => new PresetDefaults(Waveform.Sine, -12, 5, 100, 0.8, 180, 12_000, 0, 0, 0.5, 64),
            };
            var Parameters = Binding.Parameters ?? new Dictionary<string, double>();
            var GainDb = Get(Parameters, "GainDb", Defaults.GainDb);
            var AttackMs = Get(Parameters, "AttackMs", Defaults.AttackMs);
            var DecayMs = Get(Parameters, "DecayMs", Defaults.DecayMs);
            var Sustain = Get(Parameters, "Sustain", Defaults.Sustain);
            var ReleaseMs = Get(Parameters, "ReleaseMs", Defaults.ReleaseMs);
            var CutoffHz = Math.Min(Get(Parameters, "CutoffHz", Defaults.CutoffHz), SampleRate * 0.49);
            return new SynthConfiguration(
                Preset,
                Defaults.Waveform,
                Math.Pow(10, GainDb / 20d),
                ToSamples(AttackMs, SampleRate),
                ToSamples(DecayMs, SampleRate),
                Sustain,
                ToSamples(ReleaseMs, SampleRate),
                1 - Math.Exp(-2 * Math.PI * CutoffHz / SampleRate),
                Get(Parameters, "DetuneCents", Defaults.DetuneCents),
                Get(Parameters, "StereoWidth", Defaults.StereoWidth),
                Get(Parameters, "PulseWidth", Defaults.PulseWidth),
                Get(Parameters, "MasterTuneCents", 0),
                checked((int)Get(Parameters, "VoiceLimit", Defaults.VoiceLimit)));
        }

        public double GetEnvelope(long Age, long NoteDuration)
        {
            if (Age < 0)
            {
                return 0;
            }

            if (Age < NoteDuration)
            {
                return GetHeldEnvelope(Age);
            }

            var ReleaseAge = Age - NoteDuration;
            if (ReleaseAge >= ReleaseSamples)
            {
                return 0;
            }

            return GetHeldEnvelope(NoteDuration) * Math.Exp(-6.907755278982137 * ReleaseAge / Math.Max(1d, ReleaseSamples));
        }

        public double GetOscillator(double Phase, double DetunedPhase)
        {
            return Waveform switch
            {
                Waveform.Sine => Math.Sin(2 * Math.PI * Phase),
                Waveform.Warm => (Saw(Phase) * 0.36) + (Triangle(Phase) * 0.24) + (Saw(DetunedPhase) * 0.36),
                Waveform.Bass => (Square(Phase, PulseWidth) * 0.55) + (Math.Sin(2 * Math.PI * DetunedPhase) * 0.45),
                Waveform.Pluck => (Saw(Phase) * 0.65) + (Square(DetunedPhase, PulseWidth) * 0.25),
                Waveform.Lead => (Square(Phase, PulseWidth) * 0.45) + (Saw(DetunedPhase) * 0.45),
                _ => 0,
            };
        }

        public string GetHash()
        {
            var Text = FormattableString.Invariant($"{Preset};{Waveform};{Gain:R};{AttackSamples};{DecaySamples};{Sustain:R};{ReleaseSamples};{FilterCoefficient:R};{DetuneCents:R};{StereoWidth:R};{PulseWidth:R};{MasterTuneCents:R};{VoiceLimit}");
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Text)));
        }

        private double GetHeldEnvelope(long Age)
        {
            if (Age < AttackSamples)
            {
                return Age / Math.Max(1d, AttackSamples);
            }

            if (Age < AttackSamples + DecaySamples)
            {
                var DecayPosition = (Age - AttackSamples) / Math.Max(1d, DecaySamples);
                return 1 - ((1 - Sustain) * DecayPosition);
            }

            return Sustain;
        }

        private static double Get(IReadOnlyDictionary<string, double> Parameters, string Name, double DefaultValue) => Parameters.TryGetValue(Name, out var Value) ? Value : DefaultValue;

        private static long ToSamples(double Milliseconds, int SampleRate) => Math.Max(1, checked((long)Math.Round(Milliseconds * SampleRate / 1_000d, MidpointRounding.ToEven)));

        private static double Saw(double Phase) => (2 * Phase) - 1;

        private static double Square(double Phase, double PulseWidth) => Phase < PulseWidth ? 1 : -1;

        private static double Triangle(double Phase) => 1 - (4 * Math.Abs(Phase - 0.5));
    }

    private sealed record PresetDefaults(
        Waveform Waveform,
        double GainDb,
        double AttackMs,
        double DecayMs,
        double Sustain,
        double ReleaseMs,
        double CutoffHz,
        double DetuneCents,
        double StereoWidth,
        double PulseWidth,
        int VoiceLimit);

    private enum Waveform
    {
        Sine,
        Warm,
        Bass,
        Pluck,
        Lead,
    }
}
