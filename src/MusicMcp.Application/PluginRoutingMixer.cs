using MusicMcp.Audio;
using MusicMcp.Compiler;
using MusicMcp.Domain;
using MusicMcp.PluginProtocol;

namespace MusicMcp.Application;

public sealed record PluginEffectManifest(
    string ChannelId,
    string EffectId,
    string Format,
    string PluginId,
    string PackageSha256,
    string BinarySha256,
    string DescriptorSha256,
    string? StateSha256,
    string OutputSha256,
    uint LatencySamples,
    PluginTailReport Tail,
    PluginCompatibilityLevel Compatibility,
    IReadOnlyList<PluginRestartObservation> RestartObservations);

public sealed record PluginRoutingMixResult(StreamingMixResult Mix, IReadOnlyList<PluginEffectManifest> Effects);

public sealed class PluginRoutingMixer(PluginInspectionService Plugins)
{
    public async Task<PluginRoutingMixResult> MixAsync(
        RenderPlan Plan,
        IReadOnlyList<TrackBlockSource> Tracks,
        IReadOnlyDictionary<string, ProjectAsset> Assets,
        int BlockSize,
        StreamingMixOutputs Outputs,
        string JobDirectory,
        CancellationToken CancellationToken)
    {
        var AbsoluteEnd = checked(Plan.LengthSamples + Plan.MaximumTailSamples);
        var Sequence = 0;
        var Effects = new List<PluginEffectManifest>();
        var Contributions = new Dictionary<string, List<Contribution>>(StringComparer.Ordinal);
        var Buses = Plan.Buses.ToDictionary(Item => Item.Id, StringComparer.Ordinal);
        if (!Buses.ContainsKey("Bus.Master")) Buses.Add("Bus.Master", new CompiledBus("Bus.Master", "Master", new CompiledMixerChannel(0, 0, [], [], "Bus.Master")));
        foreach (var BusId in Buses.Keys) Contributions.Add(BusId, []);

        foreach (var Track in Tracks.OrderBy(Item => Item.TrackId, StringComparer.Ordinal))
        {
            CancellationToken.ThrowIfCancellationRequested();
            var SourceLength = Math.Min(AbsoluteEnd, Math.Max(Plan.LengthSamples, Track.Source.Length));
            var SourcePath = Next("TrackSource");
            WriteSource(Track.Source, SourcePath, SourceLength, Plan.SampleRate, BlockSize, Plan.Seed);
            var Inserted = await ProcessChain(Track.TrackId, SourcePath, Track.Mixer.Inserts);
            AddSends(Inserted, Track.Mixer.Sends.Where(Item => Item.Position == "PreFader"));
            var FaderPath = Next("TrackFader");
            ProcessFader(Inserted, FaderPath, Track.TrackId, Track.Mixer, Plan.Automation, BlockSize, Plan.Seed);
            WriteAligned(FaderPath, Outputs.StemPaths[Track.TrackId], AbsoluteEnd, Outputs.BitDepth, Plan.Seed, BlockSize);
            AddSends(FaderPath, Track.Mixer.Sends.Where(Item => Item.Position == "PostFader"));
            Contributions[Track.Mixer.OutputBusRef].Add(new Contribution(FaderPath, 1));
        }

        foreach (var BusId in GetBusOrder(Buses))
        {
            CancellationToken.ThrowIfCancellationRequested();
            var Definition = Buses[BusId];
            var SumPath = Next("BusSum");
            Sum(Contributions[BusId], SumPath, Plan.SampleRate, BlockSize, Plan.Seed);
            var Inserted = await ProcessChain(BusId, SumPath, Definition.Mixer.Inserts);
            AddSends(Inserted, Definition.Mixer.Sends.Where(Item => Item.Position == "PreFader"));
            var FaderPath = Next("BusFader");
            ProcessFader(Inserted, FaderPath, BusId, Definition.Mixer, Plan.Automation, BlockSize, Plan.Seed);
            AddSends(FaderPath, Definition.Mixer.Sends.Where(Item => Item.Position == "PostFader"));
            if (BusId == "Bus.Master") WriteAligned(FaderPath, Outputs.MasterPath, AbsoluteEnd, Outputs.BitDepth, Plan.Seed, BlockSize);
            else if (Outputs.BusPaths.TryGetValue(BusId, out var BusOutput)) WriteAligned(FaderPath, BusOutput, AbsoluteEnd, Outputs.BitDepth, Plan.Seed, BlockSize);
            if (Definition.Mixer.OutputBusRef != BusId) Contributions[Definition.Mixer.OutputBusRef].Add(new Contribution(FaderPath, 1));
        }

        using var Master = new WavBlockSource(Outputs.MasterPath);
        var Peak = GetPeak(Master, BlockSize);
        return new PluginRoutingMixResult(new StreamingMixResult(AbsoluteEnd, Peak, checked((long)(Buses.Count + 4) * BlockSize * 2 * sizeof(float))), Effects);

        string Next(string Kind) => Path.Combine(JobDirectory, $"Graph.{Sequence++:D4}.{Kind}.raw.wav");

        void AddSends(string Source, IEnumerable<CompiledSend> Sends)
        {
            foreach (var Send in Sends) Contributions[Send.BusRef].Add(new Contribution(Source, Math.Pow(10, Send.LevelDb / 20d)));
        }

        async Task<string> ProcessChain(string ChannelId, string InputPath, IReadOnlyList<CompiledEffect> Chain)
        {
            var Current = InputPath;
            foreach (var Effect in Chain)
            {
                if (Effect.Bypass) continue;
                var Wet = Next("EffectWet");
                if (Effect.Type == "Plugin")
                {
                    var Result = await Plugins.RenderEffectAsync(Plan, ChannelId, Effect, Current, Wet, AbsoluteEnd, Assets, BlockSize, CancellationToken);
                    var Binding = Effect.Plugin!;
                    Effects.Add(new PluginEffectManifest(ChannelId, Effect.Id, Binding.Format, Binding.PluginId, Binding.PackageSha256, Binding.BinarySha256,
                        Binding.DescriptorSha256, Result.StateAssetSha256, Result.Response.OutputSha256!, Result.Response.Provenance!.ReportedLatencySamples,
                        Result.Response.Provenance.Tail, Result.Response.Compatibility, Result.Response.RestartObservations ?? []));
                }
                else
                {
                    ProcessBuiltin(Current, Wet, Effect, AbsoluteEnd, Plan.SampleRate, BlockSize, Plan.Seed);
                }
                if (Effect.Mix >= 1) Current = Wet;
                else if (Effect.Mix <= 0) { File.Delete(Wet); }
                else
                {
                    var Mixed = Next("EffectMix");
                    Mix(Current, Wet, Mixed, Effect.Mix, Plan.SampleRate, BlockSize, Plan.Seed);
                    Current = Mixed;
                }
            }
            return Current;
        }
    }

