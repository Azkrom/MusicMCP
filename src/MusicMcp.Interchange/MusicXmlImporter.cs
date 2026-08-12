using System.Globalization;
using System.Xml.Linq;
using MusicMcp.Domain;
using MusicMcp.IO;

namespace MusicMcp.Interchange;

public sealed class MusicXmlImporter
{
    public ImportedInterchangeProject Import(string SourcePath)
    {
        using var Stream = new FileStream(SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        var Document = InterchangeImportHelpers.LoadXml(Stream, InterchangeImportHelpers.MaximumXmlBytes);
        var Root = Document.Root ?? throw new InvalidDataException("MusicXML document has no root element.");
        if (Root.Name.LocalName != "score-partwise")
        {
            throw new InvalidDataException("Only score-partwise MusicXML is supported.");
        }

        var Version = (string?)Root.Attribute("version") ?? "unknown";
        var PartNames = Root.Elements().FirstOrDefault(Item => Item.Name.LocalName == "part-list")?.Elements()
            .Where(Item => Item.Name.LocalName == "score-part")
            .ToDictionary(Item => (string?)Item.Attribute("id") ?? string.Empty, Item => Item.Elements().FirstOrDefault(Element => Element.Name.LocalName == "part-name")?.Value ?? "Part", StringComparer.Ordinal)
            ?? new Dictionary<string, string>();
        var Parts = Root.Elements().Where(Item => Item.Name.LocalName == "part").ToArray();
        if (Parts.Length is < 1 or > InterchangeImportHelpers.MaximumTracks)
        {
            throw new InvalidDataException($"MusicXML imports require 1..{InterchangeImportHelpers.MaximumTracks} parts.");
        }

        var Tracks = new List<Track>();
        var Palette = new List<PaletteEntry>();
        var Patterns = new List<Pattern>();
        var TotalNotes = 0;
        int? ProjectDivisions = null;
        int FirstNumerator = 4;
        int FirstDenominator = 4;
        double FirstTempo = 120;
        for (var PartIndex = 0; PartIndex < Parts.Length; PartIndex++)
        {
            var Part = Parts[PartIndex];
            var SourceId = (string?)Part.Attribute("id");
            var Name = SourceId is not null && PartNames.TryGetValue(SourceId, out var PartName) ? PartName : $"Part {PartIndex + 1}";
            var TrackId = InterchangeImportHelpers.SafeId("Track", SourceId, PartIndex);
            var PaletteId = InterchangeImportHelpers.SafeId("Palette", SourceId, PartIndex);
            var PatternId = InterchangeImportHelpers.SafeId("Pattern", SourceId, PartIndex);
            var Notes = new List<NoteEvent>();
            long PartTick = 0;
            var VoicePositions = new Dictionary<int, long>();
            var Divisions = ProjectDivisions ?? 960;
            var NoteIndex = 0;
            foreach (var Measure in Part.Elements().Where(Item => Item.Name.LocalName == "measure"))
            {
                var MeasureStart = PartTick;
                var MeasureEnd = PartTick;
                var Attributes = Measure.Elements().FirstOrDefault(Item => Item.Name.LocalName == "attributes");
                if (Attributes?.Elements().FirstOrDefault(Item => Item.Name.LocalName == "divisions") is XElement DivisionsElement)
                {
                    Divisions = ParsePositiveInt(DivisionsElement.Value, "MusicXML divisions");
                    ProjectDivisions ??= Divisions;
                    if (ProjectDivisions != Divisions)
                    {
                        throw new InvalidDataException("This import slice requires one MusicXML divisions value across all parts.");
                    }
                }

                if (PartIndex == 0 && Attributes?.Elements().FirstOrDefault(Item => Item.Name.LocalName == "time") is XElement Time)
                {
                    FirstNumerator = ParsePositiveInt(Time.Elements().First(Item => Item.Name.LocalName == "beats").Value, "MusicXML beats");
                    FirstDenominator = ParsePositiveInt(Time.Elements().First(Item => Item.Name.LocalName == "beat-type").Value, "MusicXML beat-type");
                }

                foreach (var Sound in Measure.Descendants().Where(Item => Item.Name.LocalName == "sound" && Item.Attribute("tempo") is not null))
                {
                    if (PartIndex == 0 && double.TryParse((string?)Sound.Attribute("tempo"), NumberStyles.Float, CultureInfo.InvariantCulture, out var Tempo) && double.IsFinite(Tempo) && Tempo is >= 20 and <= 400)
                    {
                        FirstTempo = Tempo;
                        break;
                    }
                }

                foreach (var Element in Measure.Elements())
                {
                    switch (Element.Name.LocalName)
                    {
                        case "backup":
                            PartTick -= ParseDuration(Element, Divisions);
                            if (PartTick < MeasureStart)
                            {
                                throw new InvalidDataException("MusicXML backup moves before the start of its measure.");
                            }
                            break;
                        case "forward":
                            PartTick += ParseDuration(Element, Divisions);
                            MeasureEnd = Math.Max(MeasureEnd, PartTick);
                            break;
                        case "note":
                            var Duration = ParseDuration(Element, Divisions);
                            var Voice = int.TryParse(Element.Elements().FirstOrDefault(Item => Item.Name.LocalName == "voice")?.Value, out var ParsedVoice) ? ParsedVoice : 1;
                            var IsChord = Element.Elements().Any(Item => Item.Name.LocalName == "chord");
                            var Start = IsChord ? VoicePositions.GetValueOrDefault(Voice, PartTick) : PartTick;
                            if (Element.Elements().FirstOrDefault(Item => Item.Name.LocalName == "pitch") is XElement PitchElement)
                            {
                                var MidiNote = ParsePitch(PitchElement);
                                var VelocityPercent = double.TryParse((string?)Element.Attribute("dynamics"), NumberStyles.Float, CultureInfo.InvariantCulture, out var Dynamics) ? Dynamics : 100;
                                var Velocity = Math.Clamp(checked((int)Math.Round(VelocityPercent * 0.9, MidpointRounding.ToEven)), 1, 127);
                                Notes.Add(new NoteEvent
                                {
                                    Id = $"Note.Imported.{++NoteIndex:D6}",
                                    Pitch = FormatMidiNote(MidiNote),
                                    OffsetQ = new Rational(Start, Divisions).ToString(),
                                    DurationQ = new Rational(Math.Max(1, Duration), Divisions).ToString(),
                                    Velocity = Velocity,
                                    Articulation = ParseArticulation(Element),
                                });
                                TotalNotes++;
                                MeasureEnd = Math.Max(MeasureEnd, checked(Start + Duration));
                                if (TotalNotes > InterchangeImportHelpers.MaximumNotes)
                                {
                                    throw new InvalidDataException($"MusicXML is limited to {InterchangeImportHelpers.MaximumNotes} imported notes.");
                                }
                            }

                            VoicePositions[Voice] = Start;
                            if (!IsChord)
                            {
                                PartTick += Duration;
                            }
                            break;
                    }
                }
                PartTick = MeasureEnd;
            }

            var LengthQuarter = Notes.Select(Item => Rational.Parse(Item.OffsetQ) + Rational.Parse(Item.DurationQ)).DefaultIfEmpty(Rational.One).Max();
            Palette.Add(new PaletteEntry { Id = PaletteId, Family = "Imported", Role = "Interchange" });
            Patterns.Add(new Pattern { Id = PatternId, LengthQ = LengthQuarter.ToString(), NoteEvents = Notes });
            Tracks.Add(new Track
            {
                Id = TrackId,
                Name = Name,
                Kind = "Instrument",
                InstrumentRef = PaletteId,
                Clips = [new PatternClip { Id = $"Clip.Imported.{PartIndex + 1:D3}", PatternRef = PatternId, At = new MusicalPosition() }],
            });
        }

        var Bindings = Palette.Select(Item => new RenderBinding { PaletteRef = Item.Id, Backend = BuiltinSynthDefinition.Backend, Preset = "Init" }).ToArray();
        var SourceSha256 = FileHash.GetSha256(SourcePath);
        var Project = new ProjectDocument
        {
            Schema = "https://musicmcp.local/schema/project-0.3.json",
            SchemaVersion = "0.3.0",
            ProjectId = $"Project.Imported.{SourceSha256[..16]}",
            Metadata = new ProjectMetadata { Title = Root.Elements().FirstOrDefault(Item => Item.Name.LocalName == "movement-title")?.Value ?? Path.GetFileNameWithoutExtension(SourcePath) },
            TempoMap = [new TempoChange { At = new MusicalPosition(), Bpm = FirstTempo }],
            MeterMap = [new MeterChange { At = new MusicalPosition(), Numerator = FirstNumerator, Denominator = FirstDenominator }],
            Palette = Palette,
            Patterns = Patterns,
            Tracks = Tracks,
            Buses = [new Bus { Id = "Bus.Master", Name = "Master" }],
            RenderProfiles = [new RenderProfile { Id = "Profile.Preview", Bindings = Bindings }],
        };
        var Losses = new LossCollector();
        Losses.Add("MUSICXML_NOTATION_REDUCED", "Omitted", "Project", "Lyrics, harmony symbols, layout, beams, tuplets, ornaments, and most notation styling are not imported.", Root.Descendants().Count(Item => Item.Name.LocalName is "lyric" or "harmony" or "beam" or "tuplet" or "ornaments"));
        Losses.Add("MUSICXML_TEMPO_MAP_REDUCED", "Approximated", "Project", "Only the first valid MusicXML playback tempo is imported in this slice.", Root.Descendants().Count(Item => Item.Name.LocalName == "sound" && Item.Attribute("tempo") is not null) > 1 ? 1 : 0);
        Losses.Add("MUSICXML_INSTRUMENTS_DEFAULTED", "Approximated", "Project", "Imported parts use the deterministic BuiltinSynth Init preset until intentionally rebound.", Tracks.Count);
        var Inspection = new InterchangeImportInspection("MusicXml", Version, SourceSha256, Project.Metadata.Title, Tracks.Count, TotalNotes, 0, Losses.ToArray());
        return new ImportedInterchangeProject(Project, Inspection);
    }

    private static long ParseDuration(XElement Element, int Divisions)
    {
        var Value = Element.Elements().FirstOrDefault(Item => Item.Name.LocalName == "duration")?.Value;
        return Value is null ? 0 : ParsePositiveInt(Value, "MusicXML duration");
    }

    private static int ParsePitch(XElement Pitch)
    {
        var Step = Pitch.Elements().First(Item => Item.Name.LocalName == "step").Value;
        var Alter = int.TryParse(Pitch.Elements().FirstOrDefault(Item => Item.Name.LocalName == "alter")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ParsedAlter) ? ParsedAlter : 0;
        var Octave = int.Parse(Pitch.Elements().First(Item => Item.Name.LocalName == "octave").Value, CultureInfo.InvariantCulture);
        var Semitone = Step switch { "C" => 0, "D" => 2, "E" => 4, "F" => 5, "G" => 7, "A" => 9, "B" => 11, _ => throw new InvalidDataException($"Invalid MusicXML pitch step '{Step}'.") };
        var Midi = ((Octave + 1) * 12) + Semitone + Alter;
        return Midi is >= 0 and <= 127 ? Midi : throw new InvalidDataException("MusicXML pitch is outside MIDI range.");
    }

    private static string? ParseArticulation(XElement Note)
    {
        var Names = Note.Descendants().Select(Item => Item.Name.LocalName).ToHashSet(StringComparer.Ordinal);
        if (Names.Contains("staccato")) return "Staccato";
        if (Names.Contains("accent")) return "Accent";
        if (Names.Contains("tenuto")) return "Tenuto";
        if (Names.Contains("strong-accent")) return "Marcato";
        return null;
    }

    private static int ParsePositiveInt(string Value, string Name) => int.TryParse(Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var Parsed) && Parsed > 0 ? Parsed : throw new InvalidDataException($"{Name} must be a positive integer.");

    private static string FormatMidiNote(int MidiNote)
    {
        string[] Names = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];
        return $"{Names[MidiNote % 12]}{(MidiNote / 12) - 1}";
    }
}
