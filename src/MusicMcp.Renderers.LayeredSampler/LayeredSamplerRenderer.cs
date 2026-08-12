using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MusicMcp.Audio;
using MusicMcp.Compiler;
using MusicMcp.Domain;
using MusicMcp.IO;
using MusicMcp.Renderers.Abstractions;

namespace MusicMcp.Renderers.LayeredSampler;

public sealed record SamplerVoicePlan(CompiledNote Note, SamplerZone Zone);

public sealed class LayeredSamplerVoicePlanner
{
    public IReadOnlyList<SamplerVoicePlan> Plan(CompiledTrack Track, SamplerDefinition Sampler, int Seed)
    {
        var Result = new List<SamplerVoicePlan>();
        var Counters = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var Note in Track.Notes.OrderBy(Item => Item.StartSample).ThenBy(Item => Item.Id, StringComparer.Ordinal))
        {
            var Candidates = Sampler.Zones
                .Where(Zone => Matches(Zone, Note))
                .OrderBy(Zone => Zone.RoundRobinGroup, StringComparer.Ordinal)
                .ThenBy(Zone => Zone.RoundRobinIndex)
                .ThenBy(Zone => Zone.Id, StringComparer.Ordinal)
                .ToArray();
            if (Candidates.Length == 0)
            {
                throw new InvalidDataException($"LayeredSampler track '{Track.Id}' has no zone for note '{Note.Id}' ({Note.MidiNote}, velocity {Note.Velocity}, articulation '{Note.Articulation}').");
            }

            foreach (var Group in Candidates.GroupBy(Zone => Zone.RoundRobinGroup ?? $"Zone:{Zone.Id}", StringComparer.Ordinal))
            {
                var Zones = Group.ToArray();
                if (Group.Key.StartsWith("Zone:", StringComparison.Ordinal))
                {
                    Result.Add(new SamplerVoicePlan(Note, Zones[0]));
                    continue;
                }

                var CounterKey = $"{Note.Articulation}:{Group.Key}";
                Counters.TryGetValue(CounterKey, out var Counter);
                var Offset = GetOffset(Seed, Track.Id, CounterKey, Zones.Length);
                Result.Add(new SamplerVoicePlan(Note, Zones[(Offset + Counter) % Zones.Length]));
                Counters[CounterKey] = Counter + 1;
            }
        }

        return Result.OrderBy(Item => Item.Note.StartSample).ThenBy(Item => Item.Note.Id, StringComparer.Ordinal).ThenBy(Item => Item.Zone.Id, StringComparer.Ordinal).ToArray();
    }

    private static bool Matches(SamplerZone Zone, CompiledNote Note)
    {
        var Low = Pitch.ParseMidiNote(Zone.LowPitch);
        var High = Pitch.ParseMidiNote(Zone.HighPitch);
        return Note.MidiNote >= Low && Note.MidiNote <= High &&
            Note.Velocity >= Zone.MinimumVelocity && Note.Velocity <= Zone.MaximumVelocity &&
            string.Equals(Note.Articulation, Zone.Articulation, StringComparison.Ordinal);
    }

    private static int GetOffset(int Seed, string TrackId, string Group, int Count)
    {
        var Hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{Seed}:{TrackId}:{Group}"));
        return (int)(BitConverter.ToUInt32(Hash) % Count);
    }
}

public sealed class LayeredSamplerRenderer(LayeredSamplerVoicePlanner VoicePlanner) : IInstrumentRenderer
{
    public string Backend => LayeredSamplerDefinition.Backend;

    public Task<IInstrumentRendererSession> OpenSessionAsync(InstrumentRendererSessionRequest Request, CancellationToken CancellationToken)
    {
        CancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IInstrumentRendererSession>(new Session(Request, VoicePlanner));
    }

    private sealed class Session(InstrumentRendererSessionRequest Request, LayeredSamplerVoicePlanner VoicePlanner) : IInstrumentRendererSession
    {
        private readonly Dictionary<string, PreparedTrack> PreparedTracks = new(StringComparer.Ordinal);

