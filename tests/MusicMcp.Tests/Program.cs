using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using System.IO.Compression;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using Melanchall.DryWetMidi.Core;
using MusicMcp.Analysis;
using MusicMcp.Application;
using MusicMcp.Audio;
using MusicMcp.Compiler;
using MusicMcp.Composition;
using MusicMcp.Domain;
using MusicMcp.IO;
using MusicMcp.Interchange;
using MusicMcp.Midi;
using MusicMcp.ProjectModel;
using MusicMcp.PluginProtocol;
using MusicMcp.Renderers.Samples;
using MusicMcp.Renderers.Builtin;
using MusicMcp.Renderers.LayeredSampler;
using MusicMcp.Renderers.Abstractions;
using MusicMcp.Renderers.Wavetable;
using MusicMcp.Validation;

namespace MusicMcp.Tests;

public static class Program
{
    public static int Main()
    {
        var Tests = new (string Name, Action Run)[]
        {
            ("Rational arithmetic is exact", TestRational),
            ("Duplicate JSON keys are rejected", TestDuplicateKeys),
            ("Composition hashes ignore formatting and timestamps", TestCompositionHash),
            ("Missing references produce diagnostics", TestValidation),
            ("Patterns compile across a tempo change", TestCompilation),
            ("Chord voicing is explicit, deterministic, and voice-led", TestChordVoicing),
            ("Pattern transforms are selected, quantized, seeded, and repeatable", TestPatternTransforms),
            ("Beat writing materializes deterministic swing, ratchets, probability, and expression", TestBeatProduction),
            ("MIDI export preserves phase-one events", TestMidiExport),
            ("MIDI inspection and pattern import preserve supported notes", TestMidiImport),
            ("Schema 0.2 validates native synth bindings without assets", TestBuiltinSynthValidation),
            ("Built-in synth is block-size independent and releases notes", TestBuiltinSynth),
            ("Built-in synth renders through the complete adapter pipeline", TestBuiltinRenderPipeline),
            ("Layered sampler maps articulations, velocities, round robins, loops, and chokes", TestLayeredSampler),
            ("Band-limited resampling suppresses aliases and preserves DC", TestBandLimitedResampler),
            ("Wavetable synth is validated, audible, and block-size deterministic", TestWavetableSynth),
            ("Instrument cache serializes misses and invalidates renderer and assets", TestInstrumentCache),
            ("WAV and mixer outputs are deterministic", TestAudio),
            ("Phase-two drums, audio, routing, automation, and sections compile", TestPhaseTwoCompilation),
            ("Sample clips resample and place deterministically", TestSampleRenderer),
            ("Mixer buses, effects, and automation stay aligned", TestMixerGraph),
            ("Streaming mixer is block-size deterministic and keeps outputs aligned", TestStreamingMixer),
            ("PCM dither is deterministic and seeded", TestPcmDither),
            ("Audio analysis reports bounded objective metrics", TestAnalysis),
            ("Long-form resource estimates are independent of song duration", TestResourceEstimate),
            ("Sampler authoring inspects WAVs, generates zones, and safely imports SFZ", TestSamplerAuthoring),
            ("MusicXML and DAWproject exports are deterministic and report conversion loss", TestInterchangeExport),
            ("MusicXML and DAWproject imports are bounded, deterministic, and explicit about loss", TestInterchangeImport),
            ("Plugin discovery is isolated, hash-pinned, and non-loading", TestPluginInspection),
            ("Plugin event protocol is canonical and round-trips", TestPluginEventProtocol),
            ("Schema 0.5 plugin bindings and package fingerprints are deterministic", TestPluginBindingSchema),
            ("CLAP scan enumerates deterministic identities and requires exact approval", TestClapScan),
            ("Agent mutations are atomic, revisioned, and workspace-contained", TestAgentMutations),
            ("Workspace containment rejects reparse-point escapes", TestReparseBoundary),
        };
        var Failures = 0;
        foreach (var Test in Tests)
        {
            try
            {
                Test.Run();
                Console.WriteLine($"[MusicMcp:Tests] PASS {Test.Name}");
            }
            catch (Exception Exception)
            {
                Failures++;
                Console.Error.WriteLine($"[MusicMcp:Tests] FAIL {Test.Name}: {Exception.Message}");
            }
        }

        Console.WriteLine($"[MusicMcp:Tests] {Tests.Length - Failures}/{Tests.Length} tests passed.");
        return Failures == 0 ? 0 : 1;
    }

    private static void TestRational()
    {
        Equal(new Rational(3, 2), Rational.Parse("1/2") + Rational.One);
        Equal("3/2", new Rational(6, 4).ToString());
        Equal(1440L, (Rational.Parse("3/2") * 960).RoundToInt64());
    }

    private static void TestDuplicateKeys()
    {
        var Loader = new ProjectLoader();
        Throws<System.Text.Json.JsonException>(() => Loader.Load(Encoding.UTF8.GetBytes("{\"SchemaVersion\":\"0.1.0\",\"SchemaVersion\":\"0.1.0\"}")));
    }

    private static void TestCompositionHash()
    {
        var Loader = new ProjectLoader();
        var Project = LoadFixture();
        var First = Loader.GetCompositionHash(Project);
        var Reformatted = Loader.Load(Encoding.UTF8.GetBytes(Loader.Format(Project)));
        var Second = Loader.GetCompositionHash(Reformatted);
        var Timestamped = Project with { Metadata = Project.Metadata with { ModifiedAtUtc = "2099-01-01T00:00:00Z" } };
        Equal(First, Second);
        Equal(First, Loader.GetCompositionHash(Timestamped));
    }

    private static void TestValidation()
    {
        var Project = LoadFixture();
        var Broken = Project with
        {
            Tracks = [Project.Tracks[0] with { InstrumentRef = "Palette.Missing" }],
        };
        var Result = new ProjectValidator().Validate(Broken);
        True(!Result.IsValid, "Broken project unexpectedly validated.");
        True(Result.Diagnostics.Any(Item => Item.Code == "MUSIC_REFERENCE_MISSING"), "Missing-reference diagnostic was not returned.");
    }

    private static void TestCompilation()
    {
        var Plan = GetPlan();
        Equal(2, Plan.Tracks.Count);
        Equal(16, Plan.Tracks.Single(Item => Item.Id == "Track.Keys").Notes.Count);
        Equal(16, Plan.Tracks.Single(Item => Item.Id == "Track.Bass").Notes.Count);
        Equal(2, Plan.TempoMap.Count);
        var BarFiveNote = Plan.Tracks.Single(Item => Item.Id == "Track.Keys").Notes.First(Item => Item.StartTick >= 16 * 960);
        Equal(16 * 960L, BarFiveNote.StartTick);
        True(BarFiveNote.StartSample > 0, "Tempo timeline did not produce a sample position.");
    }

    private static void TestBeatProduction()
    {
        var Materializer = new BeatMaterializer();
        var Options = new BeatMaterializeOptions(
            "Project.Beats",
            "Pattern.Main",
            "4",
            960,
            "1/4",
            [
                new BeatLaneInput("Kick", "x---"),
                new BeatLaneInput("Snare", "----X-------X---"),
                new BeatLaneInput("ClosedHat", "xxxxxxxxxxxxxxxx", VelocityCycle: [84, 61, 76, 58], Overrides:
                [
                    new BeatStepOverride(14, RatchetCount: 3, GainDb: -2, Pan: 0.12, TuneCents: 75, SampleStartOffsetSamples: 9, DecayMs: 45),
                ]),
            ],
            SwingPercent: 58,
            Seed: 1842,
            IdPrefix: "Beat.Test");
        var First = Materializer.Materialize(Options);
        var Second = Materializer.Materialize(Options);
        Equal(24, First.Hits.Count);
        True(First.Hits.SequenceEqual(Second.Hits), "Identical beat requests produced different explicit hits.");
        Equal("139/480", First.Hits.Single(Item => Item.Id == "Beat.Test.2.ClosedHat.0001.R0").OffsetQ);
        var Expressive = First.Hits.Where(Item => Item.Id.StartsWith("Beat.Test.2.ClosedHat.0014.", StringComparison.Ordinal)).ToArray();
        Equal(3, Expressive.Length);
        True(Expressive.All(Item => Item.GainDb == -2 && Item.Pan == 0.12 && Item.TuneCents == 75 && Item.SampleStartOffsetSamples == 9 && Item.DecayMs == 45), "Ratchet hits lost per-hit expression.");

        var ProbabilityOverrides = Enumerable.Range(0, 16).Select(Item => new BeatStepOverride(Item, Probability: 0.5)).ToArray();
        var ProbabilityOptions = Options with
        {
            Lanes = [new BeatLaneInput("Perc", "xxxxxxxxxxxxxxxx", Overrides: ProbabilityOverrides)],
            Seed = 77,
        };
        var ProbabilityFirst = Materializer.Materialize(ProbabilityOptions);
        var ProbabilitySecond = Materializer.Materialize(ProbabilityOptions);
        True(ProbabilityFirst.Hits.SequenceEqual(ProbabilitySecond.Hits), "Seeded probability rerolled an identical beat request.");
        Equal(16, ProbabilityFirst.Hits.Count + ProbabilityFirst.OmittedByProbability.Count);
        Throws<ArgumentOutOfRangeException>(() => Materializer.Materialize(Options with
        {
            Lanes = [new BeatLaneInput("Hat", "x", Overrides: [new BeatStepOverride(0, RatchetCount: 7)])],
        }));

        var SamplerProject = GetSamplerProject();
        var ExpressivePatterns = SamplerProject.Patterns.Select(Pattern => Pattern.Id == "Pattern.Hats"
            ? Pattern with
            {
                DrumHits = Pattern.DrumHits.Select((Hit, Index) => Index == 0
                    ? Hit with { GainDb = -6, Pan = -0.4, TuneCents = 120, SampleStartOffsetSamples = 11, DecayMs = 30 }
                    : Hit).ToArray(),
            }
            : Pattern).ToArray();
        var ExpressiveProject = SamplerProject with { Patterns = ExpressivePatterns };
        var Validator = new ProjectValidator();
        True(Validator.Validate(ExpressiveProject).IsValid, "Schema 0.4 LayeredSampler expression did not validate.");
        var OldSchema = ExpressiveProject with { SchemaVersion = "0.3.0" };
        True(Validator.Validate(OldSchema).Diagnostics.Any(Item => Item.Code == "MUSIC_SCHEMA_VERSION"), "Schema 0.3 accepted non-default hit expression.");
        var Plan = new ProjectCompiler(Validator).Compile(ExpressiveProject, "Profile.Preview");
        var Compiled = Plan.Tracks.Single(Item => Item.Id == "Track.Hats").Notes.OrderBy(Item => Item.StartSample).First();
        Equal(CompiledEventKind.Drum, Compiled.EventKind);
        Equal("OpenHat", Compiled.LogicalSound!);
        Equal(-6d, Compiled.Performance.GainDb);
        Equal(11L, Compiled.Performance.SampleStartOffsetSamples);
    }

    private static void TestMidiExport()
    {
        var TemporaryDirectory = GetTemporaryDirectory();
        try
        {
            var Path = System.IO.Path.Combine(TemporaryDirectory, "Song.mid");
            var Plan = GetPlan();
            new MidiExporter().WriteSong(Plan, Path);
            var File = MidiFile.Read(Path);
            var Chunks = File.Chunks.OfType<TrackChunk>().ToArray();
            var Events = Chunks.SelectMany(Item => Item.Events).ToArray();
            Equal(32, Events.OfType<NoteOnEvent>().Count(Item => (byte)Item.Velocity > 0));
            Equal(2, Events.OfType<SetTempoEvent>().Count());
            Equal(1, Events.OfType<TimeSignatureEvent>().Count());
            var ExportedNotes = ReadMidiNotes(Chunks.Skip(1)).OrderBy(Item => Item.StartTick).ThenBy(Item => Item.MidiNote).ThenBy(Item => Item.Velocity).ToArray();
            var PlannedNotes = Plan.Tracks.SelectMany(Item => Item.Notes)
                .Select(Item => new MidiNoteSnapshot(Item.MidiNote, Item.Velocity, Item.StartTick, Item.DurationTicks))
                .OrderBy(Item => Item.StartTick).ThenBy(Item => Item.MidiNote).ThenBy(Item => Item.Velocity).ToArray();
            Equal(PlannedNotes.Length, ExportedNotes.Length);
            for (var Index = 0; Index < PlannedNotes.Length; Index++)
            {
                Equal(PlannedNotes[Index], ExportedNotes[Index]);
            }
        }
        finally
        {
            Directory.Delete(TemporaryDirectory, true);
        }
    }

    private static void TestChordVoicing()
    {
        var Chords = new[]
        {
            new ChordInput("Chord.1", "Cmaj7", "0", "1", 84),
            new ChordInput("Chord.2", "Am7", "1", "1", 82),
            new ChordInput("Chord.3", "Dm7", "2", "1", 80),
            new ChordInput("Chord.4", "G7", "3", "1", 86),
        };
        var Options = new ChordVoicingOptions(48, 76, 4, 0, "Close", true);
        var First = new ChordVoicer().Materialize(Chords, Options);
        var Second = new ChordVoicer().Materialize(Chords, Options);
        Equal(16, First.Notes.Count);
        for (var Index = 0; Index < First.Notes.Count; Index++)
        {
            Equal(First.Notes[Index], Second.Notes[Index]);
            True(Pitch.ParseMidiNote(First.Notes[Index].Pitch) is >= 48 and <= 76, "Voiced note escaped the requested range.");
        }

        var Slash = new ChordVoicer().Materialize([new ChordInput("Slash", "Cmaj7/E", "0", "1")], Options);
        Equal(4, Pitch.ParseMidiNote(Slash.Notes[0].Pitch) % 12);
        Throws<FormatException>(() => new ChordVoicer().Materialize([new ChordInput("Bad", "C13alt", "0", "1")], Options));
    }