    private static void WriteSource(IAudioBlockSource Source, string OutputPath, long Length, int SampleRate, int BlockSize, int Seed)
    {
        using var Writer = new StreamingWavWriter(OutputPath, SampleRate, 32, Seed);
        var Left = new float[BlockSize];
        var Right = new float[BlockSize];
        for (long Start = 0; Start < Length; Start += BlockSize)
        {
            var Count = (int)Math.Min(BlockSize, Length - Start);
            Source.ReadBlock(Start, Left.AsSpan(0, Count), Right.AsSpan(0, Count));
            Writer.Write(Left.AsSpan(0, Count), Right.AsSpan(0, Count));
        }
    }

    private static void ProcessBuiltin(string InputPath, string OutputPath, CompiledEffect Effect, long MaximumFrames, int SampleRate, int BlockSize, int Seed)
    {
        using var Input = new WavBlockSource(InputPath);
        var Length = Effect.Type is "Builtin.Delay" or "Builtin.RoomReverb" ? MaximumFrames : Input.Length;
        using var Writer = new StreamingWavWriter(OutputPath, SampleRate, 32, Seed);
        var Processor = new EffectChain(SampleRate, [Effect]);
        var Left = new float[BlockSize];
        var Right = new float[BlockSize];
        for (long Start = 0; Start < Length; Start += BlockSize)
        {
            var Count = (int)Math.Min(BlockSize, Length - Start);
            Input.ReadBlock(Start, Left.AsSpan(0, Count), Right.AsSpan(0, Count));
            Processor.Process(Left.AsSpan(0, Count), Right.AsSpan(0, Count));
            Writer.Write(Left.AsSpan(0, Count), Right.AsSpan(0, Count));
        }
    }

