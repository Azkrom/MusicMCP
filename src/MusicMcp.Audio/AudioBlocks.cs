using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace MusicMcp.Audio;

public interface IAudioBlockSource : IDisposable
{
    int SampleRate { get; }

    long Length { get; }

    int ReadBlock(long StartFrame, Span<float> Left, Span<float> Right);
}

public sealed class SilentBlockSource(int SampleRate, long Length) : IAudioBlockSource
{
    public int SampleRate { get; } = SampleRate;

    public long Length { get; } = Length;

    public int ReadBlock(long StartFrame, Span<float> Left, Span<float> Right)
    {
        ValidateSpans(Left, Right);
        Left.Clear();
        Right.Clear();
        return checked((int)Math.Min(Left.Length, Math.Max(0, Length - StartFrame)));
    }

    public void Dispose()
    {
    }

    public static void ValidateSpans(Span<float> Left, Span<float> Right)
    {
        if (Left.Length != Right.Length)
        {
            throw new ArgumentException("Audio block channel spans must have equal lengths.");
        }
    }
}

public sealed class BufferBlockSource(FloatStereoBuffer Buffer) : IAudioBlockSource
{
    public int SampleRate => Buffer.SampleRate;

    public long Length => Buffer.Length;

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
        Buffer.Left.AsSpan(checked((int)StartFrame), Count).CopyTo(Left);
        Buffer.Right.AsSpan(checked((int)StartFrame), Count).CopyTo(Right);
        return Count;
    }

    public void Dispose()
    {
    }
}

public sealed class SummingBlockSource(IReadOnlyList<IAudioBlockSource> Sources) : IAudioBlockSource
{
    public int SampleRate { get; } = GetSampleRate(Sources);

    public long Length { get; } = Sources.Max(Item => Item.Length);

    public int ReadBlock(long StartFrame, Span<float> Left, Span<float> Right)
    {
        SilentBlockSource.ValidateSpans(Left, Right);
        Left.Clear();
        Right.Clear();
        var TemporaryLeft = ArrayPool<float>.Shared.Rent(Left.Length);
        var TemporaryRight = ArrayPool<float>.Shared.Rent(Right.Length);
        try
        {
            var MaximumRead = 0;
            foreach (var Source in Sources)
            {
                var Read = Source.ReadBlock(StartFrame, TemporaryLeft.AsSpan(0, Left.Length), TemporaryRight.AsSpan(0, Right.Length));
                MaximumRead = Math.Max(MaximumRead, Read);
                for (var Index = 0; Index < Left.Length; Index++)
                {
                    Left[Index] += TemporaryLeft[Index];
                    Right[Index] += TemporaryRight[Index];
                }
            }

            return MaximumRead;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(TemporaryLeft);
            ArrayPool<float>.Shared.Return(TemporaryRight);
        }
    }

    public void Dispose()
    {
        foreach (var Source in Sources)
        {
            Source.Dispose();
        }
    }

    private static int GetSampleRate(IReadOnlyList<IAudioBlockSource> Sources)
    {
        if (Sources.Count == 0)
        {
            throw new ArgumentException("At least one source is required.", nameof(Sources));
        }

        var SampleRate = Sources[0].SampleRate;
        if (Sources.Any(Item => Item.SampleRate != SampleRate))
        {
            throw new InvalidDataException("All summed audio sources must share a sample rate.");
        }

        return SampleRate;
    }
}

public sealed class RangeBlockSource(IAudioBlockSource Source, long SourceStart, long RangeLength) : IAudioBlockSource
{
    public int SampleRate => Source.SampleRate;

    public long Length => RangeLength;

    public int ReadBlock(long StartFrame, Span<float> Left, Span<float> Right)
    {
        if (StartFrame < 0 || StartFrame >= Length)
        {
            Left.Clear();
            Right.Clear();
            return 0;
        }

        var Requested = checked((int)Math.Min(Left.Length, Length - StartFrame));
        var Read = Source.ReadBlock(SourceStart + StartFrame, Left[..Requested], Right[..Requested]);
        Left[Requested..].Clear();
        Right[Requested..].Clear();
        return Read;
    }

    public void Dispose() => Source.Dispose();
}

