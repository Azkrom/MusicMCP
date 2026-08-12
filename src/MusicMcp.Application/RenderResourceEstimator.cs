using MusicMcp.Compiler;

namespace MusicMcp.Application;

public sealed record RenderResourceEstimate(
    long Frames,
    long EstimatedPeakMemoryBytes,
    long EstimatedArtifactBytes,
    int TrackCount,
    int BusStemCount,
    double DurationSeconds);

public sealed class RenderResourceEstimator
{
    public RenderResourceEstimate Estimate(RenderPlan Plan, int BitDepth, int BlockSize = 512)
    {
        var Frames = checked(Plan.LengthSamples + Plan.MaximumTailSamples);
        var BusStemCount = Plan.Buses.Count(Item => Item.Id != "Bus.Master");
        var BlockBytes = checked((long)BlockSize * 2 * sizeof(float));
        var EffectCount = Plan.Tracks.Sum(Item => Item.Mixer.Inserts.Count) + Plan.Buses.Sum(Item => Item.Mixer.Inserts.Count);
        var ConservativeEffectStateBytes = checked((long)EffectCount * Plan.SampleRate * 2 * sizeof(float) * 4);
        var EstimatedPeakMemory = checked((8L * 1024 * 1024) + (BlockBytes * (Plan.Buses.Count + 8L)) + ConservativeEffectStateBytes);
        var DeliveryBytesPerFrame = BitDepth == 32 ? 8 : checked(2 * (BitDepth / 8));
        var OutputCount = 1L + Plan.Tracks.Count + BusStemCount;
        var EstimatedArtifacts = checked(Frames * DeliveryBytesPerFrame * OutputCount);
        return new RenderResourceEstimate(
            Frames,
            EstimatedPeakMemory,
            EstimatedArtifacts,
            Plan.Tracks.Count,
            BusStemCount,
            Frames / (double)Plan.SampleRate);
    }
}