    private static void TestPatternTransforms()
    {
        var Pattern = new Pattern
        {
            Id = "Pattern.Transform",
            LengthQ = "4",
            NoteEvents =
            [
                new MusicMcp.Domain.NoteEvent { Id = "Note.A", Pitch = "C4", OffsetQ = "1/9", DurationQ = "1/2", Velocity = 80 },
                new MusicMcp.Domain.NoteEvent { Id = "Note.B", Pitch = "E4", OffsetQ = "3", DurationQ = "1/2", Velocity = 90 },
            ],
            DrumHits = [new DrumHit { Id = "Hit.A", Sound = "Kick", OffsetQ = "5/9", Velocity = 100 }],
        };
        var Options = new PatternTransformOptions(
            TransposeSemitones: 2,
            VelocityScale: 0.9,
            StartQ: "0",
            EndQ: "2",
            QuantizeGridQ: "1/4",
            InvertAroundPitch: "C4",
            HumanizeTicks: 3,
            HumanizeVelocity: 4,
            Seed: 73,
            RepeatCount: 2,
            RepeatEveryQ: "4",
            ExtendPattern: true);
        var First = new PatternTransformer().Transform(Pattern, 960, Options);
        var Second = new PatternTransformer().Transform(Pattern, 960, Options);
        Equal(1, First.AffectedNotes);
        Equal(1, First.AffectedDrumHits);
        Equal(2, First.CreatedEvents);
        Equal("E4", First.Pattern.NoteEvents.Single(Item => Item.Id == "Note.B").Pitch);
        Equal(First.Pattern.LengthQ, Second.Pattern.LengthQ);
        Equal(First.Pattern.NoteEvents.Count, Second.Pattern.NoteEvents.Count);
        for (var Index = 0; Index < First.Pattern.NoteEvents.Count; Index++)
        {
            Equal(First.Pattern.NoteEvents[Index], Second.Pattern.NoteEvents[Index]);
        }

        True(Rational.Parse(First.Pattern.LengthQ) > Rational.Parse(Pattern.LengthQ), "Repeating selected events did not extend the pattern.");
    }

    private static void TestMidiImport()
    {
        var TemporaryDirectory = GetTemporaryDirectory();
        try
        {
            var Path = System.IO.Path.Combine(TemporaryDirectory, "RoundTrip.mid");
            var Plan = GetPlan();
            new MidiExporter().WriteSong(Plan, Path);
            var Importer = new MidiImporter();
            var Inspection = Importer.Inspect(Path);
            Equal(960, Inspection.PulsesPerQuarter);
            Equal(32, Inspection.NoteCount);
            Equal(2, Inspection.Tracks.Count);
            var Source = Inspection.Tracks.OrderBy(Item => Item.TrackIndex).ThenBy(Item => Item.Channel).First();
            var Imported = Importer.ImportNotes(Path, Source.TrackIndex, Source.Channel, "Imported.First");
            var Planned = Plan.Tracks.Where(Item => Item.Binding is not null).First().Notes.OrderBy(Item => Item.StartTick).ThenBy(Item => Item.MidiNote).ToArray();
            Equal(Planned.Length, Imported.Notes.Count);
            for (var Index = 0; Index < Planned.Length; Index++)
            {
                Equal(Planned[Index].MidiNote, Pitch.ParseMidiNote(Imported.Notes[Index].Pitch));
                Equal(new Rational(Planned[Index].StartTick, Plan.PulsesPerQuarter).ToString(), Imported.Notes[Index].OffsetQ);
                Equal(new Rational(Planned[Index].DurationTicks, Plan.PulsesPerQuarter).ToString(), Imported.Notes[Index].DurationQ);
                Equal(Planned[Index].Velocity, Imported.Notes[Index].Velocity);
            }

            Throws<ArgumentException>(() => Importer.ImportNotes(Path));
        }
        finally
        {
            Directory.Delete(TemporaryDirectory, true);
        }
    }

    private static void TestAudio()
    {
        var TemporaryDirectory = GetTemporaryDirectory();
        try
        {
            var First = new FloatStereoBuffer(48_000, [0.25f, -0.25f, 0.5f], [0.25f, -0.25f, 0.5f]);
            var Second = new FloatStereoBuffer(48_000, [0.1f, 0.2f], [0.1f, 0.2f]);
            var Mix = new StereoMixer().Mix([
                new TrackAudio("A", First, 0, 0),
                new TrackAudio("B", Second, -6, -0.5),
            ]);
            for (var Index = 0; Index < Mix.Master.Length; Index++)
            {
                var SumLeft = Mix.Stems.Values.Sum(Item => Item.Left[Index]);
                var SumRight = Mix.Stems.Values.Sum(Item => Item.Right[Index]);
                Near(SumLeft, Mix.Master.Left[Index], 1e-7f);
                Near(SumRight, Mix.Master.Right[Index], 1e-7f);
            }

            var Path = System.IO.Path.Combine(TemporaryDirectory, "RoundTrip.wav");
            WavFile.WriteFloat32(Path, Mix.Master);
            var Read = WavFile.Read(Path);
            Equal(Mix.Master.SampleRate, Read.SampleRate);
            Equal(Mix.Master.Length, Read.Length);
            for (var Index = 0; Index < Read.Length; Index++)
            {
                Near(Mix.Master.Left[Index], Read.Left[Index], 0);
                Near(Mix.Master.Right[Index], Read.Right[Index], 0);
            }
        }
        finally
        {
            Directory.Delete(TemporaryDirectory, true);
        }
    }

    private static void TestBuiltinSynthValidation()
    {
        var Loader = new ProjectLoader();
        var Project = Loader.Load(GetFixturePath("BuiltinSynth"));
        Equal("0.2.0", Project.SchemaVersion);
        Equal("c04b1fd2658e94c4d7cefa80425cb8b0bc6324ed1389cf8f7d8f989e11547e58", Loader.GetCompositionHash(Project));
        var Validation = new ProjectValidator().Validate(Project, GetFixturePath("BuiltinSynth"), true, "Profile.Preview");
        True(Validation.IsValid, string.Join("; ", Validation.Diagnostics.Select(Item => Item.Message)));
        var Binding = Project.RenderProfiles[0].Bindings[0];
        var Broken = Project with
        {
            RenderProfiles = [Project.RenderProfiles[0] with { Bindings = [Binding with { Preset = "Unknown" }] }],
        };
        True(new ProjectValidator().Validate(Broken).Diagnostics.Any(Item => Item.Code == "MUSIC_SYNTH_PRESET_UNSUPPORTED"), "Unknown synth preset was accepted.");

        var Legacy = LoadFixture();
        True(new ProjectValidator().Validate(Legacy).IsValid, "Schema 0.1 compatibility was broken.");
    }

    private static void TestBuiltinSynth()
    {
        var Project = new ProjectLoader().Load(GetFixturePath("BuiltinSynth"));
        var Plan = new ProjectCompiler(new ProjectValidator()).Compile(Project, "Profile.Preview");
        var Renderer = new BuiltinSynthRenderer();
        var Request = new InstrumentRendererSessionRequest(Plan, Path.GetDirectoryName(GetFixturePath("BuiltinSynth"))!, GetTemporaryDirectory(), new Dictionary<string, ProjectAsset>(), new Dictionary<string, string>());
        try
        {
            var First = Render(257);
            var Second = Render(512);
            Equal(First.Left.Length, Second.Left.Length);
            True(First.Left.Any(Item => Math.Abs(Item) > 0.0001f), "Built-in synth produced silence.");
            for (var Index = 0; Index < First.Left.Length; Index++)
            {
                Equal(First.Left[Index], Second.Left[Index]);
                Equal(First.Right[Index], Second.Right[Index]);
            }

            var LastAudible = Array.FindLastIndex(First.Left, Item => Math.Abs(Item) > 0.00001f);
            True(LastAudible > Plan.Tracks.Single(Item => Item.Id == "Track.Pad").LengthSamples, "Synth release did not extend beyond the last held note.");

            FloatStereoBuffer Render(int BlockSize)
            {
                var Session = Renderer.OpenSessionAsync(Request, CancellationToken.None).GetAwaiter().GetResult();
                try
                {
                    var Track = Plan.Tracks.Single(Item => Item.Id == "Track.Pad");
                    var Rendered = Session.OpenTrackAsync(Track, CancellationToken.None).GetAwaiter().GetResult();
                    using var Source = Rendered.Source;
                    var Left = new float[checked((int)Source.Length)];
                    var Right = new float[checked((int)Source.Length)];
                    for (var Start = 0; Start < Left.Length; Start += BlockSize)
                    {
                        var Count = Math.Min(BlockSize, Left.Length - Start);
                        _ = Source.ReadBlock(Start, Left.AsSpan(Start, Count), Right.AsSpan(Start, Count));
                    }

                    return new FloatStereoBuffer(Source.SampleRate, Left, Right);
                }
                finally
                {
                    Session.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
            }
        }
        finally
        {
            Directory.Delete(Request.JobDirectory, true);
        }
    }

    private static void TestBuiltinRenderPipeline()
    {
        var TemporaryDirectory = GetTemporaryDirectory();
        try
        {
            var ProjectPath = System.IO.Path.Combine(TemporaryDirectory, "Project.json");
            File.Copy(GetFixturePath("BuiltinSynth"), ProjectPath);
            var OriginalProjectBytes = File.ReadAllBytes(ProjectPath);
            var Loader = new ProjectLoader();
            var Validator = new ProjectValidator();
            var Compiler = new ProjectCompiler(Validator);
            var Midi = new MidiExporter();
            IInstrumentRenderer[] Renderers = [new BuiltinSynthRenderer()];
            var Service = new RenderService(Loader, Validator, Compiler, Midi, Renderers, new SampleRenderer(), new StreamingMixer(), new AudioAnalyzer(), new FfmpegTool(), new RenderResourceEstimator(), new InstrumentRenderCache());
            var First = Service.RenderAsync(new RenderRequest(ProjectPath, System.IO.Path.Combine(TemporaryDirectory, "First"), "unused"), CancellationToken.None).GetAwaiter().GetResult();
            var Second = Service.RenderAsync(new RenderRequest(ProjectPath, System.IO.Path.Combine(TemporaryDirectory, "Second"), "unused"), CancellationToken.None).GetAwaiter().GetResult();
            Equal(GetHash(First.MasterPath), GetHash(Second.MasterPath));
            Equal(3, Directory.EnumerateFiles(First.OutputDirectory, "Stem.*.wav").Count());
            True(OriginalProjectBytes.SequenceEqual(File.ReadAllBytes(First.SnapshotPath)), "Render snapshot was not an exact copy of the source project bytes.");
            var FirstManifest = JsonSerializer.Deserialize<RenderManifest>(File.ReadAllText(First.ManifestPath)) ?? throw new InvalidDataException("First manifest was empty.");
            var SecondManifest = JsonSerializer.Deserialize<RenderManifest>(File.ReadAllText(Second.ManifestPath)) ?? throw new InvalidDataException("Second manifest was empty.");
            Equal(3, FirstManifest.Cache.Misses);
            Equal(3, SecondManifest.Cache.Hits);
            True(FirstManifest.TrackRenderers.All(Item => Item.RendererImplementationSha256.Length == 64), "Manifest omitted renderer implementation hashes.");
            True(FirstManifest.FluidSynth is null, "Asset-free render unexpectedly invoked FluidSynth.");
            Equal(GetHash(ProjectPath), FirstManifest.Snapshot.Sha256);

            var Project = Loader.Load(ProjectPath);
            var RemixedTracks = Project.Tracks.Select(Item => Item.Id == "Track.Pad"
                ? Item with { Mixer = Item.Mixer with { VolumeDb = Item.Mixer.VolumeDb - 6 } }
                : Item).ToArray();
            File.WriteAllText(ProjectPath, Loader.Format(Project with { Tracks = RemixedTracks }));
            var Remixed = Service.RenderAsync(new RenderRequest(ProjectPath, System.IO.Path.Combine(TemporaryDirectory, "Remixed"), "unused"), CancellationToken.None).GetAwaiter().GetResult();
            var RemixedManifest = JsonSerializer.Deserialize<RenderManifest>(File.ReadAllText(Remixed.ManifestPath)) ?? throw new InvalidDataException("Remix manifest was empty.");
            Equal(3, RemixedManifest.Cache.Hits);
            True(GetHash(First.MasterPath) != GetHash(Remixed.MasterPath), "Mixer-only edit did not change the master.");

            Project = Loader.Load(ProjectPath);
            var ChangedPatterns = Project.Patterns.Select(Item => Item.Id == "Pattern.Lead"
                ? Item with { NoteEvents = Item.NoteEvents.Select((Note, Index) => Index == 0 ? Note with { Velocity = Note.Velocity - 1 } : Note).ToArray() }
                : Item).ToArray();
            File.WriteAllText(ProjectPath, Loader.Format(Project with { Patterns = ChangedPatterns }));
            var NoteEdit = Service.RenderAsync(new RenderRequest(ProjectPath, System.IO.Path.Combine(TemporaryDirectory, "NoteEdit"), "unused"), CancellationToken.None).GetAwaiter().GetResult();
            var NoteManifest = JsonSerializer.Deserialize<RenderManifest>(File.ReadAllText(NoteEdit.ManifestPath)) ?? throw new InvalidDataException("Note-edit manifest was empty.");
            Equal(2, NoteManifest.Cache.Hits);
            Equal(1, NoteManifest.Cache.Misses);

            var Cache = new InstrumentRenderCache();
            var Inspection = Cache.Inspect(TemporaryDirectory);
            Equal(4, Inspection.EntryCount);
            var DryRun = Cache.PruneAsync(TemporaryDirectory, 0, true, CancellationToken.None).GetAwaiter().GetResult();
            Equal(4, DryRun.RemovedEntryCount);
            Equal(4, Cache.Inspect(TemporaryDirectory).EntryCount);
            var Pruned = Cache.PruneAsync(TemporaryDirectory, 0, false, CancellationToken.None).GetAwaiter().GetResult();
            Equal(4, Pruned.RemovedEntryCount);
            Equal(0, Cache.Inspect(TemporaryDirectory).EntryCount);
        }
        finally
        {
            Directory.Delete(TemporaryDirectory, true);
        }
    }

    private static void TestBandLimitedResampler()
    {
        var Dc = BandLimitedResampler.Interpolate(100.375, 2, _ => (0.25f, -0.5f));
        Near(0.25f, (float)Dc.Left, 0.00001f);
        Near(-0.5f, (float)Dc.Right, 0.00001f);
        var Aliased = BandLimitedResampler.Interpolate(100.25, 2, Index => ((Index & 1) == 0 ? 1f : -1f, 0));
        True(Math.Abs(Aliased.Left) < 0.1, "Downsampling did not attenuate an above-Nyquist alternating signal.");
        True(LayeredSamplerDefinition.ParameterRanges.ContainsKey("LoopCrossfadeMs"), "Layered sampler did not expose loop crossfade control.");
    }

    private static void TestWavetableSynth()
    {
        var Loader = new ProjectLoader();
        var Original = Loader.Load(GetFixturePath("BuiltinSynth"));
        var Profile = Original.RenderProfiles[0];
        var Project = Original with { RenderProfiles = [Profile with { Bindings = Profile.Bindings.Select(Item => Item with { Backend = WavetableSynthDefinition.Backend, Preset = "AnalogMorph", Parameters = new Dictionary<string, double> { ["Morph"] = 0.7, ["ReleaseMs"] = 300 } }).ToArray() }] };
        var Validator = new ProjectValidator();
        var Validation = Validator.Validate(Project, GetFixturePath("BuiltinSynth"), true, "Profile.Preview");
        True(Validation.IsValid, $"Wavetable project did not validate: {string.Join("; ", Validation.Diagnostics.Select(Item => Item.Message))}");
        var Plan = new ProjectCompiler(Validator).Compile(Project, "Profile.Preview");
        var Job = GetTemporaryDirectory();
        try
        {
            FloatStereoBuffer RenderTrack(int BlockSize)
            {
                var Renderer = new WavetableSynthRenderer();
                var Session = Renderer.OpenSessionAsync(new InstrumentRendererSessionRequest(Plan, GetRepositoryRoot(), Job, new Dictionary<string, ProjectAsset>(), new Dictionary<string, string>()), CancellationToken.None).GetAwaiter().GetResult();
                try
                {
                    var Rendered = Session.OpenTrackAsync(Plan.Tracks.First(Item => Item.Binding is not null), CancellationToken.None).GetAwaiter().GetResult();
                    using var Source = Rendered.Source;
                    var Left = new float[checked((int)Source.Length)]; var Right = new float[Left.Length];
                    for (var Start = 0; Start < Left.Length; Start += BlockSize)
                    {
                        var Count = Math.Min(BlockSize, Left.Length - Start);
                        _ = Source.ReadBlock(Start, Left.AsSpan(Start, Count), Right.AsSpan(Start, Count));
                    }
                    return new FloatStereoBuffer(Source.SampleRate, Left, Right);
                }
                finally { Session.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            }
            var First = RenderTrack(257); var Second = RenderTrack(512);
            True(First.Left.Any(Item => Math.Abs(Item) > 0.0001f), "Wavetable synth produced silence.");
            Equal(Convert.ToHexStringLower(SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(First.Left.AsSpan()))), Convert.ToHexStringLower(SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(Second.Left.AsSpan()))));
        }
        finally { Directory.Delete(Job, true); }
    }