public sealed class WavBlockSource : IAudioBlockSource
{
    private const ushort PcmFormat = 1;
    private const ushort FloatFormat = 3;
    private readonly FileStream Stream;
    private readonly long DataOffset;
    private readonly int BytesPerFrame;
    private readonly ushort Format;

    public WavBlockSource(string Path)
    {
        Stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.RandomAccess);
        using var Reader = new BinaryReader(Stream, Encoding.ASCII, true);
        if (ReadId(Reader) != "RIFF")
        {
            throw new InvalidDataException("Only RIFF WAV files are supported.");
        }

        _ = Reader.ReadUInt32();
        if (ReadId(Reader) != "WAVE")
        {
            throw new InvalidDataException("The file is not a WAVE file.");
        }

        uint DataSize = 0;
        while (Stream.Position + 8 <= Stream.Length)
        {
            var ChunkId = ReadId(Reader);
            var ChunkSize = Reader.ReadUInt32();
            var ChunkStart = Stream.Position;
            if (ChunkId == "fmt ")
            {
                Format = Reader.ReadUInt16();
                Channels = Reader.ReadUInt16();
                SampleRate = Reader.ReadInt32();
                _ = Reader.ReadUInt32();
                _ = Reader.ReadUInt16();
                BitsPerSample = Reader.ReadUInt16();
            }
            else if (ChunkId == "data")
            {
                DataOffset = ChunkStart;
                DataSize = ChunkSize;
            }

            Stream.Position = checked(ChunkStart + ChunkSize + (ChunkSize & 1));
        }

        if (DataOffset == 0 || Channels is < 1 or > 2 || SampleRate <= 0)
        {
            throw new InvalidDataException("The WAV file has no supported audio data.");
        }

        var BytesPerSample = BitsPerSample / 8;
        if (BytesPerSample == 0 || DataSize % (BytesPerSample * Channels) != 0 ||
            !((Format == FloatFormat && BitsPerSample == 32) || (Format == PcmFormat && BitsPerSample is 16 or 24 or 32)))
        {
            throw new InvalidDataException($"Unsupported WAV format {Format}/{BitsPerSample}-bit with {Channels} channels.");
        }

        BytesPerFrame = BytesPerSample * Channels;
        Length = DataSize / BytesPerFrame;
    }

    public int SampleRate { get; }

    public ushort Channels { get; }

    public ushort BitsPerSample { get; }

    public string SampleFormat => Format == FloatFormat ? "Float" : "Pcm";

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

        var FrameCount = checked((int)Math.Min(Left.Length, Length - StartFrame));
        var ByteCount = checked(FrameCount * BytesPerFrame);
        var Bytes = ArrayPool<byte>.Shared.Rent(ByteCount);
        try
        {
            Stream.Position = checked(DataOffset + (StartFrame * BytesPerFrame));
            Stream.ReadExactly(Bytes.AsSpan(0, ByteCount));
            var BytesPerSample = BitsPerSample / 8;
            for (var Frame = 0; Frame < FrameCount; Frame++)
            {
                var Offset = Frame * BytesPerFrame;
                Left[Frame] = ReadSample(Bytes.AsSpan(Offset, BytesPerSample));
                Right[Frame] = Channels == 1 ? Left[Frame] : ReadSample(Bytes.AsSpan(Offset + BytesPerSample, BytesPerSample));
            }

            return FrameCount;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(Bytes);
        }
    }

    public void Dispose() => Stream.Dispose();

    private float ReadSample(ReadOnlySpan<byte> Bytes)
    {
        if (Format == FloatFormat)
        {
            return BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(Bytes));
        }

        return BitsPerSample switch
        {
            16 => BinaryPrimitives.ReadInt16LittleEndian(Bytes) / 32768f,
            24 => ReadInt24(Bytes) / 8_388_608f,
            32 => BinaryPrimitives.ReadInt32LittleEndian(Bytes) / 2_147_483_648f,
            _ => throw new InvalidDataException($"Unsupported PCM bit depth {BitsPerSample}.")
        };
    }

    private static int ReadInt24(ReadOnlySpan<byte> Bytes)
    {
        var Value = Bytes[0] | (Bytes[1] << 8) | (Bytes[2] << 16);
        return (Value & 0x800000) == 0 ? Value : Value | unchecked((int)0xff000000);
    }

    private static string ReadId(BinaryReader Reader) => Encoding.ASCII.GetString(Reader.ReadBytes(4));
}
