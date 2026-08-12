using System.Text;

namespace MusicMcp.Audio;

public sealed class StreamingWavWriter : IDisposable
{
    private const ushort PcmFormat = 1;
    private const ushort FloatFormat = 3;
    private readonly FileStream Stream;
    private readonly BinaryWriter Writer;
    private readonly int BitDepth;
    private readonly int BytesPerSample;
    private readonly DeterministicDither Dither;
    private long FramesWritten;
    private bool IsDisposed;

    public StreamingWavWriter(string Path, int SampleRate, int BitDepth, int Seed)
    {
        if (BitDepth is not (16 or 24 or 32))
        {
            throw new ArgumentOutOfRangeException(nameof(BitDepth));
        }

        this.BitDepth = BitDepth;
        BytesPerSample = BitDepth / 8;
        Dither = new DeterministicDither(unchecked((uint)Seed));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!);
        Stream = new FileStream(Path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan);
        Writer = new BinaryWriter(Stream, Encoding.ASCII, true);
        WriteHeader(SampleRate);
    }

    public void Write(ReadOnlySpan<float> Left, ReadOnlySpan<float> Right)
    {
        if (Left.Length != Right.Length)
        {
            throw new ArgumentException("Stereo blocks must have equal lengths.");
        }

        for (var Index = 0; Index < Left.Length; Index++)
        {
            if (BitDepth == 32)
            {
                Writer.Write(Left[Index]);
                Writer.Write(Right[Index]);
            }
            else
            {
                WriteIntegerSample(Left[Index]);
                WriteIntegerSample(Right[Index]);
            }
        }

        FramesWritten += Left.Length;
    }

    public void Dispose()
    {
        if (IsDisposed)
        {
            return;
        }

        var DataSize = checked(FramesWritten * 2 * BytesPerSample);
        if (DataSize > uint.MaxValue - 36)
        {
            throw new InvalidOperationException("RIFF WAV output exceeds the 4 GiB format limit.");
        }

        Writer.Flush();
        Stream.Position = 4;
        Writer.Write(checked((uint)(36 + DataSize)));
        Stream.Position = 40;
        Writer.Write(checked((uint)DataSize));
        Writer.Dispose();
        Stream.Dispose();
        IsDisposed = true;
    }

    private void WriteHeader(int SampleRate)
    {
        Writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        Writer.Write(0u);
        Writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        Writer.Write(Encoding.ASCII.GetBytes("fmt "));
        Writer.Write(16);
        Writer.Write(BitDepth == 32 ? FloatFormat : PcmFormat);
        Writer.Write((ushort)2);
        Writer.Write(SampleRate);
        Writer.Write(checked(SampleRate * 2 * BytesPerSample));
        Writer.Write((ushort)(2 * BytesPerSample));
        Writer.Write((ushort)BitDepth);
        Writer.Write(Encoding.ASCII.GetBytes("data"));
        Writer.Write(0u);
    }

    private void WriteIntegerSample(float Sample)
    {
        var Scale = BitDepth == 16 ? 32_767d : 8_388_607d;
        var Quantized = checked((int)Math.Round(Math.Clamp(Sample, -1f, 1f) * Scale + Dither.GetTpdf(), MidpointRounding.ToEven));
        if (BitDepth == 16)
        {
            Writer.Write((short)Math.Clamp(Quantized, short.MinValue, short.MaxValue));
            return;
        }

        Quantized = Math.Clamp(Quantized, -8_388_608, 8_388_607);
        Writer.Write((byte)(Quantized & 0xff));
        Writer.Write((byte)((Quantized >> 8) & 0xff));
        Writer.Write((byte)((Quantized >> 16) & 0xff));
    }

    private sealed class DeterministicDither(uint Seed)
    {
        private uint State = Seed == 0 ? 0x6d2b79f5u : Seed;

        public double GetTpdf() => (GetUnit() - GetUnit()) * 0.5;

        private double GetUnit()
        {
            State ^= State << 13;
            State ^= State >> 17;
            State ^= State << 5;
            return State / (double)uint.MaxValue;
        }
    }
}
