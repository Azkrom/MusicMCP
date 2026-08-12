using System.Buffers.Binary;

namespace MusicMcp.PluginProtocol;

[Flags]
public enum PluginEventFlags : ushort
{
    None = 0,
    Live = 1,
    DontRecord = 2,
}

public enum PluginEventType : ushort
{
    NoteOff = 1,
    NoteChoke = 2,
    ParameterValue = 10,
    ParameterModulation = 11,
    NoteOn = 20,
    NoteExpression = 21,
    Midi = 30,
}

public sealed record PluginEvent(
    ulong Frame,
    uint Sequence,
    PluginEventType Type,
    PluginEventFlags Flags,
    byte[] Payload);

public sealed record PluginEventStream(
    uint SampleRate,
    IReadOnlyList<PluginEvent> Events);

public sealed record PluginNotePayload(int NoteId, short PortIndex, short Channel, short Key, double Velocity);

public sealed record PluginMidiPayload(byte Status, byte Data1, byte Data2);

public sealed record PluginParameterPayload(uint ParameterId, double Value);

public static class PluginEventPayloadCodec
{
    public const int NotePayloadBytes = 20;
    public const int MidiPayloadBytes = 3;
    public const int ParameterPayloadBytes = 12;

    public static byte[] WriteNote(PluginNotePayload Note)
    {
        if (Note.PortIndex < 0 || Note.Channel is < 0 or > 15 || Note.Key is < 0 or > 127 || !double.IsFinite(Note.Velocity) || Note.Velocity is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(Note), "Plugin note payload contains an invalid port, channel, key, or velocity.");
        }

        var Payload = new byte[NotePayloadBytes];
        BinaryPrimitives.WriteInt32LittleEndian(Payload, Note.NoteId);
        BinaryPrimitives.WriteInt16LittleEndian(Payload.AsSpan(4), Note.PortIndex);
        BinaryPrimitives.WriteInt16LittleEndian(Payload.AsSpan(6), Note.Channel);
        BinaryPrimitives.WriteInt16LittleEndian(Payload.AsSpan(8), Note.Key);
        BinaryPrimitives.WriteInt16LittleEndian(Payload.AsSpan(10), 0);
        BinaryPrimitives.WriteInt64LittleEndian(Payload.AsSpan(12), BitConverter.DoubleToInt64Bits(Note.Velocity));
        return Payload;
    }

    public static PluginNotePayload ReadNote(ReadOnlySpan<byte> Payload)
    {
        if (Payload.Length != NotePayloadBytes) throw new InvalidDataException($"Plugin note payload must be {NotePayloadBytes} bytes.");
        var Result = new PluginNotePayload(
            BinaryPrimitives.ReadInt32LittleEndian(Payload),
            BinaryPrimitives.ReadInt16LittleEndian(Payload[4..]),
            BinaryPrimitives.ReadInt16LittleEndian(Payload[6..]),
            BinaryPrimitives.ReadInt16LittleEndian(Payload[8..]),
            BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(Payload[12..])));
        if (Result.PortIndex < 0 || Result.Channel is < 0 or > 15 || Result.Key is < 0 or > 127 || !double.IsFinite(Result.Velocity) || Result.Velocity is < 0 or > 1)
        {
            throw new InvalidDataException("Plugin note payload contains an invalid port, channel, key, or velocity.");
        }

        return Result;
    }

    public static byte[] WriteMidi(PluginMidiPayload Midi)
    {
        if (Midi.Status < 0x80 || Midi.Status >= 0xF0 || Midi.Data1 > 0x7F || Midi.Data2 > 0x7F)
        {
            throw new ArgumentOutOfRangeException(nameof(Midi), "Plugin MIDI payload must be a three-byte channel message with seven-bit data bytes.");
        }

        return [Midi.Status, Midi.Data1, Midi.Data2];
    }

    public static PluginMidiPayload ReadMidi(ReadOnlySpan<byte> Payload)
    {
        if (Payload.Length != MidiPayloadBytes) throw new InvalidDataException($"Plugin MIDI payload must be {MidiPayloadBytes} bytes.");
        var Result = new PluginMidiPayload(Payload[0], Payload[1], Payload[2]);
        if (Result.Status < 0x80 || Result.Status >= 0xF0 || Result.Data1 > 0x7F || Result.Data2 > 0x7F)
        {
            throw new InvalidDataException("Plugin MIDI payload contains an invalid channel message.");
        }

        return Result;
    }

    public static byte[] WriteParameter(PluginParameterPayload Parameter)
    {
        if (!double.IsFinite(Parameter.Value)) throw new ArgumentOutOfRangeException(nameof(Parameter), "Plugin parameter value must be finite.");
        var Payload = new byte[ParameterPayloadBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(Payload, Parameter.ParameterId);
        BinaryPrimitives.WriteInt64LittleEndian(Payload.AsSpan(4), BitConverter.DoubleToInt64Bits(Parameter.Value));
        return Payload;
    }

    public static PluginParameterPayload ReadParameter(ReadOnlySpan<byte> Payload)
    {
        if (Payload.Length != ParameterPayloadBytes) throw new InvalidDataException($"Plugin parameter payload must be {ParameterPayloadBytes} bytes.");
        var Result = new PluginParameterPayload(
            BinaryPrimitives.ReadUInt32LittleEndian(Payload),
            BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(Payload[4..])));
        if (!double.IsFinite(Result.Value)) throw new InvalidDataException("Plugin parameter value must be finite.");
        return Result;
    }
}

