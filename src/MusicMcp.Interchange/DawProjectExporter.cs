using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using System.Security.Cryptography;
using MusicMcp.Audio;
using MusicMcp.Compiler;
using MusicMcp.Domain;
using MusicMcp.IO;

namespace MusicMcp.Interchange;

public sealed class DawProjectExporter
{
    private static readonly DateTimeOffset DeterministicArchiveTime = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions ReportOptions = new() { WriteIndented = true };

    public InterchangeArtifact Export(ProjectDocument Project, RenderPlan Plan, string ProjectRoot, string OutputPath)
    {
        if (!Path.GetExtension(OutputPath).Equals(".dawproject", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("DAWproject output must use the .dawproject extension.", nameof(OutputPath));
        }

        var Losses = GetBaseLosses(Project, Plan);
        var Assets = Project.Assets.ToDictionary(Item => Item.Id, StringComparer.Ordinal);
        var FileSystem = new WorkspaceFileSystem(ProjectRoot);
        var Media = GetMedia(Project, FileSystem, Losses);
        var Ids = new IdAllocator();
        var BusChannels = Project.Buses.ToDictionary(Item => Item.Id, _ => Ids.Next(), StringComparer.Ordinal);
        var TrackIds = Project.Tracks.ToDictionary(Item => Item.Id, _ => Ids.Next(), StringComparer.Ordinal);
        var TrackChannels = Project.Tracks.ToDictionary(Item => Item.Id, _ => Ids.Next(), StringComparer.Ordinal);
        var ParameterIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var TempoParameterId = Ids.Next();
        var MeterParameterId = Ids.Next();

        var ProjectElement = new XElement("Project", new XAttribute("version", "1.0"),
            new XElement("Application", new XAttribute("name", "MusicMCP"), new XAttribute("version", "0.10")),
            GetTransport(Plan, TempoParameterId, MeterParameterId),
            GetStructure(Project, TrackIds, TrackChannels, BusChannels, ParameterIds, Ids),
            GetArrangement(Project, Plan, Media, TrackIds, ParameterIds, TempoParameterId, MeterParameterId, Ids, Losses),
            new XElement("Scenes"));
        var MetadataElement = new XElement("MetaData",
            new XElement("Title", Project.Metadata.Title),
            string.IsNullOrWhiteSpace(Project.Metadata.Artist) ? null : new XElement("Artist", Project.Metadata.Artist),
            new XElement("Comment", $"Exported from MusicMCP project {Project.ProjectId}; see musicmcp-loss-report.json for conversion details."));

        var LossArray = Losses.ToArray();
        var Report = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Format = "DawProject",
            FormatVersion = "1.0",
            ProjectId = Project.ProjectId,
            ProjectRevisionBoundary = "The calling application reports the exact MusicMCP revision.",
            Losses = LossArray,
        }, ReportOptions);
        var Files = new SortedDictionary<string, ArchiveSource>(StringComparer.Ordinal)
        {
            ["metadata.xml"] = new BytesArchiveSource(GetXmlBytes(new XDocument(new XDeclaration("1.0", "UTF-8", null), MetadataElement))),
            ["musicmcp-loss-report.json"] = new BytesArchiveSource(Report),
            ["project.xml"] = new BytesArchiveSource(GetXmlBytes(new XDocument(new XDeclaration("1.0", "UTF-8", null), ProjectElement))),
        };
        foreach (var Item in Media.Values.OrderBy(Item => Item.ArchivePath, StringComparer.Ordinal))
        {
            Files.Add(Item.ArchivePath, new FileArchiveSource(Item.FullPath, Item.Sha256));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(OutputPath))!);
        using (var Stream = new FileStream(OutputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var Archive = new ZipArchive(Stream, ZipArchiveMode.Create, false, Encoding.UTF8))
        {
            foreach (var File in Files)
            {
                var Entry = Archive.CreateEntry(File.Key, CompressionLevel.Optimal);
                Entry.LastWriteTime = DeterministicArchiveTime;
                using var Output = Entry.Open();
                File.Value.CopyTo(Output);
            }
        }

        return new InterchangeArtifact(
            "DawProject",
            "1.0",
            Project.Tracks.Count,
            Plan.Tracks.Sum(Item => Item.Notes.Count),
            Project.Tracks.Sum(Item => Item.AudioClips.Count),
            Files.Keys.ToArray(),
            LossArray);
    }

    private static XElement GetTransport(RenderPlan Plan, string TempoParameterId, string MeterParameterId)
    {
        var FirstTempo = Plan.TempoMap.First();
        var FirstMeter = Plan.MeterMap.First();
        return new XElement("Transport",
            new XElement("Tempo",
                new XAttribute("min", "20"),
                new XAttribute("max", "400"),
                new XAttribute("unit", "bpm"),
                new XAttribute("value", Format(FirstTempo.Bpm)),
                new XAttribute("id", TempoParameterId),
                new XAttribute("name", "Tempo")),
            new XElement("TimeSignature",
                new XAttribute("numerator", FirstMeter.Numerator),
                new XAttribute("denominator", FirstMeter.Denominator),
                new XAttribute("id", MeterParameterId),
                new XAttribute("name", "Time Signature")));
    }

    private static XElement GetStructure(
        ProjectDocument Project,
        IReadOnlyDictionary<string, string> TrackIds,
        IReadOnlyDictionary<string, string> TrackChannels,
        IReadOnlyDictionary<string, string> BusChannels,
        Dictionary<string, string> ParameterIds,
        IdAllocator Ids)
    {
        var Structure = new XElement("Structure");
        foreach (var Track in Project.Tracks)
        {
            Structure.Add(new XElement("Track",
                new XAttribute("contentType", Track.Kind == "Audio" ? "audio" : "notes"),
                new XAttribute("loaded", "true"),
                new XAttribute("id", TrackIds[Track.Id]),
                new XAttribute("name", Track.Name),
                GetChannel(Track.Id, Track.Mixer, "regular", TrackChannels[Track.Id], BusChannels[Track.Mixer.OutputBusRef], ParameterIds, BusChannels, Ids)));
        }

        foreach (var Bus in Project.Buses.OrderBy(Item => Item.Id == "Bus.Master" ? 1 : 0).ThenBy(Item => Item.Id, StringComparer.Ordinal))
        {
            var Role = Bus.Id == "Bus.Master" ? "master" : "effect";
            var TrackId = Ids.Next();
            var Destination = Bus.Id == "Bus.Master" ? null : BusChannels[Bus.Mixer.OutputBusRef];
            Structure.Add(new XElement("Track",
                new XAttribute("contentType", "audio"),
                new XAttribute("loaded", "true"),
                new XAttribute("id", TrackId),
                new XAttribute("name", Bus.Name),
                GetChannel(Bus.Id, Bus.Mixer, Role, BusChannels[Bus.Id], Destination, ParameterIds, BusChannels, Ids)));
        }

        return Structure;
    }

    private static XElement GetChannel(
        string OwnerId,
        MixerChannel Mixer,
        string Role,
        string ChannelId,
        string? Destination,
        Dictionary<string, string> ParameterIds,
        IReadOnlyDictionary<string, string> BusChannels,
        IdAllocator Ids)
    {
        var Channel = new XElement("Channel",
            new XAttribute("audioChannels", 2),
            new XAttribute("role", Role),
            new XAttribute("solo", "false"),
            new XAttribute("id", ChannelId));
        if (Destination is not null)
        {
            Channel.Add(new XAttribute("destination", Destination));
        }

        Channel.Add(new XElement("Mute", new XAttribute("value", "false"), new XAttribute("id", Ids.Next()), new XAttribute("name", "Mute")));
        var PanId = Ids.Next();
        var VolumeId = Ids.Next();
        ParameterIds[$"{OwnerId}/Mixer/Pan"] = PanId;
        ParameterIds[$"{OwnerId}/Mixer/VolumeDb"] = VolumeId;
        Channel.Add(new XElement("Pan",
            new XAttribute("min", 0), new XAttribute("max", 1), new XAttribute("unit", "normalized"),
            new XAttribute("value", Format((Mixer.Pan + 1) / 2)), new XAttribute("id", PanId), new XAttribute("name", "Pan")));
        if (Mixer.Sends.Count > 0)
        {
            Channel.Add(new XElement("Sends", Mixer.Sends.Select(Send =>
                new XElement("Send",
                    new XAttribute("destination", BusChannels[Send.BusRef]),
                    new XAttribute("type", Send.Position == "PreFader" ? "pre" : "post"),
                    new XAttribute("id", Ids.Next()),
                    new XElement("Volume",
                        new XAttribute("min", 0), new XAttribute("max", 2), new XAttribute("unit", "linear"),
                        new XAttribute("value", Format(ToLinear(Send.LevelDb))), new XAttribute("id", Ids.Next()), new XAttribute("name", "Volume"))))));
        }

        Channel.Add(new XElement("Volume",
            new XAttribute("min", 0), new XAttribute("max", 2), new XAttribute("unit", "linear"),
            new XAttribute("value", Format(ToLinear(Mixer.VolumeDb))), new XAttribute("id", VolumeId), new XAttribute("name", "Volume")));
        return Channel;
    }

    private static XElement GetArrangement(
        ProjectDocument Project,
        RenderPlan Plan,
        IReadOnlyDictionary<string, MediaFile> Media,
        IReadOnlyDictionary<string, string> TrackIds,
        IReadOnlyDictionary<string, string> ParameterIds,
        string TempoParameterId,
        string MeterParameterId,
        IdAllocator Ids,
        LossCollector Losses)
    {
        var RootLanes = new XElement("Lanes", new XAttribute("timeUnit", "beats"), new XAttribute("id", Ids.Next()));
        foreach (var Track in Project.Tracks)
        {
            var PlanTrack = Plan.Tracks.Single(Item => Item.Id == Track.Id);
            var TrackLanes = new XElement("Lanes", new XAttribute("track", TrackIds[Track.Id]), new XAttribute("id", Ids.Next()));
            if (Track.Kind == "Audio")
            {
                TrackLanes.Add(new XAttribute("timeUnit", "seconds"));
                TrackLanes.Add(GetAudioClips(Track, PlanTrack, Plan, Media, Ids, Losses));
            }
            else
            {
                TrackLanes.Add(new XAttribute("timeUnit", "beats"));
                TrackLanes.Add(new XElement("Notes", new XAttribute("timeUnit", "beats"), new XAttribute("id", Ids.Next()),
                    PlanTrack.Notes.Select(Note => new XElement("Note",
                        new XAttribute("time", Format(Note.StartTick / (double)Plan.PulsesPerQuarter)),
                        new XAttribute("duration", Format(Note.DurationTicks / (double)Plan.PulsesPerQuarter)),
                        new XAttribute("channel", Track.Kind == "Drums" ? 9 : 0),
                        new XAttribute("key", Note.MidiNote),
                        new XAttribute("vel", Format(Note.Velocity / 127d))))));
            }

            RootLanes.Add(TrackLanes);
        }

        foreach (var Automation in Project.Automation)
        {
            if (!ParameterIds.TryGetValue(Automation.Target, out var ParameterId))
            {
                Losses.Add("DAWPROJECT_AUTOMATION_OMITTED", "Omitted", Automation.Id, $"Automation target '{Automation.Target}' was not exported.");
                continue;
            }

            var PlanAutomation = Plan.Automation.Single(Item => Item.Id == Automation.Id);
            var IsPan = Automation.Target.EndsWith("/Pan", StringComparison.Ordinal);
            RootLanes.Add(new XElement("Points",
                new XAttribute("timeUnit", "seconds"),
                new XAttribute("unit", IsPan ? "normalized" : "linear"),
                new XAttribute("id", Ids.Next()),
                new XElement("Target", new XAttribute("parameter", ParameterId)),
                PlanAutomation.Points.Select(Point => new XElement("RealPoint",
                    new XAttribute("time", Format(Point.Sample / (double)Plan.SampleRate)),
                    new XAttribute("value", Format(IsPan ? (Point.Value + 1) / 2 : ToLinear(Point.Value))),
                    new XAttribute("interpolation", Automation.Interpolation == "Step" ? "hold" : "linear")))));
        }

        var Calculator = new MusicalPositionCalculator(Project.MeterMap, Project.TimeBase.PulsesPerQuarter);
        var Markers = Project.Arrangement.Sections
            .Select(Item => new { Time = ToBeats(Calculator.ToQuarter(Item.At)), Name = Item.Name })
            .Concat(Project.Arrangement.Markers.Select(Item => new { Time = ToBeats(Calculator.ToQuarter(Item.At)), Name = Item.Name }))
            .OrderBy(Item => Item.Time)
            .ThenBy(Item => Item.Name, StringComparer.Ordinal)
            .ToArray();
        var Arrangement = new XElement("Arrangement", new XAttribute("id", Ids.Next()), RootLanes);
        if (Markers.Length > 0)
        {
            Arrangement.Add(new XElement("Markers", new XAttribute("timeUnit", "beats"), new XAttribute("id", Ids.Next()),
                Markers.Select(Item => new XElement("Marker", new XAttribute("time", Format(Item.Time)), new XAttribute("name", Item.Name)))));
        }

        AddTransportAutomation(Arrangement, Plan, TempoParameterId, MeterParameterId, Ids);
        return Arrangement;
    }

    private static XElement GetAudioClips(
        Track Track,
        CompiledTrack PlanTrack,
        RenderPlan Plan,
        IReadOnlyDictionary<string, MediaFile> Media,
        IdAllocator Ids,
        LossCollector Losses)
    {
        var Clips = new XElement("Clips", new XAttribute("timeUnit", "seconds"), new XAttribute("id", Ids.Next()));
        foreach (var Clip in PlanTrack.AudioClips)
        {
            var SourceClip = Track.AudioClips.Single(Item => Item.Id == Clip.Id);
            var Item = Media[Clip.AssetRef];
            using var Audio = new WavBlockSource(Item.FullPath);
            var SourceDurationFrames = Math.Min(SourceClip.DurationSamples ?? checked((int)Math.Min(int.MaxValue, Audio.Length - SourceClip.SourceOffsetSamples)), Audio.Length - SourceClip.SourceOffsetSamples);
            var DurationSeconds = SourceDurationFrames / (double)Audio.SampleRate;
            var FadeIn = SourceClip.FadeInSamples / (double)Audio.SampleRate;
            var FadeOut = SourceClip.FadeOutSamples / (double)Audio.SampleRate;
            Clips.Add(new XElement("Clip",
                new XAttribute("time", Format(Clip.StartSample / (double)Plan.SampleRate)),
                new XAttribute("duration", Format(DurationSeconds)),
                new XAttribute("contentTimeUnit", "seconds"),
                new XAttribute("playStart", Format(SourceClip.SourceOffsetSamples / (double)Audio.SampleRate)),
                new XAttribute("fadeTimeUnit", "seconds"),
                new XAttribute("fadeInTime", Format(FadeIn)),
                new XAttribute("fadeOutTime", Format(FadeOut)),
                new XAttribute("name", Clip.Id),
                new XElement("Audio",
                    new XAttribute("timeUnit", "seconds"),
                    new XAttribute("channels", Audio.Channels),
                    new XAttribute("sampleRate", Audio.SampleRate),
                    new XAttribute("duration", Format(Audio.Length / (double)Audio.SampleRate)),
                    new XAttribute("id", Ids.Next()),
                    new XElement("File", new XAttribute("path", Item.ArchivePath)))));
            Losses.Add("DAWPROJECT_AUDIO_GAIN_OMITTED", "Omitted", "Project", "Per-clip gain is not represented by this initial DAWproject exporter.", SourceClip.GainDb == 0 ? 0 : 1);
        }

        return Clips;
    }

    private static void AddTransportAutomation(XElement Arrangement, RenderPlan Plan, string TempoParameterId, string MeterParameterId, IdAllocator Ids)
    {
        if (Plan.TempoMap.Count > 1)
        {
            Arrangement.Add(new XElement("TempoAutomation",
                new XAttribute("timeUnit", "beats"),
                new XAttribute("unit", "bpm"),
                new XAttribute("id", Ids.Next()),
                new XElement("Target", new XAttribute("parameter", TempoParameterId)),
                Plan.TempoMap.Select(Item => new XElement("RealPoint",
                    new XAttribute("time", Format(Item.Tick / (double)Plan.PulsesPerQuarter)),
                    new XAttribute("value", Format(Item.Bpm)),
                    new XAttribute("interpolation", "hold")))));
        }

        if (Plan.MeterMap.Count > 1)
        {
            Arrangement.Add(new XElement("TimeSignatureAutomation",
                new XAttribute("timeUnit", "beats"),
                new XAttribute("id", Ids.Next()),
                new XElement("Target", new XAttribute("parameter", MeterParameterId)),
                Plan.MeterMap.Select(Item => new XElement("TimeSignaturePoint",
                    new XAttribute("time", Format(Item.Tick / (double)Plan.PulsesPerQuarter)),
                    new XAttribute("numerator", Item.Numerator),
                    new XAttribute("denominator", Item.Denominator)))));
        }
    }

    private static IReadOnlyDictionary<string, MediaFile> GetMedia(ProjectDocument Project, WorkspaceFileSystem FileSystem, LossCollector Losses)
    {
        var UsedIds = Project.Tracks.SelectMany(Item => Item.AudioClips).Select(Item => Item.AssetRef).Distinct(StringComparer.Ordinal).ToArray();
        var Assets = Project.Assets.ToDictionary(Item => Item.Id, StringComparer.Ordinal);
        var Result = new Dictionary<string, MediaFile>(StringComparer.Ordinal);
        foreach (var AssetId in UsedIds)
        {
            var Asset = Assets[AssetId];
            var FullPath = FileSystem.ResolveExistingFile(Asset.Path);
            var Hash = FileHash.GetSha256(FullPath);
            if (!string.IsNullOrWhiteSpace(Asset.Sha256) && !string.Equals(Asset.Sha256, Hash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Audio asset '{Asset.Id}' does not match its declared SHA-256 hash.");
            }

            FileSystem.RevalidateExistingFile(FullPath);
            var SafeName = string.Concat(Asset.Id.Select(Character => char.IsLetterOrDigit(Character) || Character is '.' or '-' or '_' ? Character : '_'));
            Result.Add(AssetId, new MediaFile(FullPath, $"audio/{SafeName}.{Hash[..12]}{Path.GetExtension(FullPath).ToLowerInvariant()}", Hash));
        }

        Losses.Add("DAWPROJECT_UNUSED_ASSETS_OMITTED", "Omitted", "Project", "Assets not used by arranged audio clips are not embedded.", Project.Assets.Count - UsedIds.Length);
        return Result;
    }

    private static LossCollector GetBaseLosses(ProjectDocument Project, RenderPlan Plan)
    {
        var Losses = new LossCollector();
        Losses.Add("DAWPROJECT_PATTERNS_FLATTENED", "Flattened", "Project", "Reusable pattern clips and repetitions are flattened into explicit notes.", Project.Tracks.Sum(Item => Item.Clips.Count));
        Losses.Add("DAWPROJECT_RENDERER_OMITTED", "Omitted", "Project", "FluidSynth, BuiltinSynth, and LayeredSampler bindings have no portable DAW device state.", Project.RenderProfiles.SelectMany(Item => Item.Bindings).Count());
        Losses.Add("DAWPROJECT_EFFECTS_OMITTED", "Omitted", "Project", "MusicMCP built-in insert effects are not mapped to DAWproject generic devices in this slice.", Project.Tracks.Sum(Item => Item.Mixer.Inserts.Count) + Project.Buses.Sum(Item => Item.Mixer.Inserts.Count));
        Losses.Add("DAWPROJECT_ARTICULATIONS_OMITTED", "Omitted", "Project", "Logical articulations remain in MusicMCP but are not encoded into DAWproject note expressions.", Plan.Tracks.SelectMany(Item => Item.Notes).Count(Item => Item.Articulation != "Default"));
        Losses.Add("DAWPROJECT_SECTIONS_AS_MARKERS", "Approximated", "Project", "Section starts are exported as markers; section extents and IDs are not preserved.", Project.Arrangement.Sections.Count);
        return Losses;
    }

    private static byte[] GetXmlBytes(XDocument Document)
    {
        using var Stream = new MemoryStream();
        var Settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            Indent = true,
            NewLineChars = "\n",
            NewLineHandling = NewLineHandling.Replace,
            OmitXmlDeclaration = false,
        };
        using (var Writer = XmlWriter.Create(Stream, Settings))
        {
            Document.Save(Writer);
        }

        return Stream.ToArray();
    }

    private static double ToLinear(double Decibels) => Math.Pow(10, Decibels / 20);

    private static double ToBeats(Rational Quarter) => Quarter.Numerator / (double)Quarter.Denominator;

    private static string Format(double Value) => Value.ToString("0.#########", CultureInfo.InvariantCulture);

    private sealed class IdAllocator
    {
        private int Value;

        public string Next() => $"id{Value++}";
    }

    private sealed record MediaFile(string FullPath, string ArchivePath, string Sha256);

    private abstract record ArchiveSource
    {
        public abstract void CopyTo(Stream Destination);
    }

    private sealed record BytesArchiveSource(byte[] Bytes) : ArchiveSource
    {
        public override void CopyTo(Stream Destination) => Destination.Write(Bytes);
    }

    private sealed record FileArchiveSource(string Path, string ExpectedSha256) : ArchiveSource
    {
        public override void CopyTo(Stream Destination)
        {
            using var Source = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
            using var Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var Buffer = new byte[128 * 1024];
            int Read;
            while ((Read = Source.Read(Buffer, 0, Buffer.Length)) > 0)
            {
                Destination.Write(Buffer, 0, Read);
                Hash.AppendData(Buffer, 0, Read);
            }

            var Actual = Convert.ToHexStringLower(Hash.GetHashAndReset());
            if (!string.Equals(Actual, ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException($"Audio asset '{Path}' changed while it was being packaged; retry against stable assets.");
            }
        }
    }
}