    private static void Mix(string DryPath, string WetPath, string OutputPath, double Wet, int SampleRate, int BlockSize, int Seed)
    {
        using var Dry = new WavBlockSource(DryPath);
        using var WetSource = new WavBlockSource(WetPath);
        var Length = Math.Max(Dry.Length, WetSource.Length);
        using var Writer = new StreamingWavWriter(OutputPath, SampleRate, 32, Seed);
        var DryLeft = new float[BlockSize]; var DryRight = new float[BlockSize]; var WetLeft = new float[BlockSize]; var WetRight = new float[BlockSize];
        for (long Start = 0; Start < Length; Start += BlockSize)
        {
            var Count = (int)Math.Min(BlockSize, Length - Start);
            Dry.ReadBlock(Start, DryLeft.AsSpan(0, Count), DryRight.AsSpan(0, Count));
            WetSource.ReadBlock(Start, WetLeft.AsSpan(0, Count), WetRight.AsSpan(0, Count));
            for (var Index = 0; Index < Count; Index++) { DryLeft[Index] = (float)((DryLeft[Index] * (1 - Wet)) + (WetLeft[Index] * Wet)); DryRight[Index] = (float)((DryRight[Index] * (1 - Wet)) + (WetRight[Index] * Wet)); }
            Writer.Write(DryLeft.AsSpan(0, Count), DryRight.AsSpan(0, Count));
        }
    }

    private static void Sum(IReadOnlyList<Contribution> Inputs, string OutputPath, int SampleRate, int BlockSize, int Seed)
    {
        var Sources = Inputs.Select(Item => (Item, Source: new WavBlockSource(Item.Path))).ToArray();
        try
        {
            var Length = Sources.Length == 0 ? 0 : Sources.Max(Item => Item.Source.Length);
            using var Writer = new StreamingWavWriter(OutputPath, SampleRate, 32, Seed);
            var Left = new float[BlockSize]; var Right = new float[BlockSize]; var TempLeft = new float[BlockSize]; var TempRight = new float[BlockSize];
            for (long Start = 0; Start < Length; Start += BlockSize)
            {
                var Count = (int)Math.Min(BlockSize, Length - Start); Left.AsSpan(0, Count).Clear(); Right.AsSpan(0, Count).Clear();
                foreach (var Pair in Sources)
                {
                    Pair.Source.ReadBlock(Start, TempLeft.AsSpan(0, Count), TempRight.AsSpan(0, Count));
                    for (var Index = 0; Index < Count; Index++) { Left[Index] += (float)(TempLeft[Index] * Pair.Item.Gain); Right[Index] += (float)(TempRight[Index] * Pair.Item.Gain); }
                }
                Writer.Write(Left.AsSpan(0, Count), Right.AsSpan(0, Count));
            }
        }
        finally { foreach (var Pair in Sources) Pair.Source.Dispose(); }
    }

    private static void ProcessFader(string InputPath, string OutputPath, string ChannelId, CompiledMixerChannel Mixer, IReadOnlyList<CompiledAutomationLane> Automation, int BlockSize, int Seed)
    {
        using var Input = new WavBlockSource(InputPath);
        using var Writer = new StreamingWavWriter(OutputPath, Input.SampleRate, 32, Seed);
        var Volume = Automation.FirstOrDefault(Item => Item.Target == $"{ChannelId}/Mixer/VolumeDb");
        var Pan = Automation.FirstOrDefault(Item => Item.Target == $"{ChannelId}/Mixer/Pan");
        var Left = new float[BlockSize]; var Right = new float[BlockSize];
        for (long Start = 0; Start < Input.Length; Start += BlockSize)
        {
            var Count = (int)Math.Min(BlockSize, Input.Length - Start); Input.ReadBlock(Start, Left.AsSpan(0, Count), Right.AsSpan(0, Count));
            for (var Index = 0; Index < Count; Index++)
            {
                var Sample = Start + Index; var Db = GetValue(Volume, Sample, Mixer.VolumeDb); var PanValue = Math.Clamp(GetValue(Pan, Sample, Mixer.Pan), -1, 1);
                var Gain = Math.Pow(10, Db / 20d); var Angle = (PanValue + 1) * Math.PI / 4;
                Left[Index] = (float)(Left[Index] * Gain * Math.Cos(Angle) * Math.Sqrt(2)); Right[Index] = (float)(Right[Index] * Gain * Math.Sin(Angle) * Math.Sqrt(2));
            }
            Writer.Write(Left.AsSpan(0, Count), Right.AsSpan(0, Count));
        }
    }