        public RendererBackendInfo Info { get; } = new(
            LayeredSamplerDefinition.Backend,
            typeof(LayeredSamplerRenderer).Assembly.GetName().Version?.ToString() ?? "unknown",
            "StrictOnPinnedRuntime",
            GetAssemblyHash());

        public InstrumentRenderDescriptor DescribeTrack(CompiledTrack Track)
        {
            var Prepared = GetPrepared(Track);
            return new InstrumentRenderDescriptor(Prepared.AssetUses, Prepared.Provenance);
        }

        public Task<RenderedInstrumentSource> OpenTrackAsync(CompiledTrack Track, CancellationToken CancellationToken)
        {
            CancellationToken.ThrowIfCancellationRequested();
            var Prepared = GetPrepared(Track);
            var Source = Prepared.OpenSource(Request.Plan);
            return Task.FromResult(new RenderedInstrumentSource(Source, Prepared.AssetUses, Prepared.Provenance));
        }

        public ValueTask DisposeAsync()
        {
            foreach (var Prepared in PreparedTracks.Values)
            {
                Prepared.Dispose();
            }

            PreparedTracks.Clear();
            return ValueTask.CompletedTask;
        }

        private PreparedTrack GetPrepared(CompiledTrack Track)
        {
            if (PreparedTracks.TryGetValue(Track.Id, out var Existing))
            {
                return Existing;
            }

            var Binding = Track.Binding ?? throw new InvalidOperationException($"Track '{Track.Id}' has no render binding.");
            var Sampler = Binding.Sampler ?? throw new InvalidDataException($"LayeredSampler track '{Track.Id}' has no sampler map.");
            var Plans = VoicePlanner.Plan(Track, Sampler, Request.Plan.Seed);
            var FileSystem = new WorkspaceFileSystem(Request.ProjectRoot);
            var ReferencedAssets = Sampler.Zones.Select(Item => Item.AssetRef).Distinct(StringComparer.Ordinal).OrderBy(Item => Item, StringComparer.Ordinal);
            var Assets = new Dictionary<string, PreparedSampleAsset>(StringComparer.Ordinal);
            try
            {
                foreach (var AssetId in ReferencedAssets)
                {
                    if (!Request.Assets.TryGetValue(AssetId, out var Asset))
                    {
                        throw new InvalidDataException($"LayeredSampler references missing asset '{AssetId}'.");
                    }

                    var FullPath = FileSystem.ResolveExistingFile(Asset.Path);
                    var Hash = FileHash.GetSha256(FullPath);
                    if (!string.IsNullOrWhiteSpace(Asset.Sha256) && !string.Equals(Asset.Sha256, Hash, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException($"Sampler asset '{Asset.Id}' does not match its declared SHA-256 hash.");
                    }

                    FileSystem.RevalidateExistingFile(FullPath);
                    Assets.Add(AssetId, new PreparedSampleAsset(Asset, Hash, new WavBlockSource(FullPath)));
                }

                ValidateSourceRanges(Sampler, Assets);
                ValidatePlanExpressionRanges(Plans, Assets);
                var Provenance = new InstrumentRenderProvenance(LayeredSamplerDefinition.Backend, "ZoneMap", GetParametersHash(Binding));
                var Prepared = new PreparedTrack(
                    Track,
                    Plans,
                    Assets,
                    Assets.Values.Select(Item => new RendererAssetUse(Item.Asset.Id, Item.Asset.Path, Item.Sha256)).ToArray(),
                    Provenance,
                    SamplerConfiguration.Create(Binding, Request.Plan.SampleRate));
                PreparedTracks.Add(Track.Id, Prepared);
                return Prepared;
            }
            catch
            {
                foreach (var Asset in Assets.Values)
                {
                    Asset.Source.Dispose();
                }

                throw;
            }
        }

        private static void ValidateSourceRanges(SamplerDefinition Sampler, IReadOnlyDictionary<string, PreparedSampleAsset> Assets)
        {
            foreach (var Zone in Sampler.Zones)
            {
                var Length = Assets[Zone.AssetRef].Source.Length;
                var End = Zone.SourceEndSample ?? Length;
                if (Zone.SourceStartSample >= Length || End > Length || End <= Zone.SourceStartSample)
                {
                    throw new InvalidDataException($"Sampler zone '{Zone.Id}' source range is outside asset '{Zone.AssetRef}'.");
                }

                if (Zone.LoopStartSample is int LoopStart && Zone.LoopEndSample is int LoopEnd && (LoopStart < Zone.SourceStartSample || LoopEnd > End || LoopEnd <= LoopStart))
                {
                    throw new InvalidDataException($"Sampler zone '{Zone.Id}' loop is outside its source range.");
                }

                if (Zone.OneShot && Zone.LoopStartSample is not null)
                {
                    throw new InvalidDataException($"Sampler zone '{Zone.Id}' cannot combine OneShot with looping.");
                }
            }
        }

        private static void ValidatePlanExpressionRanges(IReadOnlyList<SamplerVoicePlan> Plans, IReadOnlyDictionary<string, PreparedSampleAsset> Assets)
        {
            foreach (var Plan in Plans)
            {
                var SourceEnd = Plan.Zone.SourceEndSample ?? Assets[Plan.Zone.AssetRef].Source.Length;
                var EffectiveStart = checked(Plan.Zone.SourceStartSample + Plan.Note.Performance.SampleStartOffsetSamples);
                if (EffectiveStart >= SourceEnd)
                {
                    throw new InvalidDataException($"Sampler event '{Plan.Note.Id}' starts outside zone '{Plan.Zone.Id}'.");
                }
            }
        }

        private static string GetParametersHash(RenderBinding Binding)
        {
            var Canonical = new
            {
                Parameters = (Binding.Parameters ?? new Dictionary<string, double>()).OrderBy(Item => Item.Key, StringComparer.Ordinal).ToArray(),
                Zones = Binding.Sampler!.Zones.OrderBy(Item => Item.Id, StringComparer.Ordinal).ToArray(),
            };
            return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(Canonical)));
        }