    private static void TestInstrumentCache()
    {
        var TemporaryDirectory = GetTemporaryDirectory();
        try
        {
            var Plan = GetPlan();
            var Track = Plan.Tracks.First(Item => Item.Binding is not null);
            var Cache = new InstrumentRenderCache();
            var Provenance = new InstrumentRenderProvenance("Test", "Preset", new string('a', 64));
            var Assets = new RendererAssetUse[] { new("Asset.Test", "Asset.bin", new string('b', 64)) };
            var Descriptor = new InstrumentRenderDescriptor(Assets, Provenance);
            var Renderer = new RendererBackendInfo("Test", "1.0", "Strict", new string('c', 64));
            var Request = new InstrumentCacheRequest(Plan, Track, Renderer, Descriptor, TemporaryDirectory, 64, "Use");
            var RenderCount = 0;

            async Task<RenderedInstrumentSource> Render()
            {
                Interlocked.Increment(ref RenderCount);
                await Task.Delay(25);
                return new RenderedInstrumentSource(
                    new BufferBlockSource(new FloatStereoBuffer(Plan.SampleRate, [0.1f, 0.2f, 0.3f], [0.3f, 0.2f, 0.1f])),
                    Assets,
                    Provenance);
            }

            var Concurrent = Task.WhenAll(
                Cache.OpenTrackAsync(Request, Render, CancellationToken.None),
                Cache.OpenTrackAsync(Request, Render, CancellationToken.None)).GetAwaiter().GetResult();
            foreach (var Result in Concurrent)
            {
                Result.Source.Dispose();
            }

            Equal(1, RenderCount);
            Equal(1, Concurrent.Count(Item => Item.Status == "Miss"));
            Equal(1, Concurrent.Count(Item => Item.Status == "Hit"));

            var RendererChanged = Request with { Renderer = Renderer with { ImplementationSha256 = new string('d', 64) } };
            using (var Result = Cache.OpenTrackAsync(RendererChanged, Render, CancellationToken.None).GetAwaiter().GetResult().Source)
            {
            }
            Equal(2, RenderCount);

            var ChangedAssets = new RendererAssetUse[] { new("Asset.Test", "Asset.bin", new string('e', 64)) };
            var AssetChanged = Request with { Descriptor = new InstrumentRenderDescriptor(ChangedAssets, Provenance) };
            RenderedInstrumentSource RenderChangedAsset()
            {
                Interlocked.Increment(ref RenderCount);
                return new RenderedInstrumentSource(
                    new BufferBlockSource(new FloatStereoBuffer(Plan.SampleRate, [0.1f], [0.1f])),
                    ChangedAssets,
                    Provenance);
            }

            using (var Result = Cache.OpenTrackAsync(AssetChanged, () => Task.FromResult(RenderChangedAsset()), CancellationToken.None).GetAwaiter().GetResult().Source)
            {
            }
            Equal(3, RenderCount);
            Equal(3, Cache.Inspect(TemporaryDirectory).EntryCount);
        }
        finally
        {
            Directory.Delete(TemporaryDirectory, true);
        }
    }

