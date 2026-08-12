using MusicMcp.Compiler;

namespace MusicMcp.Audio;

public sealed record TrackBlockSource(string TrackId, IAudioBlockSource Source, CompiledMixerChannel Mixer);

public sealed record StreamingMixOutputs(
    string MasterPath,
    IReadOnlyDictionary<string, string> StemPaths,
    IReadOnlyDictionary<string, string> BusPaths,
    int BitDepth,
    int Seed);

public sealed record StreamingMixResult(long Frames, float Peak, long MaximumWorkingSetBytes);

public sealed class StreamingMixer
{
    public StreamingMixResult MixToFiles(
        IReadOnlyList<TrackBlockSource> Tracks,
        IReadOnlyList<CompiledBus> Buses,
        IReadOnlyList<CompiledAutomationLane> Automation,
        long MinimumLength,
        long MaximumTailSamples,
        int BlockSize,
        StreamingMixOutputs Outputs)
    {
        if (Tracks.Count == 0)
        {
            throw new ArgumentException("At least one track is required.", nameof(Tracks));
        }

        if (BlockSize is < 16 or > 65_536)
        {
            throw new ArgumentOutOfRangeException(nameof(BlockSize));
        }

        var SampleRate = Tracks[0].Source.SampleRate;
        if (Tracks.Any(Item => Item.Source.SampleRate != SampleRate))
        {
            throw new InvalidOperationException("All track sources must share a sample rate.");
        }

        var HasTailEffect = Tracks.Any(Item => BuiltinEffects.HasTail(Item.Mixer.Inserts)) || Buses.Any(Item => BuiltinEffects.HasTail(Item.Mixer.Inserts));
        var SourceLength = Math.Max(MinimumLength, Tracks.Max(Item => Item.Source.Length));
        var TailLimit = checked(MinimumLength + MaximumTailSamples);
        var Length = HasTailEffect ? TailLimit : Math.Min(SourceLength, TailLimit);

        var BusDefinitions = Buses.ToDictionary(Item => Item.Id, StringComparer.Ordinal);
        if (!BusDefinitions.ContainsKey("Bus.Master"))
        {
            BusDefinitions.Add("Bus.Master", new CompiledBus("Bus.Master", "Master", new CompiledMixerChannel(0, 0, [], [], "Bus.Master")));
        }

        var BusOrder = GetBusOrder(BusDefinitions);
        var Curves = Automation.ToDictionary(Item => Item.Target, Item => new AutomationCurve(Item), StringComparer.Ordinal);
        var TrackProcessors = Tracks.ToDictionary(Item => Item.TrackId, Item => new EffectChain(SampleRate, Item.Mixer.Inserts), StringComparer.Ordinal);
        var BusProcessors = BusDefinitions.ToDictionary(Item => Item.Key, Item => new EffectChain(SampleRate, Item.Value.Mixer.Inserts), StringComparer.Ordinal);
        var BusBuffers = BusDefinitions.Keys.ToDictionary(Item => Item, _ => new BlockBuffer(BlockSize), StringComparer.Ordinal);
        var TrackBuffer = new BlockBuffer(BlockSize);
        var Writers = new List<StreamingWavWriter>();
        var StemWriters = new Dictionary<string, StreamingWavWriter>(StringComparer.Ordinal);
        var BusWriters = new Dictionary<string, StreamingWavWriter>(StringComparer.Ordinal);
        try
        {
            var MasterWriter = GetWriter(Outputs.MasterPath, "Master");
            foreach (var Track in Tracks)
            {
                StemWriters.Add(Track.TrackId, GetWriter(Outputs.StemPaths[Track.TrackId], $"Stem:{Track.TrackId}"));
            }

            foreach (var Bus in Outputs.BusPaths)
            {
                BusWriters.Add(Bus.Key, GetWriter(Bus.Value, $"Bus:{Bus.Key}"));
            }

            var Peak = 0f;
            for (long BlockStart = 0; BlockStart < Length; BlockStart += BlockSize)
            {
                var Count = checked((int)Math.Min(BlockSize, Length - BlockStart));
                foreach (var Buffer in BusBuffers.Values)
                {
                    Buffer.Clear(Count);
                }

                foreach (var Track in Tracks.OrderBy(Item => Item.TrackId, StringComparer.Ordinal))
                {
                    TrackBuffer.Clear(Count);
                    _ = Track.Source.ReadBlock(BlockStart, TrackBuffer.Left.AsSpan(0, Count), TrackBuffer.Right.AsSpan(0, Count));
                    TrackProcessors[Track.TrackId].Process(TrackBuffer.Left.AsSpan(0, Count), TrackBuffer.Right.AsSpan(0, Count));
                    AddSends(TrackBuffer, Count, Track.Mixer.Sends.Where(Item => Item.Position == "PreFader"), BusBuffers);
                    ApplyFader(TrackBuffer, Count, BlockStart, Track.TrackId, Track.Mixer, Curves);
                    StemWriters[Track.TrackId].Write(TrackBuffer.Left.AsSpan(0, Count), TrackBuffer.Right.AsSpan(0, Count));
                    AddSends(TrackBuffer, Count, Track.Mixer.Sends.Where(Item => Item.Position == "PostFader"), BusBuffers);
                    AddTo(BusBuffers[Track.Mixer.OutputBusRef], TrackBuffer, Count, 1);
                }

                foreach (var BusId in BusOrder)
                {
                    var Definition = BusDefinitions[BusId];
                    var Working = BusBuffers[BusId];
                    BusProcessors[BusId].Process(Working.Left.AsSpan(0, Count), Working.Right.AsSpan(0, Count));
                    AddSends(Working, Count, Definition.Mixer.Sends.Where(Item => Item.Position == "PreFader"), BusBuffers);
                    ApplyFader(Working, Count, BlockStart, BusId, Definition.Mixer, Curves);
                    AddSends(Working, Count, Definition.Mixer.Sends.Where(Item => Item.Position == "PostFader"), BusBuffers);
                    if (BusId == "Bus.Master")
                    {
                        MasterWriter.Write(Working.Left.AsSpan(0, Count), Working.Right.AsSpan(0, Count));
                        for (var Index = 0; Index < Count; Index++)
                        {
                            Peak = Math.Max(Peak, Math.Max(Math.Abs(Working.Left[Index]), Math.Abs(Working.Right[Index])));
                        }
                    }
                    else if (BusWriters.TryGetValue(BusId, out var BusWriter))
                    {
                        BusWriter.Write(Working.Left.AsSpan(0, Count), Working.Right.AsSpan(0, Count));
                    }

                    if (Definition.Mixer.OutputBusRef != BusId)
                    {
                        AddTo(BusBuffers[Definition.Mixer.OutputBusRef], Working, Count, 1);
                    }
                }
            }

            var WorkingBytes = checked((long)(BusBuffers.Count + 1) * BlockSize * 2 * sizeof(float));
            return new StreamingMixResult(Length, Peak, WorkingBytes);

            StreamingWavWriter GetWriter(string Path, string Name)
            {
                var Writer = new StreamingWavWriter(Path, SampleRate, Outputs.BitDepth, GetDitherSeed(Outputs.Seed, Name));
                Writers.Add(Writer);
                return Writer;
            }
        }
        finally
        {
            foreach (var Writer in Writers)
            {
                Writer.Dispose();
            }
        }
    }