        private static string GetAssemblyHash()
        {
            using var Stream = new FileStream(typeof(LayeredSamplerRenderer).Assembly.Location, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
            return Convert.ToHexStringLower(SHA256.HashData(Stream));
        }
    }

    private sealed class PreparedTrack(
        CompiledTrack Track,
        IReadOnlyList<SamplerVoicePlan> Plans,
        IReadOnlyDictionary<string, PreparedSampleAsset> Assets,
        IReadOnlyList<RendererAssetUse> AssetUses,
        InstrumentRenderProvenance Provenance,
        SamplerConfiguration Configuration) : IDisposable
    {
        private bool IsTransferred;

        public IReadOnlyList<RendererAssetUse> AssetUses { get; } = AssetUses;

        public InstrumentRenderProvenance Provenance { get; } = Provenance;

        public IAudioBlockSource OpenSource(RenderPlan Plan)
        {
            if (IsTransferred)
            {
                throw new InvalidOperationException($"Sampler source for track '{Track.Id}' was already opened.");
            }

            IsTransferred = true;
            return new SamplerBlockSource(Plan, Track, Plans, Assets, Configuration);
        }

        public void Dispose()
        {
            if (IsTransferred)
            {
                return;
            }

            foreach (var Asset in Assets.Values)
            {
                Asset.Source.Dispose();
            }
        }
    }

    private sealed record PreparedSampleAsset(ProjectAsset Asset, string Sha256, WavBlockSource Source);

