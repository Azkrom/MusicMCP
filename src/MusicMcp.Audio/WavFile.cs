using System.Buffers.Binary;
using System.Text;

namespace MusicMcp.Audio;

public static class WavFile
{
    private const ushort PcmFormat = 1;
    private const ushort FloatFormat = 3;

    public static void WriteFloat32(string Path, FloatStereoBuffer Buffer)
    {
        Buffer.Validate();
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!);
        using var Stream = new FileStream(Path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var Writer = new BinaryWriter(Stream, Encoding.ASCII, false);
        var DataSize = checked(Buffer.Length * 2 * sizeof(float));
        Writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        Writer.Write(checked(36 + DataSize));
        Writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        Writer.Write(Encoding.ASCII.GetBytes("fmt "));
        Writer.Write(16);
        Writer.Write(FloatFormat);
        Writer.Write((ushort)2);
        Writer.Write(Buffer.SampleRate);
        Writer.Write(checked(Buffer.SampleRate * 2 * sizeof(float)));
        Writer.Write((ushort)(2 * sizeof(float)));
        Writer.Write((ushort)32);
        Writer.Write(Encoding.ASCII.GetBytes("data"));
        Writer.Write(DataSize);
        for (var Index = 0; Index < Buffer.Length; Index++)
        {
            Writer.Write(Buffer.Left[Index]);
            Writer.Write(Buffer.Right[Index]);
        }
    }

    public static void WritePcm(string Path, FloatStereoBuffer Buffer, int BitDepth, int Seed)
    {
        if (BitDepth is not (16 or 24))
        {
            throw new ArgumentOutOfRangeException(nameof(BitDepth), "PCM output supports 16-bit or 24-bit depth.");
        }

        Buffer.Validate();
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!);
        using var Stream = new FileStream(Path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var Writer = new BinaryWriter(Stream, Encoding.ASCII, false);
        var BytesPerSample = BitDepth / 8;
        var DataSize = checked(Buffer.Length * 2 * BytesPerSample);
        Writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        Writer.Write(checked(36 + DataSize));
        Writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        Writer.Write(Encoding.ASCII.GetBytes("fmt "));
        Writer.Write(16);
        Writer.Write(PcmFormat);
        Writer.Write((ushort)2);
        Writer.Write(Buffer.SampleRate);
        Writer.Write(checked(Buffer.SampleRate * 2 * BytesPerSample));
        Writer.Write((ushort)(2 * BytesPerSample));
        Writer.Write((ushort)BitDepth);
        Writer.Write(Encoding.ASCII.GetBytes("data"));
        Writer.Write(DataSize);
        var Dither = new DeterministicDither(unchecked((uint)Seed));
        var Scale = BitDepth == 16 ? 32_767d : 8_388_607d;
        for (var Index = 0; Index < Buffer.Length; Index++)
        {
            WriteIntegerSample(Writer, Buffer.Left[Index], BitDepth, Scale, Dither.GetTpdf());
            WriteIntegerSample(Writer, Buffer.Right[Index], BitDepth, Scale, Dither.GetTpdf());
        }
    }

    public static FloatStereoBuffer Read(string Path)
    {
        using var Stream = File.OpenRead(Path);
        using var Reader = new BinaryReader(Stream, Encoding.ASCII, false);
        if (ReadId(Reader) != "RIFF")
        {
            throw new InvalidDataException("Only RIFF WAV files are supported in phase one.");
        }

        _ = Reader.ReadUInt32();
        if (ReadId(Reader) != "WAVE")
        {
            throw new InvalidDataException("The file is not a WAVE file.");
        }

        ushort Format = 0;
        ushort Channels = 0;
        ushort BitsPerSample = 0;
        int SampleRate = 0;
        byte[]? AudioData = null;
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
                AudioData = Reader.ReadBytes(checked((int)ChunkSize));
            }

            Stream.Position = ChunkStart + ChunkSize + (ChunkSize & 1);
        }

        if (AudioData is null || Channels is < 1 or > 2 || SampleRate <= 0)
        {
            throw new InvalidDataException("The WAV file has no supported audio data.");
        }

        var BytesPerSample = BitsPerSample / 8;
        if (BytesPerSample == 0 || AudioData.Length % (BytesPerSample * Channels) != 0)
        {
            throw new InvalidDataException("The WAV data chunk has an invalid size.");
        }

        var FrameCount = AudioData.Length / (BytesPerSample * Channels);
        var Left = new float[FrameCount];
        var Right = new float[FrameCount];
        for (var Frame = 0; Frame < FrameCount; Frame++)
        {
            var Offset = Frame * BytesPerSample * Channels;
            Left[Frame] = ReadSample(AudioData.AsSpan(Offset, BytesPerSample), Format, BitsPerSample);
            Right[Frame] = Channels == 1
                ? Left[Frame]
                : ReadSample(AudioData.AsSpan(Offset + BytesPerSample, BytesPerSample), Format, BitsPerSample);
        }

        return new FloatStereoBuffer(SampleRate, Left, Right);
    }

    private static float ReadSample(ReadOnlySpan<byte> Bytes, ushort Format, ushort BitsPerSample)
    {
        if (Format == FloatFormat && BitsPerSample == 32)
        {
            return BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(Bytes));
        }

        if (Format != PcmFormat)
        {
            throw new InvalidDataException($"Unsupported WAV format {Format}/{BitsPerSample}-bit.");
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

    private static void WriteIntegerSample(BinaryWriter Writer, float Sample, int BitDepth, double Scale, double Dither)
    {
        var Quantized = checked((int)Math.Round(Math.Clamp(Sample, -1f, 1f) * Scale + Dither, MidpointRounding.ToEven));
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

    private sealed class DeterministicDither
    {
        private uint State;

        public DeterministicDither(uint Seed)
        {
            State = Seed == 0 ? 0x6d2b79f5u : Seed;
        }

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