    private static void TestLayeredSampler()
    {
        var TemporaryDirectory = GetTemporaryDirectory();
        try
        {
            var AssetDirectory = System.IO.Path.Combine(TemporaryDirectory, "Assets");
            Directory.CreateDirectory(AssetDirectory);
            WriteConstantSample(System.IO.Path.Combine(AssetDirectory, "SoftA.wav"), 0.10f, 12_000);
            WriteConstantSample(System.IO.Path.Combine(AssetDirectory, "SoftB.wav"), 0.20f, 12_000);
            WriteConstantSample(System.IO.Path.Combine(AssetDirectory, "Hard.wav"), 0.35f, 12_000);
            WriteConstantSample(System.IO.Path.Combine(AssetDirectory, "Staccato.wav"), 0.50f, 3_000);
            WriteConstantSample(System.IO.Path.Combine(AssetDirectory, "OpenHat.wav"), 0.25f, 12_000);
            WriteConstantSample(System.IO.Path.Combine(AssetDirectory, "ClosedHat.wav"), -0.40f, 3_000);

            var Project = GetSamplerProject();
            var Loader = new ProjectLoader();
            var ExplicitDefaults = Project with
            {
                Patterns = Project.Patterns.Select(Pattern => Pattern with
                {
                    NoteEvents = Pattern.NoteEvents.Select(Note => Note with { Articulation = Note.Articulation ?? "Default" }).ToArray(),
                    DrumHits = Pattern.DrumHits.Select(Hit => Hit with { Articulation = Hit.Articulation ?? "Default" }).ToArray(),
                }).ToArray(),
            };
            Equal(Loader.GetCompositionHash(Project), Loader.GetCompositionHash(ExplicitDefaults));
            var ProjectPath = System.IO.Path.Combine(TemporaryDirectory, "Project.json");
            File.WriteAllText(ProjectPath, Loader.Format(Project));
            using (JsonDocument.Parse(File.ReadAllText(GetSchemaPath("Project-0.3.schema.json"))))
            using (JsonDocument.Parse(File.ReadAllText(GetSchemaPath("Project-0.4.schema.json"))))
            {
            }

            var Validation = new ProjectValidator().Validate(Project, ProjectPath, true, "Profile.Preview");
            True(Validation.IsValid, string.Join(Environment.NewLine, Validation.Diagnostics.Select(Item => $"{Item.Code}: {Item.Message}")));
            var InvalidZone = Project.RenderProfiles[0].Bindings[0].Sampler!.Zones[0] with { MinimumVelocity = 100, MaximumVelocity = 20 };
            var InvalidBinding = Project.RenderProfiles[0].Bindings[0] with
            {
                Sampler = new SamplerDefinition { Zones = [InvalidZone, .. Project.RenderProfiles[0].Bindings[0].Sampler!.Zones.Skip(1)] },
            };
            var Invalid = Project with { RenderProfiles = [Project.RenderProfiles[0] with { Bindings = [InvalidBinding, Project.RenderProfiles[0].Bindings[1]] }] };
            True(new ProjectValidator().Validate(Invalid).Diagnostics.Any(Item => Item.Code == "MUSIC_SAMPLER_VELOCITY_RANGE"), "Invalid sampler velocity layer was accepted.");
            var UnmappedPatterns = Project.Patterns.Select(Item => Item.Id == "Pattern.Piano"
                ? Item with { NoteEvents = Item.NoteEvents.Select(Note => Note.Id == "Note.Staccato" ? Note with { Articulation = "Pizzicato" } : Note).ToArray() }
                : Item).ToArray();
            True(new ProjectValidator().Validate(Project with { Patterns = UnmappedPatterns }).Diagnostics.Any(Item => Item.Code == "MUSIC_SAMPLER_ZONE_MISSING"), "Unmapped logical articulation was not diagnosed before rendering.");

            var Compiler = new ProjectCompiler(new ProjectValidator());
            var Plan = Compiler.Compile(Project, "Profile.Preview");
            var PianoTrack = Plan.Tracks.Single(Item => Item.Id == "Track.Piano");
            Equal("Staccato", PianoTrack.Notes.Single(Item => Item.Id.EndsWith("Note.Staccato", StringComparison.Ordinal)).Articulation);
            var PianoBinding = PianoTrack.Binding!;
            var VoicePlans = new LayeredSamplerVoicePlanner().Plan(PianoTrack, PianoBinding.Sampler!, Plan.Seed);
            var SoftPlans = VoicePlans.Where(Item => Item.Zone.RoundRobinGroup == "Soft").ToArray();
            Equal(2, SoftPlans.Length);
            True(SoftPlans[0].Zone.Id != SoftPlans[1].Zone.Id, "Round robin did not alternate eligible samples.");
            True(VoicePlans.Any(Item => Item.Zone.Id == "Zone.Hard"), "High velocity did not select the hard layer.");
            True(VoicePlans.Any(Item => Item.Zone.Id == "Zone.Staccato"), "Logical articulation did not select its zone.");

            var Assets = Project.Assets.ToDictionary(Item => Item.Id, StringComparer.Ordinal);
            FloatStereoBuffer RenderTrack(CompiledTrack Track, int BlockSize)
            {
                var Renderer = new LayeredSamplerRenderer(new LayeredSamplerVoicePlanner());
                var Session = Renderer.OpenSessionAsync(new InstrumentRendererSessionRequest(
                    Plan,
                    TemporaryDirectory,
                    System.IO.Path.Combine(TemporaryDirectory, $"Job.{Guid.NewGuid():N}"),
                    Assets,
                    new Dictionary<string, string>()), CancellationToken.None).GetAwaiter().GetResult();
                try
                {
                    _ = Session.DescribeTrack(Track);
                    var Rendered = Session.OpenTrackAsync(Track, CancellationToken.None).GetAwaiter().GetResult();
                    using var Source = Rendered.Source;
                    var Left = new float[checked((int)Source.Length)];
                    var Right = new float[checked((int)Source.Length)];
                    for (var Start = 0; Start < Left.Length; Start += BlockSize)
                    {
                        var Count = Math.Min(BlockSize, Left.Length - Start);
                        _ = Source.ReadBlock(Start, Left.AsSpan(Start, Count), Right.AsSpan(Start, Count));
                    }

                    return new FloatStereoBuffer(Source.SampleRate, Left, Right);
                }
                finally
                {
                    Session.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
            }

            var Piano257 = RenderTrack(PianoTrack, 257);
            var Piano512 = RenderTrack(PianoTrack, 512);
            Equal(Piano257.Length, Piano512.Length);
            for (var Index = 0; Index < Piano257.Length; Index++)
            {
                Equal(Piano257.Left[Index], Piano512.Left[Index]);
                Equal(Piano257.Right[Index], Piano512.Right[Index]);
            }
            True(Piano257.Left.Any(Item => Math.Abs(Item) > 0.01f), "Layered sampler produced silence.");

            var DrumTrack = Plan.Tracks.Single(Item => Item.Id == "Track.Hats");
            var Drums = RenderTrack(DrumTrack, 333);
            var DrumNotes = DrumTrack.Notes.OrderBy(Item => Item.StartSample).ToArray();
            True(Drums.Left[checked((int)DrumNotes[0].StartSample + 10)] > 0, "Open-hat sample did not start.");
            True(Drums.Left[checked((int)DrumNotes[0].StartSample + 10)] > Drums.Right[checked((int)DrumNotes[0].StartSample + 10)], "Per-hit pan was not applied by LayeredSampler.");
            True(Math.Abs(Drums.Left[checked((int)DrumNotes[0].StartSample + 2_000)]) < 0.000001f, "Per-hit decay did not end the sampler voice.");
            True(Drums.Left[checked((int)DrumNotes[1].StartSample + 10)] < 0, "Closed hat did not choke the open hat before playback.");

            IInstrumentRenderer[] Renderers = [new LayeredSamplerRenderer(new LayeredSamplerVoicePlanner())];
            var Service = new RenderService(Loader, new ProjectValidator(), Compiler, new MidiExporter(), Renderers, new SampleRenderer(), new StreamingMixer(), new AudioAnalyzer(), new FfmpegTool(), new RenderResourceEstimator(), new InstrumentRenderCache());
            var First = Service.RenderAsync(new RenderRequest(ProjectPath, System.IO.Path.Combine(TemporaryDirectory, "First"), "unused"), CancellationToken.None).GetAwaiter().GetResult();
            var Second = Service.RenderAsync(new RenderRequest(ProjectPath, System.IO.Path.Combine(TemporaryDirectory, "Second"), "unused"), CancellationToken.None).GetAwaiter().GetResult();
            Equal(GetHash(First.MasterPath), GetHash(Second.MasterPath));
            var FirstManifest = JsonSerializer.Deserialize<RenderManifest>(File.ReadAllText(First.ManifestPath))!;
            var SecondManifest = JsonSerializer.Deserialize<RenderManifest>(File.ReadAllText(Second.ManifestPath))!;
            Equal(2, FirstManifest.Cache.Misses);
            Equal(2, SecondManifest.Cache.Hits);
            True(FirstManifest.TrackRenderers.All(Item => Item.Backend == "LayeredSampler"), "Manifest omitted layered-sampler provenance.");
            Equal(6, FirstManifest.Assets.Count);
        }
        finally
        {
            Directory.Delete(TemporaryDirectory, true);
        }
    }

    private static ProjectDocument GetSamplerProject() => new()
    {
        Schema = "https://musicmcp.local/schema/project-0.4.json",
        SchemaVersion = "0.4.0",
        ProjectId = "Tests.LayeredSampler",
        Metadata = new ProjectMetadata { Title = "Layered sampler test" },
        TempoMap = [new TempoChange { At = new MusicalPosition(), Bpm = 120 }],
        MeterMap = [new MeterChange { At = new MusicalPosition(), Numerator = 4, Denominator = 4 }],
        Palette =
        [
            new PaletteEntry { Id = "Palette.Piano" },
            new PaletteEntry { Id = "Palette.Hats" },
        ],
        Patterns =
        [
            new Pattern
            {
                Id = "Pattern.Piano",
                LengthQ = "4",
                NoteEvents =
                [
                    new MusicMcp.Domain.NoteEvent { Id = "Note.SoftA", Pitch = "C4", OffsetQ = "0", DurationQ = "3/4", Velocity = 60 },
                    new MusicMcp.Domain.NoteEvent { Id = "Note.SoftB", Pitch = "C4", OffsetQ = "1", DurationQ = "3/4", Velocity = 60 },
                    new MusicMcp.Domain.NoteEvent { Id = "Note.Hard", Pitch = "C4", OffsetQ = "2", DurationQ = "3/4", Velocity = 110 },
                    new MusicMcp.Domain.NoteEvent { Id = "Note.Staccato", Pitch = "C4", OffsetQ = "3", DurationQ = "1/4", Velocity = 70, Articulation = "Staccato" },
                ],
            },
            new Pattern
            {
                Id = "Pattern.Hats",
                LengthQ = "1",
                DrumHits =
                [
                    new DrumHit { Id = "Hat.Open", Sound = "OpenHat", OffsetQ = "0", DurationQ = "1/2", GainDb = -2, Pan = -0.25, TuneCents = 100, SampleStartOffsetSamples = 5, DecayMs = 30 },
                    new DrumHit { Id = "Hat.Closed", Sound = "ClosedHat", OffsetQ = "1/4", DurationQ = "1/8" },
                ],
            },
        ],
        Tracks =
        [
            new Track { Id = "Track.Piano", Name = "Piano", Kind = "Instrument", InstrumentRef = "Palette.Piano", Clips = [new PatternClip { Id = "Clip.Piano", PatternRef = "Pattern.Piano", At = new MusicalPosition() }] },
            new Track { Id = "Track.Hats", Name = "Hats", Kind = "Drums", InstrumentRef = "Palette.Hats", Clips = [new PatternClip { Id = "Clip.Hats", PatternRef = "Pattern.Hats", At = new MusicalPosition() }] },
        ],
        Buses = [new Bus { Id = "Bus.Master", Name = "Master" }],
        RenderProfiles =
        [
            new RenderProfile
            {
                Id = "Profile.Preview",
                SampleRate = 48_000,
                BlockSize = 512,
                BitDepth = 32,
                Seed = 781,
                MaximumTailSeconds = 1,
                Bindings =
                [
                    new RenderBinding
                    {
                        PaletteRef = "Palette.Piano",
                        Backend = "LayeredSampler",
                        Parameters = new Dictionary<string, double> { ["AttackMs"] = 2, ["ReleaseMs"] = 80, ["VoiceLimit"] = 16, ["LoopCrossfadeMs"] = 5 },
                        Sampler = new SamplerDefinition
                        {
                            Zones =
                            [
                                new SamplerZone { Id = "Zone.SoftA", AssetRef = "Asset.SoftA", RootPitch = "C4", LowPitch = "C4", HighPitch = "C4", MaximumVelocity = 79, RoundRobinGroup = "Soft", RoundRobinIndex = 0, LoopStartSample = 100, LoopEndSample = 10_000 },
                                new SamplerZone { Id = "Zone.SoftB", AssetRef = "Asset.SoftB", RootPitch = "C4", LowPitch = "C4", HighPitch = "C4", MaximumVelocity = 79, RoundRobinGroup = "Soft", RoundRobinIndex = 1, LoopStartSample = 100, LoopEndSample = 10_000 },
                                new SamplerZone { Id = "Zone.Hard", AssetRef = "Asset.Hard", RootPitch = "C4", LowPitch = "C4", HighPitch = "C4", MinimumVelocity = 80, LoopStartSample = 100, LoopEndSample = 10_000 },
                                new SamplerZone { Id = "Zone.Staccato", AssetRef = "Asset.Staccato", RootPitch = "C4", LowPitch = "C4", HighPitch = "C4", Articulation = "Staccato", OneShot = true },
                            ],
                        },
                    },
                    new RenderBinding
                    {
                        PaletteRef = "Palette.Hats",
                        Backend = "LayeredSampler",
                        DrumMap = new Dictionary<string, int> { ["OpenHat"] = 46, ["ClosedHat"] = 42 },
                        Parameters = new Dictionary<string, double> { ["ChokeReleaseMs"] = 0, ["VoiceLimit"] = 8 },
                        Sampler = new SamplerDefinition
                        {
                            Zones =
                            [
                                new SamplerZone { Id = "Zone.OpenHat", AssetRef = "Asset.OpenHat", RootPitch = "A#2", LowPitch = "A#2", HighPitch = "A#2", ChokeGroup = "Hats", OneShot = true },
                                new SamplerZone { Id = "Zone.ClosedHat", AssetRef = "Asset.ClosedHat", RootPitch = "F#2", LowPitch = "F#2", HighPitch = "F#2", ChokeGroup = "Hats", OneShot = true },
                            ],
                        },
                    },
                ],
            },
        ],
        Assets =
        [
            new ProjectAsset { Id = "Asset.SoftA", Kind = "Audio", Path = "Assets/SoftA.wav" },
            new ProjectAsset { Id = "Asset.SoftB", Kind = "Audio", Path = "Assets/SoftB.wav" },
            new ProjectAsset { Id = "Asset.Hard", Kind = "Audio", Path = "Assets/Hard.wav" },
            new ProjectAsset { Id = "Asset.Staccato", Kind = "Audio", Path = "Assets/Staccato.wav" },
            new ProjectAsset { Id = "Asset.OpenHat", Kind = "Audio", Path = "Assets/OpenHat.wav" },
            new ProjectAsset { Id = "Asset.ClosedHat", Kind = "Audio", Path = "Assets/ClosedHat.wav" },
        ],
    };

    private static void WriteConstantSample(string Path, float Value, int Length)
    {
        var Left = Enumerable.Repeat(Value, Length).ToArray();
        WavFile.WriteFloat32(Path, new FloatStereoBuffer(48_000, Left, (float[])Left.Clone()));
    }

    private static void TestPhaseTwoCompilation()
    {
        var Project = new ProjectLoader().Load(GetFixturePath("Phase2"));
        var Plan = new ProjectCompiler(new ProjectValidator()).Compile(Project, "Profile.Preview");
        Equal(4, Plan.Tracks.Count);
        Equal(192, Plan.Tracks.Single(Item => Item.Id == "Track.Drums").Notes.Count);
        Equal(3, Plan.Tracks.Single(Item => Item.Id == "Track.Transition").AudioClips.Count);
        Equal(3, Plan.Buses.Count);
        Equal(2, Plan.Automation.Count);
        Equal(4, Plan.Sections.Count);
        True(Plan.Sections.Zip(Plan.Sections.Skip(1), (Left, Right) => Left.EndSample == Right.StartSample).All(Item => Item), "Phase-two sections are not contiguous.");
    }

    private static void TestSampleRenderer()
    {
        var TemporaryDirectory = GetTemporaryDirectory();
        try
        {
            var SamplePath = System.IO.Path.Combine(TemporaryDirectory, "Sample.wav");
            var SourceLeft = Enumerable.Range(0, 100).Select(Index => Index / 100f).ToArray();
            WavFile.WriteFloat32(SamplePath, new FloatStereoBuffer(24_000, SourceLeft, (float[])SourceLeft.Clone()));
            var Mixer = new CompiledMixerChannel(0, 0, [], [], "Bus.Master");
            var Track = new CompiledTrack(
                "Track.Audio", "Audio", "Audio", null, Mixer, null, [],
                [new CompiledAudioClip("Clip", "Asset.Sample", 10, 0, 100, 0, 4, 4)],
                210);
            var Plan = new RenderPlan(
                "Test", 960, 48_000, "Profile", 1, 0, [], [], [Track], [], [], [], 240);
            var Asset = new ProjectAsset { Id = "Asset.Sample", Kind = "Audio", Path = "Sample.wav", SampleRate = 24_000, Channels = 2 };
            var First = new SampleRenderer().RenderTrack(Plan, Track, new Dictionary<string, ProjectAsset> { [Asset.Id] = Asset }, TemporaryDirectory).Audio;
            var Second = new SampleRenderer().RenderTrack(Plan, Track, new Dictionary<string, ProjectAsset> { [Asset.Id] = Asset }, TemporaryDirectory).Audio;
            Equal(240, First.Length);
            Equal(0f, First.Left[9]);
            True(First.Left.Skip(11).Any(Item => Item > 0), "Resampled clip produced no audio.");
            for (var Index = 0; Index < First.Length; Index++)
            {
                Equal(First.Left[Index], Second.Left[Index]);
                Equal(First.Right[Index], Second.Right[Index]);
            }
        }
        finally
        {
            Directory.Delete(TemporaryDirectory, true);
        }
    }

    private static void TestMixerGraph()
    {
        var Buffer = new FloatStereoBuffer(1_000, Enumerable.Repeat(0.2f, 100).ToArray(), Enumerable.Repeat(0.2f, 100).ToArray());
        var TrackMixer = new CompiledMixerChannel(
            0,
            0,
            [new CompiledEffect("Gain", "Builtin.Gain", new Dictionary<string, double> { ["GainDb"] = -6 })],
            [new CompiledSend("Bus.Room", -6, "PostFader")],
            "Bus.Master");
        var Buses = new[]
        {
            new CompiledBus("Bus.Room", "Room", new CompiledMixerChannel(0, 0, [], [], "Bus.Master")),
            new CompiledBus("Bus.Master", "Master", new CompiledMixerChannel(0, 0, [new CompiledEffect("Limiter", "Builtin.PeakLimiter", new Dictionary<string, double> { ["CeilingDb"] = -1 })], [], "Bus.Master")),
        };
        var Automation = new[]
        {
            new CompiledAutomationLane("Auto", "Track.Source/Mixer/VolumeDb", "Linear", [new CompiledAutomationPoint(0, -18), new CompiledAutomationPoint(99, 0)]),
        };
        var Result = new StereoMixer().Mix([new TrackAudio("Track.Source", Buffer, TrackMixer)], Buses, Automation, 100, 20);
        Equal(100, Result.Master.Length);
        Equal(Result.Master.Length, Result.Stems["Track.Source"].Length);
        Equal(Result.Master.Length, Result.Buses["Bus.Room"].Length);
        True(Result.Buses["Bus.Room"].Left.Any(Item => Math.Abs(Item) > 0), "Send bus received no signal.");
        True(Math.Abs(Result.Stems["Track.Source"].Left[0]) < Math.Abs(Result.Stems["Track.Source"].Left[^1]), "Volume automation was not applied.");
    }

    private static void TestPcmDither()
    {
        var TemporaryDirectory = GetTemporaryDirectory();
        try
        {
            var Buffer = new FloatStereoBuffer(48_000, Enumerable.Repeat(0.00001f, 256).ToArray(), Enumerable.Repeat(-0.00001f, 256).ToArray());
            var First = System.IO.Path.Combine(TemporaryDirectory, "First.wav");
            var Second = System.IO.Path.Combine(TemporaryDirectory, "Second.wav");
            var Third = System.IO.Path.Combine(TemporaryDirectory, "Third.wav");
            WavFile.WritePcm(First, Buffer, 24, 10);
            WavFile.WritePcm(Second, Buffer, 24, 10);
            WavFile.WritePcm(Third, Buffer, 24, 11);
            Equal(GetHash(First), GetHash(Second));
            True(GetHash(First) != GetHash(Third), "Different dither seeds produced the same file.");
            Equal(256, WavFile.Read(First).Length);
        }
        finally
        {
            Directory.Delete(TemporaryDirectory, true);
        }
    }

    private static void TestStreamingMixer()
    {
        var TemporaryDirectory = GetTemporaryDirectory();
        try
        {
            const int SampleRate = 8_000;
            var Left = Enumerable.Range(0, 4_000).Select(Index => (float)(Math.Sin(Index * 0.071) * 0.2)).ToArray();
            var Right = Enumerable.Range(0, 4_000).Select(Index => (float)(Math.Sin(Index * 0.053) * 0.15)).ToArray();
            var Mixer = new CompiledMixerChannel(
                -2,
                0.2,
                [
                    new CompiledEffect("Filter", "Builtin.LowPass", new Dictionary<string, double> { ["CutoffHz"] = 1_800, ["Q"] = 0.8 }),
                    new CompiledEffect("Delay", "Builtin.Delay", new Dictionary<string, double> { ["DelayMs"] = 17, ["Feedback"] = 0.25, ["Mix"] = 0.2 }),
                ],
                [new CompiledSend("Bus.Room", -9, "PostFader")],
                "Bus.Master");
            var Buses = new[]
            {
                new CompiledBus("Bus.Room", "Room", new CompiledMixerChannel(0, 0, [new CompiledEffect("Room", "Builtin.RoomReverb", new Dictionary<string, double> { ["RoomSize"] = 0.3, ["Damping"] = 0.4, ["Mix"] = 0.25 })], [], "Bus.Master")),
                new CompiledBus("Bus.Master", "Master", new CompiledMixerChannel(0, 0, [new CompiledEffect("Limiter", "Builtin.PeakLimiter", new Dictionary<string, double> { ["CeilingDb"] = -1 })], [], "Bus.Master")),
            };
            var Automation = new[]
            {
                new CompiledAutomationLane("Auto", "Track.Source/Mixer/VolumeDb", "Linear", [new CompiledAutomationPoint(0, -6), new CompiledAutomationPoint(3_999, 0)]),
            };
            var FirstDirectory = System.IO.Path.Combine(TemporaryDirectory, "First");
            var SecondDirectory = System.IO.Path.Combine(TemporaryDirectory, "Second");
            Directory.CreateDirectory(FirstDirectory);
            Directory.CreateDirectory(SecondDirectory);
            var FirstOutputs = GetOutputs(FirstDirectory);
            var SecondOutputs = GetOutputs(SecondDirectory);
            var Engine = new StreamingMixer();
            using (var Source = new BufferBlockSource(new FloatStereoBuffer(SampleRate, Left, Right)))
            {
                _ = Engine.MixToFiles([new TrackBlockSource("Track.Source", Source, Mixer)], Buses, Automation, 4_000, 1_000, 257, FirstOutputs);
            }

            using (var Source = new BufferBlockSource(new FloatStereoBuffer(SampleRate, Left, Right)))
            {
                _ = Engine.MixToFiles([new TrackBlockSource("Track.Source", Source, Mixer)], Buses, Automation, 4_000, 1_000, 512, SecondOutputs);
            }

            foreach (var Name in new[] { "Master.wav", "Stem.wav", "Room.wav" })
            {
                var FirstPath = System.IO.Path.Combine(FirstDirectory, Name);
                var SecondPath = System.IO.Path.Combine(SecondDirectory, Name);
                Equal(GetHash(FirstPath), GetHash(SecondPath));
                Equal(WavFile.Read(FirstOutputs.MasterPath).Length, WavFile.Read(FirstPath).Length);
            }

            StreamingMixOutputs GetOutputs(string DirectoryPath) => new(
                System.IO.Path.Combine(DirectoryPath, "Master.wav"),
                new Dictionary<string, string> { ["Track.Source"] = System.IO.Path.Combine(DirectoryPath, "Stem.wav") },
                new Dictionary<string, string> { ["Bus.Room"] = System.IO.Path.Combine(DirectoryPath, "Room.wav") },
                24,
                42);
        }
        finally
        {
            Directory.Delete(TemporaryDirectory, true);
        }
    }

    private static void TestAnalysis()
    {
        const int SampleRate = 8_000;
        var Left = new float[SampleRate];
        var Right = new float[SampleRate];
        for (var Index = 0; Index < SampleRate / 2; Index++)
        {
            Left[Index] = Right[Index] = (float)(Math.Sin(2 * Math.PI * 440 * Index / SampleRate) * 0.5);
        }

        var Analysis = new AudioAnalyzer().Analyze(new FloatStereoBuffer(SampleRate, Left, Right));
        Near(0.5f, (float)Analysis.Metrics.Peak, 0.001f);
        True(Analysis.Metrics.Correlation > 0.99, "Dual-mono correlation should be near one.");
        True(Analysis.Silence.Any(Item => Item.StartSeconds >= 0.49), "Trailing silence was not detected.");
        True(Analysis.Metrics.SpectralCentroidHz is > 300 and < 600, "Spectral centroid is outside the expected band.");
        Equal(6, Analysis.Metrics.BandEnergyDb.Count);

        var TemporaryDirectory = GetTemporaryDirectory();
        try
        {
            var Path = System.IO.Path.Combine(TemporaryDirectory, "Analysis.wav");
            WavFile.WriteFloat32(Path, new FloatStereoBuffer(SampleRate, Left, Right));
            var Streaming = new AudioAnalyzer().AnalyzeFile(Path);
            Near((float)Analysis.Metrics.Peak, (float)Streaming.Metrics.Peak, 0);
            Near((float)Analysis.Metrics.Rms, (float)Streaming.Metrics.Rms, 0.000001f);
            Equal(Analysis.Silence.Count, Streaming.Silence.Count);
        }
        finally
        {
            Directory.Delete(TemporaryDirectory, true);
        }
    }

    private static void TestResourceEstimate()
    {
        var Project = new ProjectLoader().Load(GetFixturePath("Benchmark16"));
        var Plan = new ProjectCompiler(new ProjectValidator()).Compile(Project);
        var Estimate = new RenderResourceEstimator().Estimate(Plan, 24, 512);
        var Longer = new RenderResourceEstimator().Estimate(Plan with { LengthSamples = Plan.LengthSamples * 10 }, 24, 512);
        Equal(16, Estimate.TrackCount);
        Near(182, (float)Estimate.DurationSeconds, 0.001f);
        Equal(Estimate.EstimatedPeakMemoryBytes, Longer.EstimatedPeakMemoryBytes);
        True(Estimate.EstimatedPeakMemoryBytes < 512L * 1024L * 1024L, "Streaming estimate should stay comfortably below the old whole-song guard.");
    }

    private static void TestSamplerAuthoring()
    {
        var TemporaryDirectory = GetTemporaryDirectory();
        try
        {
            var AssetDirectory = System.IO.Path.Combine(TemporaryDirectory, "Assets");
            Directory.CreateDirectory(AssetDirectory);
            WriteConstantSample(System.IO.Path.Combine(AssetDirectory, "SoftA.wav"), 0.10f, 4_800);
            WriteConstantSample(System.IO.Path.Combine(AssetDirectory, "SoftB.wav"), 0.20f, 4_800);
            WriteConstantSample(System.IO.Path.Combine(AssetDirectory, "Hard.wav"), 0.35f, 4_800);
            WriteConstantSample(System.IO.Path.Combine(AssetDirectory, "Staccato.wav"), 0.50f, 2_400);
            WriteConstantSample(System.IO.Path.Combine(AssetDirectory, "OpenHat.wav"), 0.25f, 4_800);
            WriteConstantSample(System.IO.Path.Combine(AssetDirectory, "ClosedHat.wav"), -0.40f, 2_400);

            var Loader = new ProjectLoader();
            var ProjectPath = System.IO.Path.Combine(TemporaryDirectory, "Project.json");
            File.WriteAllText(ProjectPath, Loader.Format(GetSamplerProject()));
            File.WriteAllText(System.IO.Path.Combine(TemporaryDirectory, "Piano.sfz"), """
                <global> ampeg_attack=0.002
                <group> musicmcp_articulation=Default seq_length=2
                <region> sample=Assets/SoftA.wav key=60 seq_position=1
                <region> sample=Assets/SoftB.wav key=60 seq_position=2
                <group> musicmcp_articulation=Staccato
                <region> sample=Assets/Staccato.wav key=C4 loop_mode=one_shot
                """);

            var Authoring = new SamplerAuthoringService(Loader, new AudioAnalyzer());
            var Audio = Authoring.InspectAudioAssets(ProjectPath, new AudioAssetInspectRequest("Project.json", ["Asset.SoftA"], AnalyzeSignal: true));
            Equal(1, Audio.ReturnedAssetCount);
            Equal(2, Audio.Assets[0].Channels);
            Equal("Float", Audio.Assets[0].SampleFormat);
            True(Audio.Assets[0].Analysis is not null, "Requested signal analysis was omitted.");

            var Generated = Authoring.GenerateZones(GetSamplerProject(),
            [
                new SamplerZoneSource("Asset.SoftA", "C3"),
                new SamplerZoneSource("Asset.SoftB", "C4"),
            ], true);
            Equal("F#3", Generated[0].HighPitch);
            Equal("G3", Generated[1].LowPitch);
            Equal("G9", Generated[1].HighPitch);

            var Inspected = Authoring.InspectSfz(ProjectPath, new SfzInspectRequest("Project.json", "Piano.sfz", 1));
            Equal(3, Inspected.RegionCount);
            Equal(1, Inspected.ReturnedRegionCount);
            True(Inspected.Truncated, "Bounded SFZ inspection did not report truncation.");

            var Validator = new ProjectValidator();
            var Service = new ProjectAgentService(
                new ProjectWorkspace(TemporaryDirectory),
                Loader,
                Validator,
                new ProjectCompiler(Validator),
                new MidiExporter(),
                new MidiImporter(),
                new ChordVoicer(),
                new PatternTransformer(),
                new BeatMaterializer(),
                Authoring,
                new InterchangeExporter(new MusicXmlExporter(), new DawProjectExporter()));
            var Revision = Service.Inspect("Project.json", MaximumEvents: 0).Revision;
            var Imported = Service.ImportSfz(new SfzImportRequest("Project.json", Revision, "Piano.sfz", "Profile.Preview", "Palette.Piano"));
            True(Imported.Mutation.Applied, "SFZ import did not commit.");
            Equal(3, Imported.ImportedRegionCount);
            Equal(0, Imported.AddedAssetCount);
            var ImportedProject = Loader.Load(ProjectPath);
            var Binding = ImportedProject.RenderProfiles[0].Bindings.Single(Item => Item.PaletteRef == "Palette.Piano");
            Equal(3, Binding.Sampler!.Zones.Count);
            Equal(2d, Binding.Parameters!["AttackMs"]);
            Equal(Binding.Sampler.Zones[0].RoundRobinGroup!, Binding.Sampler.Zones[1].RoundRobinGroup!);
            Equal(0, Binding.Sampler.Zones[0].RoundRobinIndex);
            Equal(1, Binding.Sampler.Zones[1].RoundRobinIndex);
            True(new ProjectValidator().Validate(ImportedProject, ProjectPath, true, "Profile.Preview").IsValid, "Imported sampler project is not render-ready.");

            File.WriteAllText(System.IO.Path.Combine(TemporaryDirectory, "Unsafe.sfz"), "<region> sample=../Outside.wav key=60");
            Throws<UnauthorizedAccessException>(() => Authoring.InspectSfz(ProjectPath, new SfzInspectRequest("Project.json", "Unsafe.sfz")));
            File.WriteAllText(System.IO.Path.Combine(TemporaryDirectory, "Include.sfz"), "#include \"Other.sfz\"");
            Throws<InvalidDataException>(() => Authoring.InspectSfz(ProjectPath, new SfzInspectRequest("Project.json", "Include.sfz")));
        }
        finally
        {
            Directory.Delete(TemporaryDirectory, true);
        }
    }

    private static void TestInterchangeExport()
    {
        var TemporaryDirectory = GetTemporaryDirectory();
        try
        {
            var Loader = new ProjectLoader();
            var ProjectPath = GetFixturePath("Phase2");
            var Project = Loader.Load(ProjectPath);
            var Plan = new ProjectCompiler(new ProjectValidator()).Compile(Project, "Profile.Preview");
            var Exporter = new InterchangeExporter(new MusicXmlExporter(), new DawProjectExporter());

            var MusicXmlOne = System.IO.Path.Combine(TemporaryDirectory, "One.musicxml");
            var MusicXmlTwo = System.IO.Path.Combine(TemporaryDirectory, "Two.musicxml");
            var MusicXmlResult = Exporter.Export(Project, Plan, System.IO.Path.GetDirectoryName(ProjectPath)!, "MusicXml", MusicXmlOne);
            _ = Exporter.Export(Project, Plan, System.IO.Path.GetDirectoryName(ProjectPath)!, "MusicXml", MusicXmlTwo);
            Equal(GetHash(MusicXmlOne), GetHash(MusicXmlTwo));
            Equal(3, MusicXmlResult.TrackCount);
            True(MusicXmlResult.Losses.Any(Item => Item.Code == "MUSICXML_AUDIO_OMITTED" && Item.AffectedCount == 3), "MusicXML loss report omitted audio clips.");
            var Score = XDocument.Load(MusicXmlOne);
            Equal("score-partwise", Score.Root!.Name.LocalName);
            Equal(3, Score.Root.Elements("part").Count());
            True(Score.Descendants("note").Count() >= Plan.Tracks.Where(Item => Item.Binding is not null).Sum(Item => Item.Notes.Count), "MusicXML omitted compiled notes.");
            True(Score.Descendants("sound").Any(Item => Item.Attribute("tempo") is not null), "MusicXML omitted tempo playback data.");
            var TieTrack = Plan.Tracks.First(Item => Item.Binding is not null) with
            {
                Notes = [new CompiledNote("CrossMeasure", 60, 90, 3_360, 960, 0, 1, "Default")],
            };
            var TiePath = System.IO.Path.Combine(TemporaryDirectory, "Tie.musicxml");
            _ = Exporter.Export(Project, Plan with { Tracks = [TieTrack] }, System.IO.Path.GetDirectoryName(ProjectPath)!, "MusicXml", TiePath);
            var TieScore = XDocument.Load(TiePath);
            True(TieScore.Descendants("tie").Any(Item => Item.Attribute("type")?.Value == "start"), "MusicXML omitted a cross-measure tie start.");
            True(TieScore.Descendants("tie").Any(Item => Item.Attribute("type")?.Value == "stop"), "MusicXML omitted a cross-measure tie stop.");

            var DawOne = System.IO.Path.Combine(TemporaryDirectory, "One.dawproject");
            var DawTwo = System.IO.Path.Combine(TemporaryDirectory, "Two.dawproject");
            var DawResult = Exporter.Export(Project, Plan, System.IO.Path.GetDirectoryName(ProjectPath)!, "DawProject", DawOne);
            _ = Exporter.Export(Project, Plan, System.IO.Path.GetDirectoryName(ProjectPath)!, "DawProject", DawTwo);
            Equal(GetHash(DawOne), GetHash(DawTwo));
            True(DawResult.Losses.Any(Item => Item.Code == "DAWPROJECT_EFFECTS_OMITTED"), "DAWproject loss report omitted effects.");
            True(DawResult.Losses.Any(Item => Item.Code == "DAWPROJECT_AUDIO_GAIN_OMITTED" && Item.AffectedCount == 3), "DAWproject loss report omitted per-clip gain.");
            using (var Archive = ZipFile.OpenRead(DawOne))
            {
                var EntryNames = Archive.Entries.Select(Item => Item.FullName).ToArray();
                True(EntryNames.SequenceEqual(EntryNames.OrderBy(Item => Item, StringComparer.Ordinal), StringComparer.Ordinal), "DAWproject entries are not deterministically ordered.");
                True(EntryNames.Contains("project.xml", StringComparer.Ordinal), "DAWproject omitted project.xml.");
                True(EntryNames.Contains("metadata.xml", StringComparer.Ordinal), "DAWproject omitted metadata.xml.");
                True(EntryNames.Contains("musicmcp-loss-report.json", StringComparer.Ordinal), "DAWproject omitted its embedded loss report.");
                Equal(1, EntryNames.Count(Item => Item.StartsWith("audio/", StringComparison.Ordinal)));
                True(Archive.Entries.All(Item => Item.LastWriteTime.DateTime == new DateTime(1980, 1, 1, 0, 0, 0)), "DAWproject entry timestamps are not deterministic.");

                using var ProjectStream = Archive.GetEntry("project.xml")!.Open();
                var DawXml = XDocument.Load(ProjectStream);
                Equal("Project", DawXml.Root!.Name.LocalName);
                Equal(Plan.Tracks.Sum(Item => Item.Notes.Count), DawXml.Descendants("Note").Count());
                Equal(3, DawXml.Descendants("Audio").Count());
                True(DawXml.Descendants("Send").Any(), "DAWproject omitted sends.");
                True(DawXml.Descendants("Points").Any(), "DAWproject omitted mixer automation.");
                True(DawXml.Descendants("Marker").Any(), "DAWproject omitted arrangement markers.");

                using var ReportStream = Archive.GetEntry("musicmcp-loss-report.json")!.Open();
                using var Report = JsonDocument.Parse(ReportStream);
                True(Report.RootElement.GetProperty("Losses").GetArrayLength() > 0, "Embedded DAWproject loss report is empty.");

                using var AudioStream = Archive.Entries.Single(Item => Item.FullName.StartsWith("audio/", StringComparison.Ordinal)).Open();
                var EmbeddedHash = Convert.ToHexStringLower(SHA256.HashData(AudioStream));
                Equal(GetHash(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(ProjectPath)!, "Assets", "Audio", "Transition.wav")), EmbeddedHash);
            }

            var ServiceRoot = System.IO.Path.Combine(TemporaryDirectory, "Service");
            Directory.CreateDirectory(ServiceRoot);
            var ServiceProjectPath = System.IO.Path.Combine(ServiceRoot, "Project.json");
            var ServiceProject = Loader.Load(GetFixturePath("Phase1"));
            File.WriteAllText(ServiceProjectPath, Loader.Format(ServiceProject));
            var Validator = new ProjectValidator();
            var Service = new ProjectAgentService(
                new ProjectWorkspace(ServiceRoot),
                Loader,
                Validator,
                new ProjectCompiler(Validator),
                new MidiExporter(),
                new MidiImporter(),
                new ChordVoicer(),
                new PatternTransformer(),
                new BeatMaterializer(),
                new SamplerAuthoringService(Loader, new AudioAnalyzer()),
                Exporter);
            var Revision = Service.Inspect("Project.json", MaximumEvents: 0).Revision;
            var Published = Service.ExportInterchange(new InterchangeExportRequest("Project.json", Revision, "Exports/Score.musicxml", "MusicXml", "Profile.Preview"));
            Equal(Revision, Published.Revision);
            Equal(64, Published.Sha256.Length);
            True(File.Exists(System.IO.Path.Combine(ServiceRoot, "Exports", "Score.musicxml")), "Interchange service did not publish its output.");
            Throws<IOException>(() => Service.ExportInterchange(new InterchangeExportRequest("Project.json", Revision, "Exports/Score.musicxml", "MusicXml")));
            Throws<InvalidOperationException>(() => Service.ExportInterchange(new InterchangeExportRequest("Project.json", "stale", "Exports/Stale.musicxml", "MusicXml")));
            Throws<UnauthorizedAccessException>(() => Service.ExportInterchange(new InterchangeExportRequest("Project.json", Revision, "../Escape.musicxml", "MusicXml")));
            True(!Directory.EnumerateFiles(ServiceRoot, "*.tmp.musicxml", SearchOption.AllDirectories).Any(), "Interchange service left a temporary output behind.");
        }
        finally
        {
            Directory.Delete(TemporaryDirectory, true);
        }
    }