    private sealed record SamplerConfiguration(
        double Gain,
        long AttackSamples,
        long DecaySamples,
        double Sustain,
        long ReleaseSamples,
        double LoopCrossfadeSeconds,
        long ChokeReleaseSamples,
        int VoiceLimit)
    {
        public static SamplerConfiguration Create(RenderBinding Binding, int SampleRate)
        {
            var Parameters = Binding.Parameters ?? new Dictionary<string, double>();
            return new SamplerConfiguration(
                Math.Pow(10, Get(Parameters, "GainDb", 0) / 20d),
                ToSamples(Get(Parameters, "AttackMs", 0), SampleRate),
                ToSamples(Get(Parameters, "DecayMs", 0), SampleRate),
                Get(Parameters, "Sustain", 1),
                ToSamples(Get(Parameters, "ReleaseMs", 120), SampleRate),
                Get(Parameters, "LoopCrossfadeMs", 0) / 1_000d,
                ToSamples(Get(Parameters, "ChokeReleaseMs", 8), SampleRate),
                checked((int)Get(Parameters, "VoiceLimit", 64)));
        }

        public double GetEnvelope(long Age, long NoteDuration, bool OneShot, long? ChokeAge, long? DecayOverrideSamples = null)
        {
            var ReleaseAt = OneShot ? long.MaxValue : NoteDuration;
            var ReleaseLength = ReleaseSamples;
            if (ChokeAge is long Choke)
            {
                ReleaseAt = Math.Min(ReleaseAt, Choke);
                ReleaseLength = ChokeReleaseSamples;
            }

            if (Age < ReleaseAt)
            {
                return GetHeldEnvelope(Age, DecayOverrideSamples);
            }

            var ReleaseAge = Age - ReleaseAt;
            if (ReleaseLength == 0 || ReleaseAge >= ReleaseLength)
            {
                return 0;
            }

            return GetHeldEnvelope(ReleaseAt, DecayOverrideSamples) * Math.Exp(-6.907755278982137 * ReleaseAge / ReleaseLength);
        }

        public bool IsEnvelopeComplete(long Age, long NoteDuration, bool OneShot, long? ChokeAge, long? DecayOverrideSamples = null)
        {
            if (ChokeAge is long Choke)
            {
                return Age >= Choke + ChokeReleaseSamples;
            }

            if (DecayOverrideSamples is long Override)
            {
                return Age >= AttackSamples + Override;
            }

            return !OneShot && Age >= NoteDuration + ReleaseSamples;
        }

        private double GetHeldEnvelope(long Age, long? DecayOverrideSamples)
        {
            if (AttackSamples > 0 && Age < AttackSamples)
            {
                return Age / (double)AttackSamples;
            }

            if (DecayOverrideSamples is long Override)
            {
                if (Override == 0)
                {
                    return 0;
                }

                return Math.Exp(-6.907755278982137 * (Age - AttackSamples) / Override);
            }

            var EffectiveDecaySamples = DecaySamples;
            if (EffectiveDecaySamples > 0 && Age < AttackSamples + EffectiveDecaySamples)
            {
                return 1 - ((1 - Sustain) * ((Age - AttackSamples) / (double)EffectiveDecaySamples));
            }

            return Sustain;
        }

        private static double Get(IReadOnlyDictionary<string, double> Parameters, string Name, double Default) => Parameters.TryGetValue(Name, out var Value) ? Value : Default;

        private static long ToSamples(double Milliseconds, int SampleRate) => checked((long)Math.Round(Milliseconds * SampleRate / 1_000d, MidpointRounding.ToEven));
    }

    private sealed class SamplerBlockSource : IAudioBlockSource
    {
        private readonly IReadOnlyList<SamplerVoicePlan> Plans;
        private readonly IReadOnlyDictionary<string, PreparedSampleAsset> Assets;
        private readonly SamplerConfiguration Configuration;
        private readonly List<Voice> ActiveVoices = [];
        private int PlanCursor;
        private long Position;

