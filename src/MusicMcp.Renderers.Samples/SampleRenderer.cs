using System.Buffers;
using MusicMcp.Audio;
using MusicMcp.Compiler;
using MusicMcp.Domain;
using MusicMcp.IO;

namespace MusicMcp.Renderers.Samples;

public sealed record SampleAssetUse(string Id, string Path, string Sha256);

public sealed record RenderedSampleTrack(string TrackId, FloatStereoBuffer Audio, IReadOnlyList<SampleAssetUse> Assets);

public sealed record OpenedSampleTrack(string TrackId, IAudioBlockSource Source, IReadOnlyList<SampleAssetUse> Assets);

public sealed class SampleRenderer
{
    public RenderedSampleTrack RenderTrack(
        RenderPlan Plan,
        CompiledTrack Track,
        IReadOnlyDictionary<string, ProjectAsset> Assets,
        string ProjectRoot)
    {
        var Opened = OpenTrackSource(Plan, Track, Assets, ProjectRoot);
        using var Source = Opened.Source;
        if (Source.Length > int.MaxValue)
        {
            throw new InvalidOperationException("Buffered compatibility rendering is limited to Int32.MaxValue frames.");
        }

        var Left = new float[(int)Source.Length];
        var Right = new float[(int)Source.Length];
        _ = Source.ReadBlock(0, Left, Right);
        return new RenderedSampleTrack(Track.Id, new FloatStereoBuffer(Plan.SampleRate, Left, Right), Opened.Assets);
    }

    public OpenedSampleTrack OpenTrackSource(
        RenderPlan Plan,
        CompiledTrack Track,
        IReadOnlyDictionary<string, ProjectAsset> Assets,
        string ProjectRoot)
    {
        var FileSystem = new WorkspaceFileSystem(ProjectRoot);
        var Source = new SampleTrackBlockSource(Plan, Track, Assets, FileSystem);
        return new OpenedSampleTrack(Track.Id, Source, Source.Assets);
    }

    private static double GetFadeEnvelope(long Index, long Length, long FadeIn, long FadeOut)
    {
        var Envelope = 1d;
        if (FadeIn > 0 && Index < FadeIn)
        {
            Envelope = Math.Min(Envelope, Index / (double)FadeIn);
        }

        var Remaining = Length - 1 - Index;
        if (FadeOut > 0 && Remaining < FadeOut)
        {
            Envelope = Math.Min(Envelope, Remaining / (double)FadeOut);
        }

        return Math.Max(0, Envelope);
    }

    private sealed class SampleTrackBlockSource : IAudioBlockSource
    {
        private readonly IReadOnlyList<PreparedClip> Clips;

