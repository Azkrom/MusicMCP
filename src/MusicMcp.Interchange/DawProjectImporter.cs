using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using MusicMcp.Domain;
using MusicMcp.IO;

namespace MusicMcp.Interchange;

public sealed class DawProjectImporter
{
    private const long MaximumArchiveBytes = 256L * 1024 * 1024;
    private const long MaximumExpandedBytes = 512L * 1024 * 1024;
    private const int MaximumEntries = 4_096;

    public ImportedInterchangeProject Import(string SourcePath)
    {
        var Info = new FileInfo(SourcePath);
        if (Info.Length > MaximumArchiveBytes)
        {
            throw new InvalidDataException("DAWproject archive exceeds the 256 MiB import limit.");
        }

        using var Archive = ZipFile.OpenRead(SourcePath);
        if (Archive.Entries.Count > MaximumEntries)
        {
            throw new InvalidDataException($"DAWproject archive exceeds the {MaximumEntries} entry limit.");
        }

        long ExpandedBytes = 0;
        var SeenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var Entry in Archive.Entries)
        {
            ValidateEntry(Entry);
            ExpandedBytes = checked(ExpandedBytes + Entry.Length);
            if (ExpandedBytes > MaximumExpandedBytes)
            {
                throw new InvalidDataException("DAWproject archive exceeds the 512 MiB expanded-data limit.");
            }

            if (Entry.CompressedLength > 0 && Entry.Length / (double)Entry.CompressedLength > 200)
            {
                throw new InvalidDataException($"Archive entry '{Entry.FullName}' exceeds the compression-ratio limit.");
            }

            if (!SeenNames.Add(Entry.FullName.Replace('\\', '/')))
            {
                throw new InvalidDataException($"Archive contains duplicate entry '{Entry.FullName}'.");
            }
        }

        var ProjectEntry = Archive.GetEntry("project.xml") ?? throw new InvalidDataException("DAWproject archive has no project.xml entry.");
        using var ProjectStream = ProjectEntry.Open();
        var Document = InterchangeImportHelpers.LoadXml(ProjectStream, InterchangeImportHelpers.MaximumXmlBytes);
        var Root = Document.Root ?? throw new InvalidDataException("DAWproject project.xml has no root element.");
        if (Root.Name.LocalName != "Project")
        {
            throw new InvalidDataException("DAWproject project.xml root must be Project.");
        }