        public SamplerBlockSource(
            RenderPlan Plan,
            CompiledTrack Track,
            IReadOnlyList<SamplerVoicePlan> Plans,
            IReadOnlyDictionary<string, PreparedSampleAsset> Assets,
            SamplerConfiguration Configuration)
        {
            SampleRate = Plan.SampleRate;
            this.Plans = Plans;
            this.Assets = Assets;
            this.Configuration = Configuration;
            Length = Math.Max(Plan.LengthSamples, GetRequiredLength(Plans, Assets, Configuration, SampleRate));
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
            foreach (var Asset in Assets.Values)
            {
                Asset.Source.Dispose();
            }
        }

        private void EnsurePosition(long Target)
        {
            if (Target < Position)
            {
                Reset();
            }

            Span<float> ScratchLeft = stackalloc float[512];
            Span<float> ScratchRight = stackalloc float[512];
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
                AddStartingVoices();
                double LeftSample = 0;
                double RightSample = 0;
                for (var VoiceIndex = ActiveVoices.Count - 1; VoiceIndex >= 0; VoiceIndex--)
                {
                    var Voice = ActiveVoices[VoiceIndex];
                    if (!Voice.TryRead(Position, Configuration, out var VoiceLeft, out var VoiceRight))
                    {
                        ActiveVoices.RemoveAt(VoiceIndex);
                        continue;
                    }

                    LeftSample += VoiceLeft;
                    RightSample += VoiceRight;
                }

                Left[Index] = (float)LeftSample;
                Right[Index] = (float)RightSample;
            }
        }

        private void AddStartingVoices()
        {
            while (PlanCursor < Plans.Count && Plans[PlanCursor].Note.StartSample <= Position)
            {
                var NoteId = Plans[PlanCursor].Note.Id;
                var Batch = new List<SamplerVoicePlan>();
                while (PlanCursor < Plans.Count && Plans[PlanCursor].Note.StartSample <= Position && Plans[PlanCursor].Note.Id == NoteId)
                {
                    Batch.Add(Plans[PlanCursor++]);
                }

                var ChokeGroups = Batch.Select(Item => Item.Zone.ChokeGroup).Where(Item => Item is not null).ToHashSet(StringComparer.Ordinal);
                foreach (var Voice in ActiveVoices.Where(Item => Item.ChokeGroup is not null && ChokeGroups.Contains(Item.ChokeGroup)))
                {
                    Voice.Choke(Position);
                }

                foreach (var Item in Batch)
                {
                    while (ActiveVoices.Count >= Configuration.VoiceLimit)
                    {
                        var Stolen = ActiveVoices.OrderBy(Voice => Voice.GetEnvelope(Position, Configuration)).ThenBy(Voice => Voice.StartSample).ThenBy(Voice => Voice.StableId, StringComparer.Ordinal).First();
                        ActiveVoices.Remove(Stolen);
                    }

                    ActiveVoices.Add(new Voice(Item, Assets[Item.Zone.AssetRef], SampleRate, Configuration));
                }
            }
        }

        private void Reset()
        {
            PlanCursor = 0;
            Position = 0;
            ActiveVoices.Clear();
        }

