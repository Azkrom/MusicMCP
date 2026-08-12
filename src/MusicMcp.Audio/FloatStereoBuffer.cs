namespace MusicMcp.Audio;

public sealed record FloatStereoBuffer(int SampleRate, float[] Left, float[] Right)
{
    public int Length => Left.Length;

    public void Validate()
    {
        if (SampleRate <= 0 || Left.Length != Right.Length)
        {
            throw new InvalidDataException("Stereo buffers require a positive sample rate and equal channel lengths.");
        }
    }
}

public sealed record TrackAudio(string TrackId, FloatStereoBuffer Buffer, MusicMcp.Compiler.CompiledMixerChannel Mixer)
{
    public TrackAudio(string TrackId, FloatStereoBuffer Buffer, double VolumeDb, double Pan)
        : this(TrackId, Buffer, new MusicMcp.Compiler.CompiledMixerChannel(VolumeDb, Pan, [], [], "Bus.Master"))
    {
    }
}

public sealed record MixResult(
    FloatStereoBuffer Master,
    IReadOnlyDictionary<string, FloatStereoBuffer> Stems,
    IReadOnlyDictionary<string, FloatStereoBuffer> Buses,
    float Peak);
