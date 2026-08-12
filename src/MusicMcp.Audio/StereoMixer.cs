using MusicMcp.Compiler;

namespace MusicMcp.Audio;

public sealed class StereoMixer
{
    public MixResult Mix(
        IReadOnlyList<TrackAudio> Tracks,
        IReadOnlyList<CompiledBus>? Buses = null,
        IReadOnlyList<CompiledAutomationLane>? Automation = null,
        long MinimumLength = 0,
        long MaximumTailSamples = 0)
    {
        if (Tracks.Count == 0)
        {
            throw new ArgumentException("At least one track is required.", nameof(Tracks));
        }

        var SampleRate = Tracks[0].Buffer.SampleRate;
        if (Tracks.Any(Item => Item.Buffer.SampleRate != SampleRate))
        {
            throw new InvalidOperationException("All track sources must share a sample rate.");
        }

        Buses ??= [];
        Automation ??= [];
        var HasTailEffect = Tracks.Any(Item => BuiltinEffects.HasTail(Item.Mixer.Inserts)) || Buses.Any(Item => BuiltinEffects.HasTail(Item.Mixer.Inserts));
        var SourceLength = Math.Max(MinimumLength, Tracks.Max(Item => (long)Item.Buffer.Length));
        var TailLimit = checked(MinimumLength + MaximumTailSamples);
        var Length = HasTailEffect
            ? TailLimit
            : Math.Min(SourceLength, TailLimit);
        if (Length > int.MaxValue)
        {
            throw new InvalidOperationException("Phase-two mixing is limited to Int32.MaxValue frames.");
        }

        var FrameCount = (int)Length;
        var BusDefinitions = Buses.ToDictionary(Item => Item.Id, StringComparer.Ordinal);
        if (!BusDefinitions.ContainsKey("Bus.Master"))
        {
            BusDefinitions.Add("Bus.Master", new CompiledBus("Bus.Master", "Master", new CompiledMixerChannel(0, 0, [], [], "Bus.Master")));
        }

        var BusBuffers = BusDefinitions.Keys.ToDictionary(Item => Item, _ => GetSilent(SampleRate, FrameCount), StringComparer.Ordinal);
        var Curves = Automation.ToDictionary(Item => Item.Target, Item => new AutomationCurve(Item), StringComparer.Ordinal);
        var Stems = new Dictionary<string, FloatStereoBuffer>(StringComparer.Ordinal);
        foreach (var Track in Tracks.OrderBy(Item => Item.TrackId, StringComparer.Ordinal))
        {
            var Working = Pad(Track.Buffer, FrameCount);
            BuiltinEffects.Process(Working, Track.Mixer.Inserts);
            AddSends(Working, Track.Mixer.Sends.Where(Item => Item.Position == "PreFader"), BusBuffers);
            ApplyFader(Working, Track.TrackId, Track.Mixer, Curves);
            Stems.Add(Track.TrackId, Clone(Working));
            AddSends(Working, Track.Mixer.Sends.Where(Item => Item.Position == "PostFader"), BusBuffers);
            AddTo(BusBuffers[Track.Mixer.OutputBusRef], Working, 1);
        }

        var PublishedBuses = new Dictionary<string, FloatStereoBuffer>(StringComparer.Ordinal);
        foreach (var BusId in GetBusOrder(BusDefinitions))
        {
            var Definition = BusDefinitions[BusId];
            var Working = BusBuffers[BusId];
            BuiltinEffects.Process(Working, Definition.Mixer.Inserts);
            AddSends(Working, Definition.Mixer.Sends.Where(Item => Item.Position == "PreFader"), BusBuffers);
            ApplyFader(Working, BusId, Definition.Mixer, Curves);
            AddSends(Working, Definition.Mixer.Sends.Where(Item => Item.Position == "PostFader"), BusBuffers);
            PublishedBuses.Add(BusId, Clone(Working));
            if (Definition.Mixer.OutputBusRef != BusId)
            {
                AddTo(BusBuffers[Definition.Mixer.OutputBusRef], Working, 1);
            }
        }

        var Master = PublishedBuses["Bus.Master"];
        var Peak = 0f;
        for (var Index = 0; Index < Master.Length; Index++)
        {
            Peak = Math.Max(Peak, Math.Max(Math.Abs(Master.Left[Index]), Math.Abs(Master.Right[Index])));
        }

        return new MixResult(Master, Stems, PublishedBuses, Peak);
    }