    private static void TestAgentMutations()
    {
        var TemporaryDirectory = GetTemporaryDirectory();
        try
        {
            var Loader = new ProjectLoader();
            var Validator = new ProjectValidator();
            var Service = new ProjectAgentService(
                new ProjectWorkspace(TemporaryDirectory),
                Loader,
                Validator,
                new ProjectCompiler(Validator),
                new MidiExporter(),
                new MidiImporter(),
                new ChordVoicer(),
                new PatternTransformer(),
                new BeatMaterializer(),
                new SamplerAuthoringService(Loader, new AudioAnalyzer()),
                new InterchangeExporter(new MusicXmlExporter(), new DawProjectExporter()));
            var Created = Service.Create(new ProjectCreateRequest("Song/Project.json", "Agent Test", "Project.AgentTest", 118));
            True(Created.Applied, "ProjectCreate did not commit.");
            var Applied = Service.Apply(new ProjectApplyRequest(
                "Song/Project.json",
                Created.NewRevision,
                [new ProjectOperation { Type = "AddPattern", Id = "Pattern.Main", LengthQ = "4" }]));
            True(Applied.Applied, "ProjectApply did not commit a valid batch.");

            var BeatWritten = Service.WriteBeat(new BeatWriteRequest(
                "Song/Project.json",
                Applied.NewRevision,
                "Pattern.Main",
                "ReplaceAllDrums",
                "1/4",
                [new BeatLaneInput("Kick", "x---"), new BeatLaneInput("Snare", "----x---")],
                SwingPercent: 58,
                Seed: 31));
            True(BeatWritten.Mutation.Applied, "BeatWrite did not commit.");
            Equal(6, BeatWritten.GeneratedHitCount);
            Equal("0.4.0", Loader.Load(System.IO.Path.Combine(TemporaryDirectory, "Song", "Project.json")).SchemaVersion);

            var Written = Service.WriteMusic(new MusicWriteRequest(
                "Song/Project.json",
                BeatWritten.Mutation.NewRevision,
                "Pattern.Main",
                "ReplaceAll",
                [new MusicMcp.Domain.NoteEvent { Id = "Note.1", Pitch = "C4", OffsetQ = "0", DurationQ = "1", Velocity = 90 }]));
            True(Written.Applied, "MusicWrite did not commit.");
            Equal(1, Service.Inspect("Song/Project.json", "Pattern.Main").Patterns[0].NoteCount);

            var ChordWritten = Service.WriteChords(new ChordWriteRequest(
                "Song/Project.json",
                Written.NewRevision,
                "Pattern.Main",
                "ReplaceAll",
                [
                    new ChordInput("Chord.C", "Cmaj7", "0", "1"),
                    new ChordInput("Chord.Am", "Am7", "1", "1"),
                    new ChordInput("Chord.Dm", "Dm7", "2", "1"),
                    new ChordInput("Chord.G", "G7", "3", "1"),
                ]));
            True(ChordWritten.Applied, "ChordWrite did not commit.");
            Equal(16, Service.Inspect("Song/Project.json", "Pattern.Main").Patterns[0].NoteCount);

            var MidiPath = System.IO.Path.Combine(TemporaryDirectory, "Song", "Input.mid");
            new MidiExporter().WriteSong(GetPlan(), MidiPath);
            var MidiInspection = Service.InspectMidi("Song/Input.mid");
            var MidiSource = MidiInspection.Tracks.OrderBy(Item => Item.TrackIndex).First();
            var Imported = Service.ImportMidi(new MidiImportRequest(
                "Song/Project.json",
                ChordWritten.NewRevision,
                "Song/Input.mid",
                "Pattern.Main",
                MidiSource.TrackIndex,
                MidiSource.Channel));
            True(Imported.Mutation.Applied, "MidiImport did not commit.");
            Equal(64, Imported.SourceSha256.Length);

            var Transformed = Service.TransformMusic(new MusicTransformRequest(
                "Song/Project.json",
                Imported.Mutation.NewRevision,
                "Pattern.Main",
                TransposeSemitones: 12,
                VelocityScale: 0.95,
                QuantizeGridQ: "1/8",
                HumanizeVelocity: 2,
                Seed: 91));
            True(Transformed.Applied, "MusicTransform did not commit.");

            Throws<InvalidOperationException>(() => Service.Apply(new ProjectApplyRequest(
                "Song/Project.json",
                Applied.NewRevision,
                [new ProjectOperation { Type = "SetTempo", Bpm = 150 }])));
            Throws<UnauthorizedAccessException>(() => Service.Inspect("../Project.json"));

            var DryRun = Service.Apply(new ProjectApplyRequest(
                "Song/Project.json",
                Transformed.NewRevision,
                [new ProjectOperation { Type = "SetTempo", Bpm = 150 }],
                true));
            True(!DryRun.Applied, "DryRun unexpectedly wrote the project.");
            Equal(Transformed.NewRevision, Service.Inspect("Song/Project.json", MaximumEvents: 0).Revision);
        }
        finally
        {
            Directory.Delete(TemporaryDirectory, true);
        }
    }