public static class PluginEventCodec
{
    private static readonly byte[] Magic = "MMPEVT1\0"u8.ToArray();
    private const int StreamHeaderBytes = 24;
    private const int EventHeaderBytes = 20;
    private const int MaximumEvents = 1_000_000;
    private const int MaximumPayloadBytes = 1024 * 1024;

    public static void Write(Stream Output, PluginEventStream EventStream)
    {
        ArgumentNullException.ThrowIfNull(Output);
        if (!Output.CanWrite) throw new ArgumentException("Output stream is not writable.", nameof(Output));
        if (EventStream.SampleRate is < 8_000 or > 384_000) throw new InvalidDataException("Plugin event sample rate must be 8000..384000.");
        if (EventStream.Events.Count > MaximumEvents) throw new InvalidDataException($"Plugin event stream exceeds {MaximumEvents} events.");

        var Events = EventStream.Events
            .OrderBy(Item => Item.Frame)
            .ThenBy(Item => GetPrecedence(Item.Type))
            .ThenBy(Item => Item.Sequence)
            .ToArray();
        ValidateEvents(Events);

        Span<byte> Header = stackalloc byte[StreamHeaderBytes];
        Magic.CopyTo(Header);
        BinaryPrimitives.WriteUInt16LittleEndian(Header[8..], PluginProtocolVersion.Current);
        BinaryPrimitives.WriteUInt16LittleEndian(Header[10..], StreamHeaderBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(Header[12..], EventStream.SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(Header[16..], (uint)Events.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(Header[20..], 0);
        Output.Write(Header);

        Span<byte> EventHeader = stackalloc byte[EventHeaderBytes];
        foreach (var Event in Events)
        {
            EventHeader.Clear();
            BinaryPrimitives.WriteUInt64LittleEndian(EventHeader, Event.Frame);
            BinaryPrimitives.WriteUInt32LittleEndian(EventHeader[8..], Event.Sequence);
            BinaryPrimitives.WriteUInt16LittleEndian(EventHeader[12..], (ushort)Event.Type);
            BinaryPrimitives.WriteUInt16LittleEndian(EventHeader[14..], (ushort)Event.Flags);
            BinaryPrimitives.WriteUInt32LittleEndian(EventHeader[16..], (uint)Event.Payload.Length);
            Output.Write(EventHeader);
            Output.Write(Event.Payload);
        }
    }

    public static PluginEventStream Read(Stream Input)
    {
        ArgumentNullException.ThrowIfNull(Input);
        if (!Input.CanRead) throw new ArgumentException("Input stream is not readable.", nameof(Input));
        Span<byte> Header = stackalloc byte[StreamHeaderBytes];
        Input.ReadExactly(Header);
        if (!Header[..8].SequenceEqual(Magic)) throw new InvalidDataException("Plugin event stream magic is invalid.");
        var Version = BinaryPrimitives.ReadUInt16LittleEndian(Header[8..]);
        if (Version != PluginProtocolVersion.Current) throw new InvalidDataException($"Plugin event protocol {Version} is unsupported.");
        if (BinaryPrimitives.ReadUInt16LittleEndian(Header[10..]) != StreamHeaderBytes) throw new InvalidDataException("Plugin event stream header size is invalid.");
        var SampleRate = BinaryPrimitives.ReadUInt32LittleEndian(Header[12..]);
        if (SampleRate is < 8_000 or > 384_000) throw new InvalidDataException("Plugin event sample rate is invalid.");
        var EventCount = BinaryPrimitives.ReadUInt32LittleEndian(Header[16..]);
        if (EventCount > MaximumEvents) throw new InvalidDataException($"Plugin event stream exceeds {MaximumEvents} events.");
        if (BinaryPrimitives.ReadUInt32LittleEndian(Header[20..]) != 0) throw new InvalidDataException("Plugin event stream reserved header field is nonzero.");

        var Events = new List<PluginEvent>((int)EventCount);
        Span<byte> EventHeader = stackalloc byte[EventHeaderBytes];
        for (var Index = 0; Index < EventCount; Index++)
        {
            Input.ReadExactly(EventHeader);
            var Size = BinaryPrimitives.ReadUInt32LittleEndian(EventHeader[16..]);
            if (Size > MaximumPayloadBytes) throw new InvalidDataException($"Plugin event payload exceeds {MaximumPayloadBytes} bytes.");
            var Payload = new byte[Size];
            Input.ReadExactly(Payload);
            Events.Add(new PluginEvent(
                BinaryPrimitives.ReadUInt64LittleEndian(EventHeader),
                BinaryPrimitives.ReadUInt32LittleEndian(EventHeader[8..]),
                (PluginEventType)BinaryPrimitives.ReadUInt16LittleEndian(EventHeader[12..]),
                (PluginEventFlags)BinaryPrimitives.ReadUInt16LittleEndian(EventHeader[14..]),
                Payload));
        }

        if (Input.ReadByte() != -1) throw new InvalidDataException("Plugin event stream has trailing bytes.");
        ValidateCanonicalOrder(Events);
        return new PluginEventStream(SampleRate, Events);
    }

    private static void ValidateEvents(IReadOnlyList<PluginEvent> Events)
    {
        var Sequences = new HashSet<uint>();
        foreach (var Event in Events)
        {
            if (!Enum.IsDefined(Event.Type)) throw new InvalidDataException($"Unknown plugin event type {(ushort)Event.Type}.");
            if (Event.Payload.Length > MaximumPayloadBytes) throw new InvalidDataException($"Plugin event payload exceeds {MaximumPayloadBytes} bytes.");
            if (!Sequences.Add(Event.Sequence)) throw new InvalidDataException($"Plugin event sequence {Event.Sequence} is duplicated.");
        }
    }

    private static void ValidateCanonicalOrder(IReadOnlyList<PluginEvent> Events)
    {
        ValidateEvents(Events);
        for (var Index = 1; Index < Events.Count; Index++)
        {
            var Previous = Events[Index - 1];
            var Current = Events[Index];
            if (Current.Frame < Previous.Frame ||
                Current.Frame == Previous.Frame && GetPrecedence(Current.Type) < GetPrecedence(Previous.Type) ||
                Current.Frame == Previous.Frame && GetPrecedence(Current.Type) == GetPrecedence(Previous.Type) && Current.Sequence < Previous.Sequence)
            {
                throw new InvalidDataException("Plugin events are not in canonical frame/type/sequence order.");
            }
        }
    }

    private static int GetPrecedence(PluginEventType Type) => Type switch
    {
        PluginEventType.NoteOff or PluginEventType.NoteChoke => 0,
        PluginEventType.ParameterValue or PluginEventType.ParameterModulation => 1,
        PluginEventType.NoteOn or PluginEventType.NoteExpression => 2,
        _ => 3,
    };
}