    private static void ApplyFader(
        FloatStereoBuffer Buffer,
        string ChannelId,
        CompiledMixerChannel Mixer,
        IReadOnlyDictionary<string, AutomationCurve> Curves)
    {
        Curves.TryGetValue($"{ChannelId}/Mixer/VolumeDb", out var VolumeCurve);
        Curves.TryGetValue($"{ChannelId}/Mixer/Pan", out var PanCurve);
        for (var Index = 0; Index < Buffer.Length; Index++)
        {
            var VolumeDb = VolumeCurve?.GetValue(Index) ?? Mixer.VolumeDb;
            var Pan = Math.Clamp(PanCurve?.GetValue(Index) ?? Mixer.Pan, -1, 1);
            var Gain = Math.Pow(10, VolumeDb / 20d);
            var PanAngle = (Pan + 1d) * Math.PI / 4d;
            var LeftGain = Gain * Math.Cos(PanAngle) * Math.Sqrt(2d);
            var RightGain = Gain * Math.Sin(PanAngle) * Math.Sqrt(2d);
            Buffer.Left[Index] = (float)(Buffer.Left[Index] * LeftGain);
            Buffer.Right[Index] = (float)(Buffer.Right[Index] * RightGain);
        }
    }

    private static void AddSends(FloatStereoBuffer Source, IEnumerable<CompiledSend> Sends, IReadOnlyDictionary<string, FloatStereoBuffer> Buses)
    {
        foreach (var Send in Sends)
        {
            AddTo(Buses[Send.BusRef], Source, Math.Pow(10, Send.LevelDb / 20d));
        }
    }

    private static IReadOnlyList<string> GetBusOrder(IReadOnlyDictionary<string, CompiledBus> Buses)
    {
        var Edges = Buses.ToDictionary(Item => Item.Key, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        var Indegree = Buses.ToDictionary(Item => Item.Key, _ => 0, StringComparer.Ordinal);
        foreach (var Bus in Buses.Values)
        {
            var Targets = Bus.Mixer.Sends.Select(Item => Item.BusRef)
                .Append(Bus.Mixer.OutputBusRef)
                .Where(Item => Item != Bus.Id)
                .Distinct(StringComparer.Ordinal);
            foreach (var Target in Targets)
            {
                if (Edges[Bus.Id].Add(Target))
                {
                    Indegree[Target]++;
                }
            }
        }

        var Ready = new SortedSet<string>(Indegree.Where(Item => Item.Value == 0).Select(Item => Item.Key), StringComparer.Ordinal);
        var Result = new List<string>();
        while (Ready.Count > 0)
        {
            var Current = Ready.Min!;
            Ready.Remove(Current);
            Result.Add(Current);
            foreach (var Target in Edges[Current])
            {
                Indegree[Target]--;
                if (Indegree[Target] == 0)
                {
                    Ready.Add(Target);
                }
            }
        }

        return Result.Count == Buses.Count ? Result : throw new InvalidOperationException("The mixer graph contains a cycle.");
    }

    private static FloatStereoBuffer Pad(FloatStereoBuffer Source, int Length)
    {
        Source.Validate();
        var Result = GetSilent(Source.SampleRate, Length);
        Array.Copy(Source.Left, Result.Left, Math.Min(Source.Length, Length));
        Array.Copy(Source.Right, Result.Right, Math.Min(Source.Length, Length));
        return Result;
    }

    private static FloatStereoBuffer Clone(FloatStereoBuffer Source) => new(Source.SampleRate, (float[])Source.Left.Clone(), (float[])Source.Right.Clone());

    private static FloatStereoBuffer GetSilent(int SampleRate, int Length) => new(SampleRate, new float[Length], new float[Length]);

    private static void AddTo(FloatStereoBuffer Destination, FloatStereoBuffer Source, double Gain)
    {
        for (var Index = 0; Index < Math.Min(Destination.Length, Source.Length); Index++)
        {
            Destination.Left[Index] += (float)(Source.Left[Index] * Gain);
            Destination.Right[Index] += (float)(Source.Right[Index] * Gain);
        }
    }

    private sealed class AutomationCurve
    {
        private readonly CompiledAutomationLane Lane;

        public AutomationCurve(CompiledAutomationLane Lane)
        {
            this.Lane = Lane;
        }

        public double GetValue(long Sample)
        {
            var Points = Lane.Points;
            if (Sample <= Points[0].Sample)
            {
                return Points[0].Value;
            }

            for (var Index = 1; Index < Points.Count; Index++)
            {
                if (Sample <= Points[Index].Sample)
                {
                    var Previous = Points[Index - 1];
                    if (Lane.Interpolation == "Step")
                    {
                        return Previous.Value;
                    }

                    var Fraction = (Sample - Previous.Sample) / (double)(Points[Index].Sample - Previous.Sample);
                    return Previous.Value + ((Points[Index].Value - Previous.Value) * Fraction);
                }
            }

            return Points[^1].Value;
        }
    }
}