    private static void TestInterchangeImport()
    {
        var TemporaryDirectory = GetTemporaryDirectory();
        try
        {
            var Loader = new ProjectLoader();
            var SourcePath = GetFixturePath("Phase2");
            var Project = Loader.Load(SourcePath);
            var Plan = new ProjectCompiler(new ProjectValidator()).Compile(Project, "Profile.Preview");
            var Exporter = new InterchangeExporter(new MusicXmlExporter(), new DawProjectExporter());
            var MusicXmlPath = System.IO.Path.Combine(TemporaryDirectory, "Song.musicxml");
            var DawPath = System.IO.Path.Combine(TemporaryDirectory, "Song.dawproject");
            _ = Exporter.Export(Project, Plan, System.IO.Path.GetDirectoryName(SourcePath)!, "MusicXml", MusicXmlPath);
            _ = Exporter.Export(Project, Plan, System.IO.Path.GetDirectoryName(SourcePath)!, "DawProject", DawPath);
            var MusicXml = new MusicXmlImporter().Import(MusicXmlPath);
            var MusicXmlAgain = new MusicXmlImporter().Import(MusicXmlPath);
            Equal(MusicXml.Project.ProjectId, MusicXmlAgain.Project.ProjectId);
            True(MusicXml.Inspection.NoteCount > 0, "MusicXML importer returned no notes.");
            var MusicXmlValidation = new ProjectValidator().Validate(MusicXml.Project);
            True(MusicXmlValidation.IsValid, $"Imported MusicXML project is invalid: {string.Join("; ", MusicXmlValidation.Diagnostics.Select(Item => Item.Message))}");
            var Daw = new DawProjectImporter().Import(DawPath);
            True(Daw.Inspection.NoteCount > 0, "DAWproject importer returned no notes.");
            True(new ProjectValidator().Validate(Daw.Project).IsValid, "Imported DAWproject project is invalid.");
            True(Daw.Inspection.Losses.Any(Item => Item.Code == "DAWPROJECT_MIX_REDUCED"), "DAWproject importer omitted its mix-loss disclosure.");

            var HostileXml = System.IO.Path.Combine(TemporaryDirectory, "Hostile.musicxml");
            File.WriteAllText(HostileXml, "<!DOCTYPE score-partwise [<!ENTITY x SYSTEM 'file:///etc/passwd'>]><score-partwise><part-list/><part id='P1'>&x;</part></score-partwise>");
            Throws<System.Xml.XmlException>(() => new MusicXmlImporter().Import(HostileXml));

            var HostileZip = System.IO.Path.Combine(TemporaryDirectory, "Hostile.dawproject");
            using (var Archive = ZipFile.Open(HostileZip, ZipArchiveMode.Create))
            {
                _ = Archive.CreateEntry("../escape.txt");
                var Entry = Archive.CreateEntry("project.xml");
                using var Writer = new StreamWriter(Entry.Open()); Writer.Write("<Project version='1.0'/>");
            }
            Throws<InvalidDataException>(() => new DawProjectImporter().Import(HostileZip));
        }
        finally { Directory.Delete(TemporaryDirectory, true); }
    }