        var Version = (string?)Root.Attribute("version") ?? "unknown";
        if (!Version.StartsWith("1.", StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Unsupported DAWproject version '{Version}'.");
        }

        var TimeUnit = (string?)Root.Descendants().FirstOrDefault(Item => Item.Name.LocalName == "Arrangement")?.Attribute("timeUnit");
        if (TimeUnit is not null && !TimeUnit.Equals("beats", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("This DAWproject import slice requires arrangement timeUnit='beats'.");
        }

        var SourceSha256 = FileHash.GetSha256(SourcePath);
        var Title = ReadTitle(Archive) ?? Path.GetFileNameWithoutExtension(SourcePath);
        var StructureTracks = Root.Descendants().Where(Item => Item.Name.LocalName == "Track" &&
            Item.Descendants().Any(Channel => Channel.Name.LocalName == "Channel" && (string?)Channel.Attribute("role") == "regular"))
            .Take(InterchangeImportHelpers.MaximumTracks + 1).ToArray();
        if (StructureTracks.Length > InterchangeImportHelpers.MaximumTracks)
        {
            throw new InvalidDataException($"DAWproject import is limited to {InterchangeImportHelpers.MaximumTracks} tracks.");
        }

        var NoteLanes = Root.Descendants().Where(Item => Item.Name.LocalName == "Lanes" && Item.Attribute("track") is not null)
            .GroupBy(Item => (string)Item.Attribute("track")!, StringComparer.Ordinal)
            .ToDictionary(Item => Item.Key, Item => Item.ToArray(), StringComparer.Ordinal);
        var Tracks = new List<Track>();
        var Patterns = new List<Pattern>();
        var Palette = new List<PaletteEntry>();
        var TotalNotes = 0;
        for (var Index = 0; Index < StructureTracks.Length; Index++)
        {
            var SourceTrack = StructureTracks[Index];
            var SourceId = (string?)SourceTrack.Attribute("id") ?? $"Track{Index + 1}";
            var TrackId = InterchangeImportHelpers.SafeId("Track", SourceId, Index);
            var PatternId = InterchangeImportHelpers.SafeId("Pattern", SourceId, Index);
            var PaletteId = InterchangeImportHelpers.SafeId("Palette", SourceId, Index);
            var Notes = new List<NoteEvent>();
            if (NoteLanes.TryGetValue(SourceId, out var Lanes))
            {
                foreach (var Element in Lanes.SelectMany(Item => Item.Descendants()).Where(Item => Item.Name.LocalName == "Note"))
                {
                    var Time = ParseNonNegative(Element, "time");
                    var Duration = ParsePositive(Element, "duration");
                    var Key = ParseInt(Element, "key", 0, 127);
                    var Velocity = Element.Attribute("vel") is null ? 80 : Math.Clamp((int)Math.Round(ParseDouble(Element, "vel") * 127, MidpointRounding.ToEven), 1, 127);
                    Notes.Add(new NoteEvent
                    {
                        Id = $"Note.Imported.{++TotalNotes:D6}",
                        Pitch = FormatMidiNote(Key),
                        OffsetQ = ToRational(Time).ToString(),
                        DurationQ = ToRational(Duration).ToString(),
                        Velocity = Velocity,
                    });
                    if (TotalNotes > InterchangeImportHelpers.MaximumNotes)
                    {
                        throw new InvalidDataException($"DAWproject is limited to {InterchangeImportHelpers.MaximumNotes} imported notes.");
                    }
                }
            }

            var Length = Notes.Select(Item => Rational.Parse(Item.OffsetQ) + Rational.Parse(Item.DurationQ)).DefaultIfEmpty(Rational.One).Max();
            Palette.Add(new PaletteEntry { Id = PaletteId, Family = "Imported", Role = "Interchange" });
            Patterns.Add(new Pattern { Id = PatternId, LengthQ = Length.ToString(), NoteEvents = Notes });
            Tracks.Add(new Track
            {
                Id = TrackId,
                Name = (string?)SourceTrack.Attribute("name") ?? $"Track {Index + 1}",
                Kind = "Instrument",
                InstrumentRef = PaletteId,
                Clips = [new PatternClip { Id = $"Clip.Imported.{Index + 1:D3}", PatternRef = PatternId, At = new MusicalPosition() }],
            });
        }

        var Tempo = Root.Descendants().FirstOrDefault(Item => Item.Name.LocalName == "Tempo")?.Attribute("value") is XAttribute TempoValue ? ParseBounded(TempoValue.Value, 20, 400, "tempo") : 120;
        var Signature = Root.Descendants().FirstOrDefault(Item => Item.Name.LocalName == "TimeSignature");
        var Numerator = Signature?.Attribute("numerator") is XAttribute NumeratorValue ? ParseInt(NumeratorValue.Value, 1, 32, "time-signature numerator") : 4;
        var Denominator = Signature?.Attribute("denominator") is XAttribute DenominatorValue ? ParseInt(DenominatorValue.Value, 1, 32, "time-signature denominator") : 4;
        var AudioClipCount = Root.Descendants().Count(Item => Item.Name.LocalName is "Audio" or "AudioClip");
        var Project = new ProjectDocument
        {
            Schema = "https://musicmcp.local/schema/project-0.3.json",
            SchemaVersion = "0.3.0",
            ProjectId = $"Project.Imported.{SourceSha256[..16]}",
            Metadata = new ProjectMetadata { Title = Title },
            TempoMap = [new TempoChange { At = new MusicalPosition(), Bpm = Tempo }],
            MeterMap = [new MeterChange { At = new MusicalPosition(), Numerator = Numerator, Denominator = Denominator }],
            Palette = Palette,
            Patterns = Patterns,
            Tracks = Tracks,
            Buses = [new Bus { Id = "Bus.Master", Name = "Master" }],
            RenderProfiles = [new RenderProfile { Id = "Profile.Preview", Bindings = Palette.Select(Item => new RenderBinding { PaletteRef = Item.Id, Backend = BuiltinSynthDefinition.Backend, Preset = "Init" }).ToArray() }],
        };
        var Losses = new LossCollector();
        Losses.Add("DAWPROJECT_AUDIO_OMITTED", "Omitted", "Project", "Audio clips are inspected but not extracted by this bounded import slice.", AudioClipCount);
        Losses.Add("DAWPROJECT_DEVICES_OMITTED", "Omitted", "Project", "Plugin devices and renderer-specific state are not imported.", Root.Descendants().Count(Item => Item.Name.LocalName is "Device" or "Vst2Plugin" or "Vst3Plugin" or "ClapPlugin"));
        Losses.Add("DAWPROJECT_MIX_REDUCED", "Approximated", "Project", "Routing, automation, effects, and all but the first tempo and meter are omitted.", 1);
        var Inspection = new InterchangeImportInspection("DawProject", Version, SourceSha256, Title, Tracks.Count, TotalNotes, AudioClipCount, Losses.ToArray());
        return new ImportedInterchangeProject(Project, Inspection);
    }

    private static void ValidateEntry(ZipArchiveEntry Entry)
    {
        var Name = Entry.FullName.Replace('\\', '/');
        if (Path.IsPathRooted(Name) || Name.Contains('\\') || Name.Split('/').Any(Item => Item == ".."))
        {
            throw new InvalidDataException($"Unsafe DAWproject archive entry '{Entry.FullName}'.");
        }
    }

    private static string? ReadTitle(ZipArchive Archive)
    {
        var Entry = Archive.GetEntry("metadata.xml");
        if (Entry is null) return null;
        using var Stream = Entry.Open();
        var Document = InterchangeImportHelpers.LoadXml(Stream, 1024 * 1024);
        return Document.Descendants().FirstOrDefault(Item => Item.Name.LocalName == "Title")?.Value;
    }

    private static double ParseNonNegative(XElement Element, string Name) => ParseBounded((string?)Element.Attribute(Name) ?? throw new InvalidDataException($"DAWproject Note requires {Name}."), 0, 1_000_000, Name);
    private static double ParsePositive(XElement Element, string Name) => ParseBounded((string?)Element.Attribute(Name) ?? throw new InvalidDataException($"DAWproject Note requires {Name}."), double.Epsilon, 1_000_000, Name);
    private static double ParseDouble(XElement Element, string Name) => ParseBounded((string?)Element.Attribute(Name) ?? throw new InvalidDataException($"DAWproject Note requires {Name}."), 0, 1, Name);
    private static int ParseInt(XElement Element, string Name, int Minimum, int Maximum) => ParseInt((string?)Element.Attribute(Name) ?? throw new InvalidDataException($"DAWproject Note requires {Name}."), Minimum, Maximum, Name);
    private static int ParseInt(string Value, int Minimum, int Maximum, string Name) => int.TryParse(Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var Result) && Result >= Minimum && Result <= Maximum ? Result : throw new InvalidDataException($"DAWproject {Name} is out of range.");
    private static double ParseBounded(string Value, double Minimum, double Maximum, string Name) => double.TryParse(Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var Result) && double.IsFinite(Result) && Result >= Minimum && Result <= Maximum ? Result : throw new InvalidDataException($"DAWproject {Name} is out of range.");
    private static Rational ToRational(double Value) => new(checked((long)Math.Round(Value * 1_000_000, MidpointRounding.ToEven)), 1_000_000);
    private static string FormatMidiNote(int MidiNote) { string[] Names = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"]; return $"{Names[MidiNote % 12]}{(MidiNote / 12) - 1}"; }
}