    private static double GetValue(CompiledAutomationLane? Lane, long Sample, double DefaultValue)
    {
        if (Lane is null || Lane.Points.Count == 0) return DefaultValue;
        var Next = 0; while (Next < Lane.Points.Count && Lane.Points[Next].Sample <= Sample) Next++;
        if (Next == 0) return Lane.Points[0].Value; if (Next >= Lane.Points.Count) return Lane.Points[^1].Value;
        var Previous = Lane.Points[Next - 1]; var Following = Lane.Points[Next]; if (Lane.Interpolation == "Step") return Previous.Value;
        return Previous.Value + ((Following.Value - Previous.Value) * ((Sample - Previous.Sample) / (double)(Following.Sample - Previous.Sample)));
    }

    private static void WriteAligned(string InputPath, string OutputPath, long Length, int BitDepth, int Seed, int BlockSize)
    {
        using var Input = new WavBlockSource(InputPath); using var Writer = new StreamingWavWriter(OutputPath, Input.SampleRate, BitDepth, Seed);
        var Left = new float[BlockSize]; var Right = new float[BlockSize];
        for (long Start = 0; Start < Length; Start += BlockSize) { var Count = (int)Math.Min(BlockSize, Length - Start); Input.ReadBlock(Start, Left.AsSpan(0, Count), Right.AsSpan(0, Count)); Writer.Write(Left.AsSpan(0, Count), Right.AsSpan(0, Count)); }
    }

    private static float GetPeak(IAudioBlockSource Source, int BlockSize)
    {
        var Left = new float[BlockSize]; var Right = new float[BlockSize]; var Peak = 0f;
        for (long Start = 0; Start < Source.Length; Start += BlockSize) { var Count = (int)Math.Min(BlockSize, Source.Length - Start); Source.ReadBlock(Start, Left.AsSpan(0, Count), Right.AsSpan(0, Count)); for (var Index = 0; Index < Count; Index++) Peak = Math.Max(Peak, Math.Max(Math.Abs(Left[Index]), Math.Abs(Right[Index]))); }
        return Peak;
    }

    private static IReadOnlyList<string> GetBusOrder(IReadOnlyDictionary<string, CompiledBus> Buses)
    {
        var Edges = Buses.ToDictionary(Item => Item.Key, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        var Indegree = Buses.ToDictionary(Item => Item.Key, _ => 0, StringComparer.Ordinal);
        foreach (var Bus in Buses.Values) foreach (var Target in Bus.Mixer.Sends.Select(Item => Item.BusRef).Append(Bus.Mixer.OutputBusRef).Where(Item => Item != Bus.Id).Distinct(StringComparer.Ordinal)) if (Edges[Bus.Id].Add(Target)) Indegree[Target]++;
        var Ready = new SortedSet<string>(Indegree.Where(Item => Item.Value == 0).Select(Item => Item.Key), StringComparer.Ordinal); var Result = new List<string>();
        while (Ready.Count > 0) { var Current = Ready.Min!; Ready.Remove(Current); Result.Add(Current); foreach (var Target in Edges[Current]) if (--Indegree[Target] == 0) Ready.Add(Target); }
        return Result.Count == Buses.Count ? Result : throw new InvalidOperationException("The mixer graph contains a cycle.");
    }

    private sealed record Contribution(string Path, double Gain);
}