    private static void TestPluginInspection()
    {
        var TemporaryDirectory = GetTemporaryDirectory();
        try
        {
            var Worker = System.IO.Path.Combine(GetRepositoryRoot(), "src", "MusicMcp.PluginWorker", "bin", "Release", "net10.0", "MusicMcp.PluginWorker.dll");
            True(File.Exists(Worker), "Built plugin worker was not found.");
            var PluginPath = System.IO.Path.Combine(TemporaryDirectory, "Probe.clap");
            File.Copy(Worker, PluginPath);
            File.AppendAllText(PluginPath, "clap_entry");
            var Service = new PluginInspectionService(new ProjectWorkspace(TemporaryDirectory), new RenderServerOptions("fluidsynth", null, Worker));
            var Result = Service.InspectAsync(new PluginInspectRequest("Probe.clap", "Clap"), CancellationToken.None).GetAwaiter().GetResult();
            Equal("PE", Result.BinaryFormat);
            Equal(64, Result.Sha256.Length);
            True(Result.EntryPointMarkerFound, "Worker did not identify the CLAP entry-point marker.");
            True(Service.GetCapabilities().LoadsPluginsDuringScan, "Capabilities did not disclose that dynamic scanning loads plugin code.");
            Throws<InvalidDataException>(() => Service.InspectAsync(new PluginInspectRequest("Probe.clap", "Clap", new string('0', 64)), CancellationToken.None).GetAwaiter().GetResult());
        }
        finally { Directory.Delete(TemporaryDirectory, true); }
    }

    private static void TestPluginEventProtocol()
    {
        var Events = new PluginEventStream(48_000,
        [
            new PluginEvent(512, 3, PluginEventType.NoteOn, PluginEventFlags.None, [60, 100]),
            new PluginEvent(512, 2, PluginEventType.ParameterValue, PluginEventFlags.None, PluginEventPayloadCodec.WriteParameter(new PluginParameterPayload(42, 0.75))),
            new PluginEvent(512, 1, PluginEventType.NoteOff, PluginEventFlags.None, [60]),
            new PluginEvent(256, 0, PluginEventType.Midi, PluginEventFlags.DontRecord,
                PluginEventPayloadCodec.WriteMidi(new PluginMidiPayload(0xB0, 64, 127))),
        ]);
        using var Buffer = new MemoryStream();
        PluginEventCodec.Write(Buffer, Events);
        Buffer.Position = 0;
        var RoundTrip = PluginEventCodec.Read(Buffer);
        Equal(48_000u, RoundTrip.SampleRate);
        Equal(4, RoundTrip.Events.Count);
        Equal(PluginEventType.Midi, RoundTrip.Events[0].Type);
        Equal(new PluginMidiPayload(0xB0, 64, 127), PluginEventPayloadCodec.ReadMidi(RoundTrip.Events[0].Payload));
        Equal(PluginEventType.NoteOff, RoundTrip.Events[1].Type);
        Equal(PluginEventType.ParameterValue, RoundTrip.Events[2].Type);
        Equal(new PluginParameterPayload(42, 0.75), PluginEventPayloadCodec.ReadParameter(RoundTrip.Events[2].Payload));
        Equal(PluginEventType.NoteOn, RoundTrip.Events[3].Type);
        Throws<InvalidDataException>(() => PluginEventCodec.Write(new MemoryStream(), new PluginEventStream(48_000,
        [
            new PluginEvent(0, 1, PluginEventType.NoteOn, PluginEventFlags.None, []),
            new PluginEvent(1, 1, PluginEventType.NoteOff, PluginEventFlags.None, []),
        ])));
    }

    private static void TestPluginBindingSchema()
    {
        var Hash = new string('a', 64);
        var Project = new ProjectDocument
        {
            Schema = "https://musicmcp.local/schema/project-0.5.json",
            SchemaVersion = "0.5.0",
            ProjectId = "Tests.PluginBinding",
            TempoMap = [new TempoChange { At = new MusicalPosition(), Bpm = 120 }],
            MeterMap = [new MeterChange { At = new MusicalPosition(), Numerator = 4, Denominator = 4 }],
            Palette = [new PaletteEntry { Id = "Palette.Plugin" }],
            Patterns = [new Pattern { Id = "Pattern.Plugin", LengthQ = "1", NoteEvents = [new MusicMcp.Domain.NoteEvent { Id = "Note.1", Pitch = "C4", OffsetQ = "0", DurationQ = "1", Velocity = 100 }] }],
            Tracks = [new Track { Id = "Track.Plugin", Name = "Plugin", Kind = "Instrument", InstrumentRef = "Palette.Plugin", Clips = [new PatternClip { Id = "Clip.Plugin", PatternRef = "Pattern.Plugin", At = new MusicalPosition() }] }],
            Buses = [new Bus { Id = "Bus.Master", Name = "Master" }],
            Automation = [new AutomationLane
            {
                Id = "Automation.Sustain",
                Target = "Track.Plugin/Performance/Sustain",
                Interpolation = "Step",
                Points = [new AutomationPoint { At = new MusicalPosition(), Value = 1 }, new AutomationPoint { At = new MusicalPosition { Beat = 2 }, Value = 0 }],
            }],
            Assets = [new ProjectAsset { Id = "Asset.State", Kind = "PluginState", Path = "Assets/Piano.vstpreset", Sha256 = Hash }],
            RenderProfiles = [new RenderProfile
            {
                Id = "Profile.Preview",
                Bindings = [new RenderBinding
                {
                    PaletteRef = "Palette.Plugin",
                    Backend = "Plugin",
                    Plugin = new PluginRenderBinding
                    {
                        Format = "Vst3",
                        PluginId = "00112233445566778899AABBCCDDEEFF",
                        ClassId = "00112233445566778899AABBCCDDEEFF",
                        PackageSha256 = Hash,
                        BinarySha256 = Hash,
                        DescriptorSha256 = Hash,
                        StateAssetRef = "Asset.State",
                        Parameters = new Dictionary<string, double> { ["42"] = 0.75 },
                    },
                }],
            }],
        };
        True(new ProjectValidator().Validate(Project).IsValid, "Valid schema 0.5 VST3 binding was rejected.");
        var InvalidBinding = Project.RenderProfiles[0].Bindings[0] with
        {
            Plugin = Project.RenderProfiles[0].Bindings[0].Plugin! with { Parameters = new Dictionary<string, double> { ["NotNumeric"] = 1.5 } },
        };
        var InvalidProject = Project with { RenderProfiles = [Project.RenderProfiles[0] with { Bindings = [InvalidBinding] }] };
        True(!new ProjectValidator().Validate(InvalidProject).IsValid, "Invalid VST3 parameter ID/range was accepted.");
        var InvalidControl = Project with { Automation = [Project.Automation[0] with { Points = [new AutomationPoint { At = new MusicalPosition(), Value = 1.5 }] }] };
        True(!new ProjectValidator().Validate(InvalidControl).IsValid, "Out-of-range semantic performance automation was accepted.");
        var PluginEffect = new EffectDefinition
        {
            Id = "Effect.Plugin",
            Type = "Plugin",
            Mix = 0.5,
            Plugin = Project.RenderProfiles[0].Bindings[0].Plugin! with { StateAssetRef = null },
        };
        var EffectProject05 = Project with { Buses = [new Bus { Id = "Bus.Master", Name = "Master", Mixer = new MixerChannel { Inserts = [PluginEffect] } }] };
        True(!new ProjectValidator().Validate(EffectProject05).IsValid, "Schema 0.5 incorrectly accepted a plugin effect.");
        var PluginParameterLane = new AutomationLane
        {
            Id = "Automation.PluginParameter",
            Target = "Bus.Master/Mixer/Inserts/Effect.Plugin/PluginParameter/42",
            Interpolation = "Linear",
            Points = [new AutomationPoint { At = new MusicalPosition(), Value = 0.25 }, new AutomationPoint { At = new MusicalPosition { Beat = 2 }, Value = 0.75 }],
        };
        var EffectProject06 = EffectProject05 with
        {
            Schema = "https://musicmcp.local/schema/project-0.6.json",
            SchemaVersion = "0.6.0",
            Automation = EffectProject05.Automation.Append(PluginParameterLane).ToArray(),
        };
        True(new ProjectValidator().Validate(EffectProject06).IsValid, "Schema 0.6 rejected a valid plugin effect.");
        var InvalidEffectAutomation = EffectProject06 with
        {
            Automation = EffectProject06.Automation.Take(EffectProject06.Automation.Count - 1).Append(PluginParameterLane with { Points = [new AutomationPoint { At = new MusicalPosition(), Value = 1.5 }] }).ToArray(),
        };
        True(!new ProjectValidator().Validate(InvalidEffectAutomation).IsValid, "Out-of-range VST3 effect automation was accepted.");

        var TemporaryDirectory = GetTemporaryDirectory();
        try
        {
            Directory.CreateDirectory(System.IO.Path.Combine(TemporaryDirectory, "Contents"));
            File.WriteAllText(System.IO.Path.Combine(TemporaryDirectory, "Contents", "A.bin"), "A");
            File.WriteAllText(System.IO.Path.Combine(TemporaryDirectory, "B.txt"), "B");
            var First = PluginPackageFingerprint.Compute(TemporaryDirectory);
            var Second = PluginPackageFingerprint.Compute(TemporaryDirectory);
            Equal(First.Sha256, Second.Sha256);
            Equal(2, First.FileCount);
            File.WriteAllText(System.IO.Path.Combine(TemporaryDirectory, "B.txt"), "Changed");
            True(PluginPackageFingerprint.Compute(TemporaryDirectory).Sha256 != First.Sha256, "Package fingerprint did not change with file content.");
        }
        finally { Directory.Delete(TemporaryDirectory, true); }
    }