        public SampleTrackBlockSource(RenderPlan Plan, CompiledTrack Track, IReadOnlyDictionary<string, ProjectAsset> Assets, WorkspaceFileSystem FileSystem)
        {
            var Prepared = new List<PreparedClip>();
            var Uses = new Dictionary<string, SampleAssetUse>(StringComparer.Ordinal);
            long RequiredLength = Plan.LengthSamples;
            try
            {
                foreach (var Clip in Track.AudioClips)
                {
                    if (!Assets.TryGetValue(Clip.AssetRef, out var Asset))
                    {
                        throw new InvalidDataException($"Audio clip '{Clip.Id}' references missing asset '{Clip.AssetRef}'.");
                    }

                    var AssetPath = FileSystem.ResolveExistingFile(Asset.Path);
                    var Hash = Uses.TryGetValue(Asset.Id, out var ExistingUse) ? ExistingUse.Sha256 : FileHash.GetSha256(AssetPath);
                    if (!string.IsNullOrWhiteSpace(Asset.Sha256) && !string.Equals(Asset.Sha256, Hash, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException($"Audio asset '{Asset.Id}' does not match its declared SHA-256 hash.");
                    }

                    Uses.TryAdd(Asset.Id, new SampleAssetUse(Asset.Id, Asset.Path, Hash));
                    FileSystem.RevalidateExistingFile(AssetPath);
                    var Source = new WavBlockSource(AssetPath);
                    if (Clip.SourceOffsetSamples >= Source.Length)
                    {
                        Source.Dispose();
                        throw new InvalidDataException($"Audio clip '{Clip.Id}' starts after the end of '{Asset.Id}'.");
                    }

                    var SourceDuration = Math.Min(Clip.DurationSamples ?? (Source.Length - Clip.SourceOffsetSamples), Source.Length - Clip.SourceOffsetSamples);
                    var Ratio = Plan.SampleRate / (double)Source.SampleRate;
                    var OutputDuration = Math.Max(1L, checked((long)Math.Round(SourceDuration * Ratio, MidpointRounding.ToEven)));
                    RequiredLength = Math.Max(RequiredLength, checked(Clip.StartSample + OutputDuration));
                    Prepared.Add(new PreparedClip(Clip, Source, SourceDuration, OutputDuration, Ratio));
                }
            }
            catch
            {
                foreach (var Item in Prepared)
                {
                    Item.Source.Dispose();
                }

                throw;
            }

            SampleRate = Plan.SampleRate;
            Length = RequiredLength;
            Clips = Prepared;
            this.Assets = Uses.Values.OrderBy(Item => Item.Id, StringComparer.Ordinal).ToArray();
        }

        public int SampleRate { get; }

        public long Length { get; }

        public IReadOnlyList<SampleAssetUse> Assets { get; }

        public int ReadBlock(long StartFrame, Span<float> Left, Span<float> Right)
        {
            SilentBlockSource.ValidateSpans(Left, Right);
            Left.Clear();
            Right.Clear();
            if (StartFrame < 0 || StartFrame >= Length)
            {
                return 0;
            }

            var Count = checked((int)Math.Min(Left.Length, Length - StartFrame));
            var BlockEnd = StartFrame + Count;
            foreach (var Item in Clips)
            {
                var ClipStart = Item.Clip.StartSample;
                var ClipEnd = ClipStart + Item.OutputDuration;
                var OverlapStart = Math.Max(StartFrame, ClipStart);
                var OverlapEnd = Math.Min(BlockEnd, ClipEnd);
                if (OverlapStart >= OverlapEnd)
                {
                    continue;
                }

                var FirstOutputIndex = OverlapStart - ClipStart;
                var LastOutputIndex = OverlapEnd - ClipStart - 1;
                var FirstSource = Item.Clip.SourceOffsetSamples + (FirstOutputIndex / Item.Ratio);
                var LastSource = Item.Clip.SourceOffsetSamples + (LastOutputIndex / Item.Ratio);
                var AbsoluteSourceStart = Item.Clip.SourceOffsetSamples;
                var AbsoluteSourceEnd = Item.Clip.SourceOffsetSamples + Item.SourceDuration;
                var SourceStart = Math.Max(AbsoluteSourceStart, (long)Math.Floor(FirstSource) - BandLimitedResampler.Radius + 1);
                var SourceEnd = Math.Min(AbsoluteSourceEnd, (long)Math.Floor(LastSource) + BandLimitedResampler.Radius + 1);
                var SourceCount = checked((int)Math.Max(1, SourceEnd - SourceStart));
                var SourceLeft = ArrayPool<float>.Shared.Rent(SourceCount);
                var SourceRight = ArrayPool<float>.Shared.Rent(SourceCount);
                try
                {
                    _ = Item.Source.ReadBlock(SourceStart, SourceLeft.AsSpan(0, SourceCount), SourceRight.AsSpan(0, SourceCount));
                    var Gain = Math.Pow(10, Item.Clip.GainDb / 20d);
                    var FadeInFrames = checked((long)Math.Round(Item.Clip.FadeInSamples * Item.Ratio, MidpointRounding.ToEven));
                    var FadeOutFrames = checked((long)Math.Round(Item.Clip.FadeOutSamples * Item.Ratio, MidpointRounding.ToEven));
                    for (var AbsoluteOutput = OverlapStart; AbsoluteOutput < OverlapEnd; AbsoluteOutput++)
                    {
                        var OutputIndex = AbsoluteOutput - ClipStart;
                        var SourcePosition = Item.Clip.SourceOffsetSamples + (OutputIndex / Item.Ratio);
                        (float Left, float Right) ReadFrame(long SourceIndex)
                        {
                            var Clamped = Math.Clamp(SourceIndex, AbsoluteSourceStart, AbsoluteSourceEnd - 1);
                            var Local = checked((int)(Clamped - SourceStart));
                            return Local >= 0 && Local < SourceCount ? (SourceLeft[Local], SourceRight[Local]) : (0, 0);
                        }

                        var Resampled = BandLimitedResampler.Interpolate(SourcePosition, 1 / Item.Ratio, ReadFrame);
                        var Envelope = GetFadeEnvelope(OutputIndex, Item.OutputDuration, FadeInFrames, FadeOutFrames);
                        var Destination = checked((int)(AbsoluteOutput - StartFrame));
                        Left[Destination] += (float)(Resampled.Left * Gain * Envelope);
                        Right[Destination] += (float)(Resampled.Right * Gain * Envelope);
                    }
                }
                finally
                {
                    ArrayPool<float>.Shared.Return(SourceLeft);
                    ArrayPool<float>.Shared.Return(SourceRight);
                }
            }

            return Count;
        }

        public void Dispose()
        {
            foreach (var Item in Clips)
            {
                Item.Source.Dispose();
            }
        }

        private sealed record PreparedClip(CompiledAudioClip Clip, WavBlockSource Source, long SourceDuration, long OutputDuration, double Ratio);
    }
}