    private static void ApplyFader(BlockBuffer Buffer, int Count, long BlockStart, string ChannelId, CompiledMixerChannel Mixer, IReadOnlyDictionary<string, AutomationCurve> Curves)
    {
        Curves.TryGetValue($"{ChannelId}/Mixer/VolumeDb", out var VolumeCurve);
        Curves.TryGetValue($"{ChannelId}/Mixer/Pan", out var PanCurve);
        for (var Index = 0; Index < Count; Index++)
        {
            var Sample = BlockStart + Index;
            var VolumeDb = VolumeCurve?.GetValue(Sample) ?? Mixer.VolumeDb;
            var Pan = Math.Clamp(PanCurve?.GetValue(Sample) ?? Mixer.Pan, -1, 1);
            var Gain = Math.Pow(10, VolumeDb / 20d);
            var PanAngle = (Pan + 1d) * Math.PI / 4d;
            Buffer.Left[Index] = (float)(Buffer.Left[Index] * Gain * Math.Cos(PanAngle) * Math.Sqrt(2d));
            Buffer.Right[Index] = (float)(Buffer.Right[Index] * Gain * Math.Sin(PanAngle) * Math.Sqrt(2d));
        }
    }

    private static void AddSends(BlockBuffer Source, int Count, IEnumerable<CompiledSend> Sends, IReadOnlyDictionary<string, BlockBuffer> Buses)
    {
        foreach (var Send in Sends)
        {
            AddTo(Buses[Send.BusRef], Source, Count, Math.Pow(10, Send.LevelDb / 20d));
        }
    }

    private static void AddTo(BlockBuffer Destination, BlockBuffer Source, int Count, double Gain)
    {
        for (var Index = 0; Index < Count; Index++)
        {
            Destination.Left[Index] += (float)(Source.Left[Index] * Gain);
            Destination.Right[Index] += (float)(Source.Right[Index] * Gain);
        }
    }

    private static IReadOnlyList<string> GetBusOrder(IReadOnlyDictionary<string, CompiledBus> Buses)
    {
        var Edges = Buses.ToDictionary(Item => Item.Key, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        var Indegree = Buses.ToDictionary(Item => Item.Key, _ => 0, StringComparer.Ordinal);
        foreach (var Bus in Buses.Values)
        {
            foreach (var Target in Bus.Mixer.Sends.Select(Item => Item.BusRef).Append(Bus.Mixer.OutputBusRef).Where(Item => Item != Bus.Id).Distinct(StringComparer.Ordinal))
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
                if (--Indegree[Target] == 0)
                {
                    Ready.Add(Target);
                }
            }
        }

        return Result.Count == Buses.Count ? Result : throw new InvalidOperationException("The mixer graph contains a cycle.");
    }

    private static int GetDitherSeed(int Seed, string Name)
    {
        var Bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{Seed}:{Name}"));
        return BitConverter.ToInt32(Bytes, 0);
    }

    private sealed class BlockBuffer(int Length)
    {
        public float[] Left { get; } = new float[Length];

        public float[] Right { get; } = new float[Length];

        public void Clear(int Count)
        {
            Left.AsSpan(0, Count).Clear();
            Right.AsSpan(0, Count).Clear();
        }
    }

    private sealed class AutomationCurve(CompiledAutomationLane Lane)
    {
        private int Cursor;

        public double GetValue(long Sample)
        {
            var Points = Lane.Points;
            while (Cursor + 1 < Points.Count && Sample > Points[Cursor + 1].Sample)
            {
                Cursor++;
            }

            if (Sample <= Points[0].Sample || Cursor + 1 >= Points.Count)
            {
                return Cursor + 1 >= Points.Count ? Points[^1].Value : Points[0].Value;
            }

            var Previous = Points[Cursor];
            var Next = Points[Cursor + 1];
            if (Lane.Interpolation == "Step")
            {
                return Previous.Value;
            }

            var Fraction = (Sample - Previous.Sample) / (double)(Next.Sample - Previous.Sample);
            return Previous.Value + ((Next.Value - Previous.Value) * Fraction);
        }
    }
}