        private static long GetRequiredLength(IReadOnlyList<SamplerVoicePlan> Plans, IReadOnlyDictionary<string, PreparedSampleAsset> Assets, SamplerConfiguration Configuration, int OutputSampleRate)
        {
            long Length = 0;
            foreach (var Plan in Plans)
            {
                var Asset = Assets[Plan.Zone.AssetRef];
                var SourceEnd = Plan.Zone.SourceEndSample ?? Asset.Source.Length;
                var EffectiveSourceStart = checked(Plan.Zone.SourceStartSample + Plan.Note.Performance.SampleStartOffsetSamples);
                var SourceFrames = SourceEnd - EffectiveSourceStart;
                var PitchRatio = Math.Pow(2, (Plan.Note.MidiNote - Pitch.ParseMidiNote(Plan.Zone.RootPitch) + ((Plan.Zone.TuneCents + Plan.Note.Performance.TuneCents) / 100d)) / 12d);
                var Increment = (Asset.Source.SampleRate / (double)OutputSampleRate) * PitchRatio;
                var NaturalDuration = Math.Max(1L, checked((long)Math.Ceiling(SourceFrames / Increment)));
                var Duration = Plan.Zone.LoopStartSample is not null
                    ? checked(Plan.Note.DurationSamples + Configuration.ReleaseSamples)
                    : Plan.Zone.OneShot
                        ? NaturalDuration
                        : Math.Min(NaturalDuration, checked(Plan.Note.DurationSamples + Configuration.ReleaseSamples));
                Length = Math.Max(Length, checked(Plan.Note.StartSample + Duration));
            }

            return Length;
        }
    }

    private sealed class Voice
    {
        private const int CacheFrames = 2_048;
        private readonly SamplerVoicePlan Plan;
        private readonly PreparedSampleAsset Asset;
        private readonly double Increment;
        private readonly double Gain;
        private readonly double LeftPan;
        private readonly double RightPan;
        private readonly double LoopCrossfadeFrames;
        private readonly long EffectiveSourceStart;
        private readonly long? DecayOverrideSamples;
        private readonly float[] CacheLeft = new float[CacheFrames];
        private readonly float[] CacheRight = new float[CacheFrames];
        private long CacheStart = -1;
        private int CacheLength;
        private long? ChokeAt;

        public Voice(SamplerVoicePlan Plan, PreparedSampleAsset Asset, int OutputSampleRate, SamplerConfiguration Configuration)
        {
            this.Plan = Plan;
            this.Asset = Asset;
            EffectiveSourceStart = checked(Plan.Zone.SourceStartSample + Plan.Note.Performance.SampleStartOffsetSamples);
            Increment = (Asset.Source.SampleRate / (double)OutputSampleRate) * Math.Pow(2, (Plan.Note.MidiNote - Pitch.ParseMidiNote(Plan.Zone.RootPitch) + ((Plan.Zone.TuneCents + Plan.Note.Performance.TuneCents) / 100d)) / 12d);
            Gain = Configuration.Gain * Math.Pow(10, (Plan.Zone.GainDb + Plan.Note.Performance.GainDb) / 20d) * (Plan.Note.Velocity / 127d);
            var EffectivePan = Math.Clamp(Plan.Zone.Pan + Plan.Note.Performance.Pan, -1, 1);
            var Angle = (EffectivePan + 1) * Math.PI / 4;
            LeftPan = Math.Cos(Angle) * Math.Sqrt(2);
            RightPan = Math.Sin(Angle) * Math.Sqrt(2);
            DecayOverrideSamples = Plan.Note.Performance.DecayMs is double DecayMs
                ? checked((long)Math.Round(DecayMs * OutputSampleRate / 1_000d, MidpointRounding.ToEven))
                : null;
            LoopCrossfadeFrames = Math.Min(
                Configuration.LoopCrossfadeSeconds * Asset.Source.SampleRate,
                Plan.Zone.LoopStartSample is int LoopStart && Plan.Zone.LoopEndSample is int LoopEnd ? (LoopEnd - LoopStart) / 2d : 0);
        }

        public string StableId => $"{Plan.Note.Id}/{Plan.Zone.Id}";

        public long StartSample => Plan.Note.StartSample;

        public string? ChokeGroup => Plan.Zone.ChokeGroup;

        public void Choke(long Position) => ChokeAt = ChokeAt is null ? Position : Math.Min(ChokeAt.Value, Position);

        public double GetEnvelope(long Position, SamplerConfiguration Configuration)
        {
            var Age = Position - Plan.Note.StartSample;
            return Configuration.GetEnvelope(Age, Plan.Note.DurationSamples, Plan.Zone.OneShot, ChokeAt is null ? null : ChokeAt.Value - Plan.Note.StartSample, DecayOverrideSamples);
        }

        public bool TryRead(long Position, SamplerConfiguration Configuration, out double Left, out double Right)
        {
            var Age = Position - Plan.Note.StartSample;
            var Envelope = GetEnvelope(Position, Configuration);
            if (Age < 0)
            {
                Left = 0;
                Right = 0;
                return true;
            }

            long? ChokeAge = ChokeAt is null ? null : ChokeAt.Value - Plan.Note.StartSample;
            if (Configuration.IsEnvelopeComplete(Age, Plan.Note.DurationSamples, Plan.Zone.OneShot, ChokeAge, DecayOverrideSamples))
            {
                Left = 0;
                Right = 0;
                return false;
            }

            if (Envelope <= 0.000001)
            {
                Left = 0;
                Right = 0;
                return true;
            }

            var SourcePosition = EffectiveSourceStart + (Age * Increment);
            var SourceEnd = Plan.Zone.SourceEndSample ?? Asset.Source.Length;
            SourcePosition = MapLoop(SourcePosition, SourceEnd);
            if (SourcePosition >= SourceEnd)
            {
                Left = 0;
                Right = 0;
                return false;
            }

            var Sample = ReadResampled(SourcePosition, SourceEnd);
            var SampleLeft = Sample.Left;
            var SampleRight = Sample.Right;
            Left = SampleLeft * Gain * Envelope * LeftPan;
            Right = SampleRight * Gain * Envelope * RightPan;
            return true;
        }

        private double MapLoop(double SourcePosition, long SourceEnd)
        {
            if (Plan.Zone.LoopStartSample is not int LoopStart || Plan.Zone.LoopEndSample is not int LoopEnd || SourcePosition < LoopEnd)
            {
                return SourcePosition;
            }

            var LoopLength = LoopEnd - LoopStart;
            return LoopStart + ((SourcePosition - LoopStart) % LoopLength);
        }

        private (double Left, double Right) ReadResampled(double SourcePosition, long SourceEnd)
        {
            var Primary = BandLimitedResampler.Interpolate(SourcePosition, Increment, Index => GetFrame(MapFrameIndex(Index, SourceEnd)));
            if (LoopCrossfadeFrames <= 0 || Plan.Zone.LoopStartSample is not int LoopStart || Plan.Zone.LoopEndSample is not int LoopEnd)
            {
                return Primary;
            }

            var CrossfadeStart = LoopEnd - LoopCrossfadeFrames;
            if (SourcePosition < CrossfadeStart)
            {
                return Primary;
            }

            var Position = Math.Clamp((SourcePosition - CrossfadeStart) / LoopCrossfadeFrames, 0, 1);
            var HeadPosition = LoopStart + (SourcePosition - CrossfadeStart);
            var Head = BandLimitedResampler.Interpolate(HeadPosition, Increment, Index => GetFrame(MapFrameIndex(Index, SourceEnd)));
            var Blend = 0.5 - (0.5 * Math.Cos(Math.PI * Position));
            return ((Primary.Left * (1 - Blend)) + (Head.Left * Blend), (Primary.Right * (1 - Blend)) + (Head.Right * Blend));
        }

        private long MapFrameIndex(long Index, long SourceEnd)
        {
            if (Plan.Zone.LoopStartSample is int LoopStart && Plan.Zone.LoopEndSample is int LoopEnd)
            {
                var LoopLength = LoopEnd - LoopStart;
                if (Index >= LoopEnd)
                {
                    return LoopStart + ((Index - LoopStart) % LoopLength);
                }

                if (Index < LoopStart && Index >= LoopStart - BandLimitedResampler.Radius)
                {
                    return LoopEnd - ((LoopStart - Index - 1) % LoopLength) - 1;
                }
            }

            return Math.Clamp(Index, EffectiveSourceStart, SourceEnd - 1);
        }

        private (float Left, float Right) GetFrame(long Index)
        {
            if (Index < CacheStart || Index >= CacheStart + CacheLength)
            {
                CacheStart = (Index / CacheFrames) * CacheFrames;
                CacheLength = Asset.Source.ReadBlock(CacheStart, CacheLeft, CacheRight);
            }

            var Local = checked((int)(Index - CacheStart));
            return Local >= 0 && Local < CacheLength ? (CacheLeft[Local], CacheRight[Local]) : (0, 0);
        }
    }
}