    private static void TestClapScan()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            Console.WriteLine("[MusicMcp:Tests] SKIP deterministic CLAP fixture currently targets Windows x64.");
            return;
        }

        var VsWhere = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Visual Studio", "Installer", "vswhere.exe");
        if (!File.Exists(VsWhere))
        {
            Console.WriteLine("[MusicMcp:Tests] SKIP Visual C++ fixture compiler is unavailable.");
            return;
        }

        var TemporaryDirectory = GetTemporaryDirectory();
        try
        {
            var Worker = System.IO.Path.Combine(GetRepositoryRoot(), "src", "MusicMcp.PluginWorker", "bin", "Release", "net10.0", "MusicMcp.PluginWorker.dll");
            True(File.Exists(Worker), "Built plugin worker was not found.");
            var PluginPath = System.IO.Path.Combine(TemporaryDirectory, "Probe.clap");
            BuildClapFixture(PluginPath, "Stable");

            var Options = new RenderServerOptions("fluidsynth", null, Worker, [new PluginRootOption("Fixture", TemporaryDirectory)]);
            var Service = new PluginInspectionService(new ProjectWorkspace(TemporaryDirectory), Options);
            var First = Service.ScanAsync(new PluginScanRequest("Fixture", "Probe.clap", "Clap"), CancellationToken.None).GetAwaiter().GetResult();
            True(First.Success && First.Result is not null, $"CLAP fixture scan failed: {First.Failure?.Kind} {First.Failure?.Message}");
            var FirstResult = First.Result!;
            Equal(2, FirstResult.Plugins.Count);
            True(FirstResult.Plugins.All(Item => !Item.ApprovedForRendering), "An unapproved scan was incorrectly approved for rendering.");
            True(FirstResult.Plugins.Select(Item => Item.Descriptor.Identity.PluginId).SequenceEqual(new[] { "org.musicmcp.fixture.instrument", "org.musicmcp.fixture.effect" }), "CLAP descriptors did not preserve factory order.");
            True(FirstResult.Plugins.All(Item => Item.Descriptor.DescriptorSha256.Length == 64), "CLAP descriptor hash is missing.");
            True(File.Exists(System.IO.Path.Combine(TemporaryDirectory, ".musicmcp", "PluginLocations.local.json")), "Successful scan did not update the local location map.");

            var DependencyEntries = FirstResult.Plugins.Select(Item => new PluginDependencyEntry(
                Item.Descriptor.Identity,
                new PluginModuleIdentity(
                    FirstResult.Module.ModuleSha256,
                    Item.Descriptor.DescriptorSha256,
                    FirstResult.Module.Platform,
                    FirstResult.Module.Architecture,
                    FirstResult.Module.PackageSha256,
                    FirstResult.Module.PackageManifestFormat),
                Item.Descriptor.Version)).ToArray();
            File.WriteAllText(
                System.IO.Path.Combine(TemporaryDirectory, PluginDependencyStore.LockFileName),
                JsonSerializer.Serialize(new PluginDependencyLock(PluginProtocolVersion.Current, DependencyEntries), PluginProtocolJson.CreateOptions(true)));
            var Approved = Service.ScanAsync(new PluginScanRequest("Fixture", "Probe.clap", "Clap", FirstResult.Module.ModuleSha256), CancellationToken.None).GetAwaiter().GetResult();
            True(Approved.Success && Approved.Result!.AllPluginsApprovedForRendering, "Exact dependency entries were not recognized as approved.");

            var Describe = Service.DescribeAsync(new PluginDescribeRequest("Fixture", "Probe.clap", "Clap", "org.musicmcp.fixture.instrument", FirstResult.Module.ModuleSha256, "States/Default.clapstate"), CancellationToken.None).GetAwaiter().GetResult();
            True(Describe.Success && Describe.Result is not null, $"CLAP fixture description failed: {Describe.Failure?.Kind} {Describe.Failure?.Message}");
            var Description = Describe.Result!;
            Equal(1, Description.Parameters.Count);
            Equal("Gain", Description.Parameters[0].Name);
            Equal(PluginValueEncoding.Plain, Description.Parameters[0].ValueEncoding);
            True(Description.SupportsState && Description.CapturedState is not null, "CLAP state support or capture was not reported.");
            Equal(32u, Description.ReportedLatencySamples!.Value);
            Equal(128UL, Description.ReportedTailSamples!.Value);
            True(Description.SupportsOfflineRender, "CLAP offline render mode was not accepted.");
            Equal(1, Description.AudioPorts.Count(Item => !Item.IsInput));
            Equal(1, Description.NotePorts.Count(Item => Item.IsInput));

            var Loader = new ProjectLoader();
            var Project = Loader.Load(GetFixturePath("Phase1"));
            var ProjectPath = System.IO.Path.Combine(TemporaryDirectory, "Project.json");
            File.WriteAllText(ProjectPath, Loader.Format(Project));
            var Compiler = new ProjectCompiler(new ProjectValidator());
            var Plan = Compiler.Compile(Project, "Profile.Preview");
            var Track = Plan.Tracks.First(Item => Item.Notes.Count > 0);
            var RenderService = new PluginInspectionService(new ProjectWorkspace(TemporaryDirectory), Options, Loader, Compiler);
            var Rendered = RenderService.RenderTrackAsync(new PluginTrackRenderRequest(
                "Project.json",
                Loader.GetCompositionHash(Project),
                Track.Id,
                "Fixture",
                "Probe.clap",
                "Clap",
                "org.musicmcp.fixture.instrument",
                "Renders/PluginTrack.wav",
                "Profile.Preview",
                FirstResult.Module.ModuleSha256,
                "States/Default.clapstate",
                Description.CapturedState!.Sha256,
                new Dictionary<string, double>(StringComparer.Ordinal) { ["1"] = 0.3 },
                1), CancellationToken.None).GetAwaiter().GetResult();
            True(Rendered.Success && Rendered.Result is not null, $"CLAP fixture render failed: {Rendered.Failure?.Kind} {Rendered.Failure?.Message}");
            var RenderResult = Rendered.Result!;
            True(RenderResult.Peak > 0.01f && RenderResult.Peak <= 0.31f, "CLAP fixture render peak is unexpected.");
            Equal(32u, RenderResult.Provenance.ReportedLatencySamples);
            Equal(128UL, RenderResult.Provenance.Tail.ReportedSamples!.Value);
            Equal(128UL, RenderResult.Provenance.Tail.RenderedSamples);
            Equal(Track.LengthSamples + 128, RenderResult.OutputFrames);
            var PluginAudio = WavFile.Read(System.IO.Path.Combine(TemporaryDirectory, "Renders", "PluginTrack.wav"));
            Equal(RenderResult.OutputFrames, (long)PluginAudio.Length);
            Near(RenderResult.Peak, PluginAudio.Left.Zip(PluginAudio.Right, (Left, Right) => Math.Max(Math.Abs(Left), Math.Abs(Right))).Max(), 0.000001f);

            var EffectDescriptor = FirstResult.Plugins.Single(Item => Item.Descriptor.Identity.PluginId == "org.musicmcp.fixture.effect").Descriptor;
            var EffectBinding = new PluginRenderBinding
            {
                Format = "Clap",
                PluginId = EffectDescriptor.Identity.PluginId,
                PackageSha256 = FirstResult.Module.PackageSha256!,
                BinarySha256 = FirstResult.Module.ModuleSha256,
                PackageManifestFormat = FirstResult.Module.PackageManifestFormat,
                DescriptorFormat = EffectDescriptor.DescriptorFormat,
                DescriptorSha256 = EffectDescriptor.DescriptorSha256,
                Parameters = new Dictionary<string, double>(StringComparer.Ordinal) { ["1"] = 0.5 },
            };
            var EffectOutput = System.IO.Path.Combine(TemporaryDirectory, "Renders", "PluginEffect.wav");
            var EffectPlan = Plan with
            {
                Automation = Plan.Automation.Append(new CompiledAutomationLane(
                    "Automation.ProbeEffect",
                    "Bus.Master/Mixer/Inserts/Effect.Probe/PluginParameter/1",
                    "Linear",
                    [new CompiledAutomationPoint(0, 0.2), new CompiledAutomationPoint(Math.Min(Plan.LengthSamples, 4_096), 0.8)])).ToArray(),
            };
            var EffectRender = RenderService.RenderEffectAsync(
                EffectPlan,
                "Bus.Master",
                new CompiledEffect("Effect.Probe", "Plugin", new Dictionary<string, double>(), Plugin: EffectBinding),
                System.IO.Path.Combine(TemporaryDirectory, "Renders", "PluginTrack.wav"),
                EffectOutput,
                RenderResult.OutputFrames + 128,
                new Dictionary<string, ProjectAsset>(),
                512,
                CancellationToken.None).GetAwaiter().GetResult();
            Equal(RenderResult.OutputFrames + 128, EffectRender.Response.OutputFrames);
            Equal(32u, EffectRender.Response.Provenance!.ReportedLatencySamples);
            Equal(128UL, EffectRender.Response.Provenance.Tail.RenderedSamples);
            True(EffectRender.Response.Peak > 0.001f, "CLAP effect render was silent.");
            True(File.Exists(EffectOutput), "CLAP effect output was not published.");

            BuildClapFixture(System.IO.Path.Combine(TemporaryDirectory, "Nan.clap"), "Nan");
            var NanScan = Service.ScanAsync(new PluginScanRequest("Fixture", "Nan.clap", "Clap"), CancellationToken.None).GetAwaiter().GetResult();
            True(NanScan.Success && NanScan.Result is not null, "NaN CLAP fixture could not be scanned.");
            var NanResult = NanScan.Result!;
            var NanDependencies = NanResult.Plugins.Select(Item => new PluginDependencyEntry(
                Item.Descriptor.Identity,
                new PluginModuleIdentity(NanResult.Module.ModuleSha256, Item.Descriptor.DescriptorSha256, NanResult.Module.Platform, NanResult.Module.Architecture, NanResult.Module.PackageSha256, NanResult.Module.PackageManifestFormat),
                Item.Descriptor.Version));
            File.WriteAllText(
                System.IO.Path.Combine(TemporaryDirectory, PluginDependencyStore.LockFileName),
                JsonSerializer.Serialize(new PluginDependencyLock(PluginProtocolVersion.Current, DependencyEntries.Concat(NanDependencies).ToArray()), PluginProtocolJson.CreateOptions(true)));
            var NanRender = RenderService.RenderTrackAsync(new PluginTrackRenderRequest(
                "Project.json", Loader.GetCompositionHash(Project), Track.Id, "Fixture", "Nan.clap", "Clap", "org.musicmcp.fixture.instrument",
                "Renders/Nan.wav", "Profile.Preview", NanResult.Module.ModuleSha256, MaximumTailSeconds: 1), CancellationToken.None).GetAwaiter().GetResult();
            True(!NanRender.Success && NanRender.Failure?.Kind == PluginFailureKind.ProcessingFailed, "NaN-producing CLAP fixture was not rejected as ProcessingFailed.");
            True(!File.Exists(System.IO.Path.Combine(TemporaryDirectory, "Renders", "Nan.wav")), "Failed plugin render published a WAV.");

            var Changed = Service.ScanAsync(new PluginScanRequest("Fixture", "Probe.clap", "Clap", new string('0', 64)), CancellationToken.None).GetAwaiter().GetResult();
            True(!Changed.Success && Changed.Failure?.Kind == PluginFailureKind.ModuleChanged, "Expected-hash mismatch did not return ModuleChanged.");
            Throws<UnauthorizedAccessException>(() => Service.ScanAsync(new PluginScanRequest("Fixture", "../Probe.clap", "Clap"), CancellationToken.None).GetAwaiter().GetResult());

            BuildClapFixture(System.IO.Path.Combine(TemporaryDirectory, "Hang.clap"), "Hang");
            var Hung = Service.ScanAsync(new PluginScanRequest("Fixture", "Hang.clap", "Clap", TimeoutMilliseconds: 250), CancellationToken.None).GetAwaiter().GetResult();
            True(!Hung.Success && Hung.Failure?.Kind == PluginFailureKind.WorkerTimedOut, "Hanging CLAP fixture was not terminated at its deadline.");

            BuildClapFixture(System.IO.Path.Combine(TemporaryDirectory, "Crash.clap"), "Crash");
            var Crashed = Service.ScanAsync(new PluginScanRequest("Fixture", "Crash.clap", "Clap"), CancellationToken.None).GetAwaiter().GetResult();
            True(!Crashed.Success && Crashed.Failure?.Kind == PluginFailureKind.WorkerCrashed, "Crashing CLAP fixture did not produce WorkerCrashed.");
        }
        finally
        {
            Directory.Delete(TemporaryDirectory, true);
        }
    }

    private static void BuildClapFixture(string OutputPath, string Behavior)
    {
        var BuildScript = System.IO.Path.Combine(GetRepositoryRoot(), "tests", "fixtures", "ClapProbe", "BuildFixture.ps1");
        var Start = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        Start.ArgumentList.Add("-NoProfile");
        Start.ArgumentList.Add("-ExecutionPolicy");
        Start.ArgumentList.Add("Bypass");
        Start.ArgumentList.Add("-File");
        Start.ArgumentList.Add(BuildScript);
        Start.ArgumentList.Add("-OutputPath");
        Start.ArgumentList.Add(OutputPath);
        Start.ArgumentList.Add("-Behavior");
        Start.ArgumentList.Add(Behavior);
        using var Compiler = Process.Start(Start) ?? throw new InvalidOperationException("Could not start CLAP fixture compiler.");
        if (!Compiler.WaitForExit(60_000))
        {
            Compiler.Kill(true);
            throw new TimeoutException("CLAP fixture compilation exceeded 60 seconds.");
        }

        var Output = Compiler.StandardOutput.ReadToEnd();
        var Error = Compiler.StandardError.ReadToEnd();
        True(Compiler.ExitCode == 0, $"CLAP fixture compilation failed: {Output} {Error}");
    }

    private static void TestReparseBoundary()
    {
        var TemporaryDirectory = GetTemporaryDirectory();
        var ExternalDirectory = GetTemporaryDirectory();
        var LinkPath = System.IO.Path.Combine(TemporaryDirectory, "Linked");
        try
        {
            File.WriteAllText(System.IO.Path.Combine(ExternalDirectory, "Secret.txt"), "outside");
            try
            {
                Directory.CreateSymbolicLink(LinkPath, ExternalDirectory);
            }
            catch (Exception Exception) when (Exception is UnauthorizedAccessException or PlatformNotSupportedException or IOException)
            {
                Console.WriteLine("[MusicMcp:Tests] SKIP symbolic-link creation is unavailable on this host.");
                return;
            }

            var Workspace = new WorkspaceFileSystem(TemporaryDirectory);
            Throws<UnauthorizedAccessException>(() => Workspace.ResolveExistingFile("Linked/Secret.txt"));
        }
        finally
        {
            if (Directory.Exists(LinkPath))
            {
                Directory.Delete(LinkPath);
            }

            Directory.Delete(TemporaryDirectory, true);
            Directory.Delete(ExternalDirectory, true);
        }
    }

    private static ProjectDocument LoadFixture() => new ProjectLoader().Load(GetFixturePath("Phase1"));

    private static RenderPlan GetPlan() => new ProjectCompiler(new ProjectValidator()).Compile(LoadFixture(), "Profile.Preview");

    private static string GetFixturePath(string Phase)
    {
        return System.IO.Path.Combine(GetRepositoryRoot(), "examples", Phase, "Project.json");
    }

    private static string GetSchemaPath(string Name) => System.IO.Path.Combine(GetRepositoryRoot(), "schemas", Name);

    private static string GetRepositoryRoot()
    {
        var DirectoryPath = new DirectoryInfo(AppContext.BaseDirectory);
        while (DirectoryPath is not null && !File.Exists(System.IO.Path.Combine(DirectoryPath.FullName, "MusicMCP.slnx")))
        {
            DirectoryPath = DirectoryPath.Parent;
        }

        return DirectoryPath?.FullName ?? throw new DirectoryNotFoundException("Repository root was not found.");
    }

    private static string GetTemporaryDirectory()
    {
        var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"MusicMcp.Tests.{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path);
        return Path;
    }

    private static IReadOnlyList<MidiNoteSnapshot> ReadMidiNotes(IEnumerable<TrackChunk> Chunks)
    {
        var Result = new List<MidiNoteSnapshot>();
        foreach (var Chunk in Chunks)
        {
            long Tick = 0;
            var Active = new Dictionary<(byte Channel, byte Note), Queue<(long Tick, int Velocity)>>();
            foreach (var Event in Chunk.Events)
            {
                Tick += Event.DeltaTime;
                if (Event is NoteOnEvent NoteOn && (byte)NoteOn.Velocity > 0)
                {
                    var Key = ((byte)NoteOn.Channel, (byte)NoteOn.NoteNumber);
                    if (!Active.TryGetValue(Key, out var Queue))
                    {
                        Queue = new Queue<(long Tick, int Velocity)>();
                        Active.Add(Key, Queue);
                    }

                    Queue.Enqueue((Tick, (byte)NoteOn.Velocity));
                }
                else if (Event is NoteOffEvent NoteOff || Event is NoteOnEvent { Velocity: var Velocity } && (byte)Velocity == 0)
                {
                    var Channel = Event is NoteOffEvent Off ? (byte)Off.Channel : (byte)((NoteOnEvent)Event).Channel;
                    var Note = Event is NoteOffEvent OffEvent ? (byte)OffEvent.NoteNumber : (byte)((NoteOnEvent)Event).NoteNumber;
                    var Key = (Channel, Note);
                    if (!Active.TryGetValue(Key, out var Queue) || Queue.Count == 0)
                    {
                        throw new InvalidDataException("MIDI note-off has no matching note-on.");
                    }

                    var Start = Queue.Dequeue();
                    Result.Add(new MidiNoteSnapshot(Note, Start.Velocity, Start.Tick, Tick - Start.Tick));
                }
            }
        }

        return Result;
    }

    private static void True(bool Condition, string Message)
    {
        if (!Condition)
        {
            throw new InvalidOperationException(Message);
        }
    }

    private static void Equal<T>(T Expected, T Actual) where T : notnull
    {
        if (!EqualityComparer<T>.Default.Equals(Expected, Actual))
        {
            throw new InvalidOperationException($"Expected '{Expected}' but received '{Actual}'.");
        }
    }

    private static void Near(float Expected, float Actual, float Tolerance)
    {
        if (Math.Abs(Expected - Actual) > Tolerance)
        {
            throw new InvalidOperationException($"Expected {Expected} ± {Tolerance} but received {Actual}.");
        }
    }

    private static void Throws<TException>(Action Action) where TException : Exception
    {
        try
        {
            Action();
        }
        catch (TException)
        {
            return;
        }

        throw new InvalidOperationException($"Expected exception {typeof(TException).Name}.");
    }

    private static string GetHash(string Path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path)));

    private sealed record MidiNoteSnapshot(int MidiNote, int Velocity, long StartTick, long DurationTicks);
}
