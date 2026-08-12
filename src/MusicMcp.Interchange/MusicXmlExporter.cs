using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using MusicMcp.Compiler;
using MusicMcp.Domain;

namespace MusicMcp.Interchange;

public sealed class MusicXmlExporter
{
    public InterchangeArtifact Export(ProjectDocument Project, RenderPlan Plan, string OutputPath)
    {
        if (!Path.GetExtension(OutputPath).Equals(".musicxml", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("MusicXML output must use the .musicxml extension.", nameof(OutputPath));
        }

        var Tracks = Plan.Tracks.Where(Item => Item.Binding is not null).ToArray();
        if (Tracks.Length == 0)
        {
            throw new InvalidOperationException("MusicXML export requires at least one note or drum track.");
        }

        var Losses = GetBaseLosses(Project, Plan);
        var Measures = GetMeasures(Plan);
        var Root = new XElement("score-partwise", new XAttribute("version", "4.0"),
            new XElement("movement-title", Project.Metadata.Title),
            GetIdentification(Project),
            new XElement("part-list", Tracks.Select((Track, Index) =>
                new XElement("score-part", new XAttribute("id", $"P{Index + 1}"), new XElement("part-name", Track.Name)))));

        for (var TrackIndex = 0; TrackIndex < Tracks.Length; TrackIndex++)
        {
            Root.Add(GetPart(Project, Plan, Tracks[TrackIndex], TrackIndex, Measures, Losses));
        }

        WriteXml(new XDocument(new XDeclaration("1.0", "UTF-8", null), Root), OutputPath);
        return new InterchangeArtifact(
            "MusicXml",
            "4.0",
            Tracks.Length,
            Tracks.Sum(Item => Item.Notes.Count),
            0,
            [Path.GetFileName(OutputPath)],
            Losses.ToArray());
    }

    private static XElement GetIdentification(ProjectDocument Project)
    {
        var Identification = new XElement("identification");
        if (!string.IsNullOrWhiteSpace(Project.Metadata.Artist))
        {
            Identification.Add(new XElement("creator", new XAttribute("type", "composer"), Project.Metadata.Artist));
        }

        Identification.Add(new XElement("encoding", new XElement("software", "MusicMCP Interchange")));
        return Identification;
    }

    private static XElement GetPart(
        ProjectDocument Project,
        RenderPlan Plan,
        CompiledTrack Track,
        int TrackIndex,
        IReadOnlyList<MeasureRange> Measures,
        LossCollector Losses)
    {
        var Part = new XElement("part", new XAttribute("id", $"P{TrackIndex + 1}"));
        var AssignedNotes = AssignVoices(Track.Notes);
        var MarkerEvents = TrackIndex == 0 ? GetMarkerEvents(Project, Plan.PulsesPerQuarter) : [];
        foreach (var Measure in Measures)
        {
            var Element = new XElement("measure", new XAttribute("number", Measure.Number));
            var Attributes = new XElement("attributes",
                new XElement("divisions", Plan.PulsesPerQuarter),
                new XElement("time",
                    new XElement("beats", Measure.Numerator),
                    new XElement("beat-type", Measure.Denominator)));
            if (Measure.Number == 1)
            {
                Attributes.Add(GetClef(Track));
            }

            Element.Add(Attributes);
            if (TrackIndex == 0)
            {
                AddDirections(Element, Plan, Measure, MarkerEvents);
            }

            var Segments = AssignedNotes
                .Where(Item => Item.Note.StartTick < Measure.EndTick && Item.Note.StartTick + Item.Note.DurationTicks > Measure.StartTick)
                .Select(Item => Split(Item, Measure))
                .OrderBy(Item => Item.Voice)
                .ThenBy(Item => Item.StartTick)
                .ThenBy(Item => Item.Note.MidiNote)
                .ThenBy(Item => Item.Note.Id, StringComparer.Ordinal)
                .ToArray();
            var Voices = Segments.GroupBy(Item => Item.Voice).OrderBy(Item => Item.Key).ToArray();
            if (Voices.Length == 0)
            {
                Element.Add(new XElement("note",
                    new XElement("rest", new XAttribute("measure", "yes")),
                    new XElement("duration", Measure.LengthTicks),
                    new XElement("voice", 1)));
            }
            else
            {
                var PreviousVoiceCursor = Measure.StartTick;
                for (var VoiceIndex = 0; VoiceIndex < Voices.Length; VoiceIndex++)
                {
                    if (VoiceIndex > 0 && PreviousVoiceCursor > Measure.StartTick)
                    {
                        Element.Add(new XElement("backup", new XElement("duration", PreviousVoiceCursor - Measure.StartTick)));
                    }

                    var Cursor = Measure.StartTick;
                    foreach (var Segment in Voices[VoiceIndex])
                    {
                        if (Segment.StartTick > Cursor)
                        {
                            Element.Add(new XElement("forward",
                                new XElement("duration", Segment.StartTick - Cursor),
                                new XElement("voice", Segment.Voice)));
                        }

                        Element.Add(GetNoteElement(Track, Segment, Losses));
                        Cursor = Segment.EndTick;
                    }
                    PreviousVoiceCursor = Cursor;
                }
            }

            Part.Add(Element);
        }

        return Part;
    }

    private static XElement GetNoteElement(CompiledTrack Track, NoteSegment Segment, LossCollector Losses)
    {
        var Note = Segment.Note;
        var Element = new XElement("note", new XAttribute("dynamics", Format(Note.Velocity * (100d / 90d))),
            GetPitch(Note.MidiNote),
            new XElement("duration", Segment.EndTick - Segment.StartTick));
        if (Segment.TieStop)
        {
            Element.Add(new XElement("tie", new XAttribute("type", "stop")));
        }

        if (Segment.TieStart)
        {
            Element.Add(new XElement("tie", new XAttribute("type", "start")));
        }

        Element.Add(new XElement("voice", Segment.Voice));
        var Notations = new XElement("notations");
        if (Segment.TieStop)
        {
            Notations.Add(new XElement("tied", new XAttribute("type", "stop")));
        }

        if (Segment.TieStart)
        {
            Notations.Add(new XElement("tied", new XAttribute("type", "start")));
        }

        var ArticulationName = GetMusicXmlArticulation(Note.Articulation);
        if (ArticulationName is not null)
        {
            Notations.Add(new XElement("articulations", new XElement(ArticulationName)));
        }
        else if (Note.Articulation != "Default")
        {
            Losses.Add("MUSICXML_ARTICULATION_OMITTED", "Omitted", Track.Id, $"Logical articulation '{Note.Articulation}' has no notation mapping.");
        }

        if (Notations.HasElements)
        {
            Element.Add(Notations);
        }

        return Element;
    }

    private static XElement GetPitch(int MidiNote)
    {
        string[] Steps = ["C", "C", "D", "D", "E", "F", "F", "G", "G", "A", "A", "B"];
        int[] Alters = [0, 1, 0, 1, 0, 0, 1, 0, 1, 0, 1, 0];
        var PitchClass = MidiNote % 12;
        var Pitch = new XElement("pitch", new XElement("step", Steps[PitchClass]));
        if (Alters[PitchClass] != 0)
        {
            Pitch.Add(new XElement("alter", Alters[PitchClass]));
        }

        Pitch.Add(new XElement("octave", (MidiNote / 12) - 1));
        return Pitch;
    }

    private static XElement GetClef(CompiledTrack Track)
    {
        if (Track.Kind == "Drums")
        {
            return new XElement("clef", new XElement("sign", "percussion"), new XElement("line", 2));
        }

        var Ordered = Track.Notes.Select(Item => Item.MidiNote).OrderBy(Item => Item).ToArray();
        var Median = Ordered.Length == 0 ? 60 : Ordered[Ordered.Length / 2];
        return Median < 60
            ? new XElement("clef", new XElement("sign", "F"), new XElement("line", 4))
            : new XElement("clef", new XElement("sign", "G"), new XElement("line", 2));
    }

    private static void AddDirections(XElement MeasureElement, RenderPlan Plan, MeasureRange Measure, IReadOnlyList<MarkerEvent> Markers)
    {
        foreach (var Tempo in Plan.TempoMap.Where(Item => Item.Tick >= Measure.StartTick && Item.Tick < Measure.EndTick))
        {
            var Direction = new XElement("direction",
                new XAttribute("placement", "above"),
                new XElement("direction-type", new XElement("metronome",
                    new XElement("beat-unit", "quarter"),
                    new XElement("per-minute", Format(Tempo.Bpm)))));
            var Offset = Tempo.Tick - Measure.StartTick;
            if (Offset != 0)
            {
                Direction.Add(new XElement("offset", Offset));
            }

            Direction.Add(new XElement("sound", new XAttribute("tempo", Format(Tempo.Bpm))));
            MeasureElement.Add(Direction);
        }

        foreach (var Marker in Markers.Where(Item => Item.Tick >= Measure.StartTick && Item.Tick < Measure.EndTick))
        {
            var Direction = new XElement("direction",
                new XAttribute("placement", "above"),
                new XElement("direction-type", new XElement("rehearsal", Marker.Name)));
            var Offset = Marker.Tick - Measure.StartTick;
            if (Offset != 0)
            {
                Direction.Add(new XElement("offset", Offset));
            }

            MeasureElement.Add(Direction);
        }
    }

    private static IReadOnlyList<MarkerEvent> GetMarkerEvents(ProjectDocument Project, int PulsesPerQuarter)
    {
        var Calculator = new MusicalPositionCalculator(Project.MeterMap, PulsesPerQuarter);
        return Project.Arrangement.Sections.Select(Item => new MarkerEvent(ToTick(Calculator.ToQuarter(Item.At), PulsesPerQuarter), Item.Name))
            .Concat(Project.Arrangement.Markers.Select(Item => new MarkerEvent(ToTick(Calculator.ToQuarter(Item.At), PulsesPerQuarter), Item.Name)))
            .OrderBy(Item => Item.Tick)
            .ThenBy(Item => Item.Name, StringComparer.Ordinal)
            .ToArray();
    }

    private static IReadOnlyList<AssignedNote> AssignVoices(IReadOnlyList<CompiledNote> Notes)
    {
        var VoiceEnds = new List<long>();
        var Result = new List<AssignedNote>(Notes.Count);
        foreach (var Note in Notes.OrderBy(Item => Item.StartTick).ThenBy(Item => Item.MidiNote).ThenBy(Item => Item.Id, StringComparer.Ordinal))
        {
            var Voice = VoiceEnds.FindIndex(Item => Item <= Note.StartTick);
            if (Voice < 0)
            {
                Voice = VoiceEnds.Count;
                VoiceEnds.Add(0);
            }

            VoiceEnds[Voice] = Note.StartTick + Note.DurationTicks;
            Result.Add(new AssignedNote(Note, Voice + 1));
        }

        return Result;
    }

    private static NoteSegment Split(AssignedNote Item, MeasureRange Measure)
    {
        var NoteEnd = Item.Note.StartTick + Item.Note.DurationTicks;
        var Start = Math.Max(Item.Note.StartTick, Measure.StartTick);
        var End = Math.Min(NoteEnd, Measure.EndTick);
        return new NoteSegment(Item.Note, Item.Voice, Start, End, Start > Item.Note.StartTick, End < NoteEnd);
    }

    private static IReadOnlyList<MeasureRange> GetMeasures(RenderPlan Plan)
    {
        var MaximumTick = Plan.Tracks.SelectMany(Item => Item.Notes).Select(Item => Item.StartTick + Item.DurationTicks).DefaultIfEmpty(0).Max();
        var Result = new List<MeasureRange>();
        var Start = 0L;
        while (Start < MaximumTick || Result.Count == 0)
        {
            var Meter = Plan.MeterMap.LastOrDefault(Item => Item.Tick <= Start) ?? Plan.MeterMap[0];
            var Length = checked(Plan.PulsesPerQuarter * 4L * Meter.Numerator / Meter.Denominator);
            var NextChange = Plan.MeterMap.FirstOrDefault(Item => Item.Tick > Start)?.Tick;
            var End = NextChange is long Change && Change < Start + Length ? Change : Start + Length;
            if (End <= Start)
            {
                throw new InvalidDataException("Meter map did not produce a positive measure length.");
            }

            Result.Add(new MeasureRange(Result.Count + 1, Start, End, Meter.Numerator, Meter.Denominator));
            Start = End;
        }

        return Result;
    }

    private static LossCollector GetBaseLosses(ProjectDocument Project, RenderPlan Plan)
    {
        var Losses = new LossCollector();
        Losses.Add("MUSICXML_AUDIO_OMITTED", "Omitted", "Project", "Audio clips cannot be represented in score-oriented MusicXML.", Project.Tracks.Sum(Item => Item.AudioClips.Count));
        Losses.Add("MUSICXML_MIXER_OMITTED", "Omitted", "Project", "Mixer routing, buses, sends, effects, volume, and pan are not exported.", Project.Tracks.Count + Project.Buses.Count);
        Losses.Add("MUSICXML_AUTOMATION_OMITTED", "Omitted", "Project", "Production automation is not exported.", Project.Automation.Count);
        Losses.Add("MUSICXML_RENDERER_OMITTED", "Omitted", "Project", "Renderer bindings and instrument parameters are not portable notation data.", Project.RenderProfiles.SelectMany(Item => Item.Bindings).Count());
        Losses.Add("MUSICXML_PATTERNS_FLATTENED", "Flattened", "Project", "Reusable pattern clips and repetitions are flattened into explicit score notes.", Project.Tracks.Sum(Item => Item.Clips.Count));
        Losses.Add("MUSICXML_DRUM_SEMANTICS_APPROXIMATED", "Approximated", "Project", "Drum-map MIDI pitches are emitted, but semantic drum sound names are not preserved.", Plan.Tracks.Where(Item => Item.Kind == "Drums").Sum(Item => Item.Notes.Count));
        Losses.Add("MUSICXML_SECTIONS_AS_REHEARSALS", "Approximated", "Project", "Section starts and markers are exported as rehearsal directions; section extents are not preserved.", Project.Arrangement.Sections.Count + Project.Arrangement.Markers.Count);
        return Losses;
    }

    private static string? GetMusicXmlArticulation(string Articulation) => Articulation switch
    {
        "Default" => null,
        "Staccato" => "staccato",
        "Accent" => "accent",
        "Tenuto" => "tenuto",
        "Marcato" => "strong-accent",
        _ => null,
    };

    private static void WriteXml(XDocument Document, string Path)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!);
        var Settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            Indent = true,
            NewLineChars = "\n",
            NewLineHandling = NewLineHandling.Replace,
            OmitXmlDeclaration = false,
        };
        using var Writer = XmlWriter.Create(Path, Settings);
        Document.Save(Writer);
    }

    private static long ToTick(Rational Quarter, int PulsesPerQuarter) => (Quarter * PulsesPerQuarter).RoundToInt64();

    private static string Format(double Value) => Value.ToString("0.######", CultureInfo.InvariantCulture);

    private sealed record MeasureRange(int Number, long StartTick, long EndTick, int Numerator, int Denominator)
    {
        public long LengthTicks => EndTick - StartTick;
    }

    private sealed record AssignedNote(CompiledNote Note, int Voice);

    private sealed record NoteSegment(CompiledNote Note, int Voice, long StartTick, long EndTick, bool TieStop, bool TieStart);

    private sealed record MarkerEvent(long Tick, string Name);
}
