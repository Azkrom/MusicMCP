using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using MusicMcp.Compiler;

namespace MusicMcp.Midi;

public sealed class MidiExporter
{
    public void WriteSong(RenderPlan Plan, string OutputPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(OutputPath))!);
        var Chunks = new List<MidiChunk> { GetConductorTrack(Plan) };
        var Channel = 0;
        foreach (var Track in Plan.Tracks.Where(Item => Item.Binding is not null))
        {
            var TrackChannel = string.Equals(Track.Kind, "Drums", StringComparison.Ordinal) ? 9 : GetNextMelodicChannel(ref Channel);
            Chunks.Add(GetInstrumentTrack(Track, TrackChannel));
        }

        var File = new MidiFile(Chunks)
        {
            TimeDivision = new TicksPerQuarterNoteTimeDivision(checked((short)Plan.PulsesPerQuarter)),
        };
        File.Write(OutputPath, true, MidiFileFormat.MultiTrack);
    }

    public void WriteTrack(RenderPlan Plan, string TrackId, string OutputPath)
    {
        var Track = Plan.Tracks.FirstOrDefault(Item => Item.Id == TrackId)
            ?? throw new ArgumentException($"Track '{TrackId}' does not exist in the render plan.", nameof(TrackId));
        var Channel = string.Equals(Track.Kind, "Drums", StringComparison.Ordinal) ? 9 : 0;
        var File = new MidiFile(GetConductorTrack(Plan), GetInstrumentTrack(Track, Channel))
        {
            TimeDivision = new TicksPerQuarterNoteTimeDivision(checked((short)Plan.PulsesPerQuarter)),
        };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(OutputPath))!);
        File.Write(OutputPath, true, MidiFileFormat.MultiTrack);
    }

    private static TrackChunk GetConductorTrack(RenderPlan Plan)
    {
        var Events = new List<TimedEvent>
        {
            new(0, 0, "Conductor", new SequenceTrackNameEvent("Conductor")),
        };
        foreach (var Tempo in Plan.TempoMap)
        {
            var Microseconds = checked((long)Math.Round(60_000_000d / Tempo.Bpm, MidpointRounding.ToEven));
            Events.Add(new TimedEvent(Tempo.Tick, 1, $"Tempo:{Tempo.Tick}", new SetTempoEvent(Microseconds)));
        }

        foreach (var Meter in Plan.MeterMap)
        {
            Events.Add(new TimedEvent(Meter.Tick, 2, $"Meter:{Meter.Tick}", new TimeSignatureEvent(checked((byte)Meter.Numerator), checked((byte)Meter.Denominator))));
        }

        return BuildTrack(Events);
    }

    private static TrackChunk GetInstrumentTrack(CompiledTrack Track, int ChannelNumber)
    {
        var Binding = Track.Binding ?? throw new InvalidOperationException($"Track '{Track.Id}' has no MIDI render binding.");
        var Channel = (FourBitNumber)(byte)ChannelNumber;
        var Events = new List<TimedEvent>
        {
            new(0, 0, "Name", new SequenceTrackNameEvent(Track.Name)),
            new(0, 1, "BankMsb", new ControlChangeEvent((SevenBitNumber)(byte)0, (SevenBitNumber)(byte)((Binding.Bank >> 7) & 0x7f)) { Channel = Channel }),
            new(0, 2, "BankLsb", new ControlChangeEvent((SevenBitNumber)(byte)32, (SevenBitNumber)(byte)(Binding.Bank & 0x7f)) { Channel = Channel }),
            new(0, 3, "Program", new ProgramChangeEvent((SevenBitNumber)(byte)Binding.Program) { Channel = Channel }),
        };

        foreach (var Note in Track.Notes)
        {
            var NoteNumber = (SevenBitNumber)(byte)Note.MidiNote;
            Events.Add(new TimedEvent(
                Note.StartTick + Note.DurationTicks,
                10,
                $"{Note.Id}:Off",
                new NoteOffEvent(NoteNumber, (SevenBitNumber)(byte)0) { Channel = Channel }));
            Events.Add(new TimedEvent(
                Note.StartTick,
                20,
                $"{Note.Id}:On",
                new NoteOnEvent(NoteNumber, (SevenBitNumber)(byte)Note.Velocity) { Channel = Channel }));
        }

        return BuildTrack(Events);
    }

    private static TrackChunk BuildTrack(IEnumerable<TimedEvent> TimedEvents)
    {
        long PreviousTick = 0;
        var Events = new List<MidiEvent>();
        foreach (var Item in TimedEvents.OrderBy(Item => Item.Tick).ThenBy(Item => Item.Priority).ThenBy(Item => Item.StableId, StringComparer.Ordinal))
        {
            Item.Event.DeltaTime = Item.Tick - PreviousTick;
            PreviousTick = Item.Tick;
            Events.Add(Item.Event);
        }

        return new TrackChunk(Events);
    }

    private static int GetNextMelodicChannel(ref int Channel)
    {
        if (Channel == 9)
        {
            Channel++;
        }

        if (Channel > 15)
        {
            throw new InvalidOperationException("Phase one supports at most fifteen simultaneous melodic MIDI channels.");
        }

        return Channel++;
    }

    private sealed record TimedEvent(long Tick, int Priority, string StableId, MidiEvent Event);
}
