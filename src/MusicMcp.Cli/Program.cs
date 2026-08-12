using System.Text.Json;
using System.Diagnostics;
using MusicMcp.Analysis;
using MusicMcp.Application;
using MusicMcp.Audio;
using MusicMcp.Compiler;
using MusicMcp.Midi;
using MusicMcp.Interchange;
using MusicMcp.ProjectModel;
using MusicMcp.Renderers.FluidSynth;
using MusicMcp.Renderers.Abstractions;
using MusicMcp.Renderers.Builtin;
using MusicMcp.Renderers.LayeredSampler;
using MusicMcp.Renderers.Wavetable;
using MusicMcp.Renderers.Samples;
using MusicMcp.Validation;

namespace MusicMcp.Cli;

public static class Program
{
    private static readonly JsonSerializerOptions OutputOptions = new() { WriteIndented = true };

    public static async Task<int> Main(string[] Arguments)
    {
        if (Arguments.Length == 0 || Arguments[0] is "Help" or "--Help" or "-h")
        {
            WriteHelp();
            return Arguments.Length == 0 ? 2 : 0;
        }

        try
        {
            return Arguments[0] switch
            {
                "Validate" => Validate(Arguments),
                "Inspect" => Inspect(Arguments),
                "ExportMidi" => ExportMidi(Arguments),
                "InspectMidi" => InspectMidi(Arguments),
                "Render" => await RenderAsync(Arguments),
                "Analyze" => await AnalyzeAsync(Arguments),
                "Catalog" => Catalog(Arguments),
                "InspectAudioAssets" => InspectAudioAssets(Arguments),
                "InspectSfz" => InspectSfz(Arguments),
                "ExportInterchange" => ExportInterchange(Arguments),
                "Benchmark" => Benchmark(Arguments),
                _ => UnknownCommand(Arguments[0]),
            };
        }
        catch (ProjectCompilationException Exception)
        {
            Console.Error.WriteLine("[MusicMcp:Compiler] Project compilation failed.");
            Console.WriteLine(JsonSerializer.Serialize(Exception.Diagnostics, OutputOptions));
            return 3;
        }
        catch (Exception Exception)
        {
            Console.Error.WriteLine($"[MusicMcp:Cli] {Exception.Message}");
            return 1;
        }
    }

    private static int Validate(string[] Arguments)
    {
        RequireCount(Arguments, 2, "Validate <Project.json> [--RenderReady] [--Profile <Id>]");
        var Loader = new ProjectLoader();
        var ProjectPath = Path.GetFullPath(Arguments[1]);
        var Project = Loader.Load(ProjectPath);
        var RenderReady = Arguments.Contains("--RenderReady", StringComparer.Ordinal);
        var ProfileId = GetOption(Arguments, "--Profile");
        var Result = new ProjectValidator().Validate(Project, ProjectPath, RenderReady, ProfileId);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Result.IsValid,
            Revision = Loader.GetCompositionHash(Project),
            Result.Diagnostics,
        }, OutputOptions));
        return Result.IsValid ? 0 : 3;
    }

    private static int Inspect(string[] Arguments)
    {
        RequireCount(Arguments, 2, "Inspect <Project.json> [--Profile <Id>]");
        var Loader = new ProjectLoader();
        var Project = Loader.Load(Path.GetFullPath(Arguments[1]));
        var Compiler = new ProjectCompiler(new ProjectValidator());
        var Plan = Compiler.Compile(Project, GetOption(Arguments, "--Profile"));
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Project.ProjectId,
            Project.Metadata.Title,
            Revision = Loader.GetCompositionHash(Project),
            Plan.ProfileId,
            Plan.SampleRate,
            Plan.PulsesPerQuarter,
            Plan.LengthSamples,
            DurationSeconds = Plan.LengthSamples / (double)Plan.SampleRate,
            Tracks = Plan.Tracks.Select(Item => new { Item.Id, Item.Name, Item.Kind, NoteCount = Item.Notes.Count, AudioClipCount = Item.AudioClips.Count, Item.LengthSamples }),
            Buses = Plan.Buses.Select(Item => new { Item.Id, Item.Name }),
            Sections = Plan.Sections,
            TempoChanges = Plan.TempoMap,
            MeterChanges = Plan.MeterMap,
        }, OutputOptions));
        return 0;
    }

    private static int ExportMidi(string[] Arguments)
    {
        RequireCount(Arguments, 3, "ExportMidi <Project.json> <Output.mid> [--Profile <Id>]");
        var Loader = new ProjectLoader();
        var Project = Loader.Load(Path.GetFullPath(Arguments[1]));
        var Plan = new ProjectCompiler(new ProjectValidator()).Compile(Project, GetOption(Arguments, "--Profile"));
        var OutputPath = Path.GetFullPath(Arguments[2]);
        new MidiExporter().WriteSong(Plan, OutputPath);
        Console.WriteLine(JsonSerializer.Serialize(new { OutputPath, TrackCount = Plan.Tracks.Count }, OutputOptions));
        return 0;
    }

    private static int InspectMidi(string[] Arguments)
    {
        RequireCount(Arguments, 2, "InspectMidi <Input.mid>");
        var Inspection = new MidiImporter().Inspect(Path.GetFullPath(Arguments[1]));
        Console.WriteLine(JsonSerializer.Serialize(Inspection, OutputOptions));
        return 0;
    }

    private static async Task<int> RenderAsync(string[] Arguments)
    {
        RequireCount(Arguments, 3, "Render <Project.json> <OutputDirectory> [--FluidSynth <Path>] [--Profile <Id>]");
        var Loader = new ProjectLoader();
        var Validator = new ProjectValidator();
        var Compiler = new ProjectCompiler(Validator);
        var Midi = new MidiExporter();
        var Renderer = new FluidSynthRenderer(Midi);
        var PluginWorker = GetOption(Arguments, "--PluginWorker") ?? Environment.GetEnvironmentVariable("MUSICMCP_PLUGIN_WORKER");
        var PluginRoots = ParsePluginRoots(GetOption(Arguments, "--PluginRoots") ?? Environment.GetEnvironmentVariable("MUSICMCP_PLUGIN_ROOTS"));
        var Renderers = new List<IInstrumentRenderer> { Renderer, new BuiltinSynthRenderer(), new LayeredSamplerRenderer(new LayeredSamplerVoicePlanner()), new WavetableSynthRenderer() };
        if (!string.IsNullOrWhiteSpace(PluginWorker)) Renderers.Add(new PluginInstrumentRenderer(new RenderServerOptions(GetOption(Arguments, "--FluidSynth") ?? "fluidsynth", GetOption(Arguments, "--Ffmpeg"), PluginWorker, PluginRoots)));
        IInstrumentRenderer[] InstrumentRenderers = Renderers.ToArray();
        var Options = new RenderServerOptions(GetOption(Arguments, "--FluidSynth") ?? "fluidsynth", GetOption(Arguments, "--Ffmpeg"), PluginWorker, PluginRoots);
        var PluginService = string.IsNullOrWhiteSpace(PluginWorker) ? null : new PluginInspectionService(new ProjectWorkspace(Path.GetDirectoryName(Path.GetFullPath(Arguments[1]))!), Options);
        var Service = new RenderService(Loader, Validator, Compiler, Midi, InstrumentRenderers, new SampleRenderer(), new StreamingMixer(), new AudioAnalyzer(), new FfmpegTool(), new RenderResourceEstimator(), new InstrumentRenderCache(), PluginService);
        var Executable = GetOption(Arguments, "--FluidSynth") ?? "fluidsynth";
        using var CancellationSource = new CancellationTokenSource();
        Console.CancelKeyPress += (_, Event) =>
        {
            Event.Cancel = true;
            CancellationSource.Cancel();
        };
        var Outcome = await Service.RenderAsync(new RenderRequest(
            Path.GetFullPath(Arguments[1]),
            Path.GetFullPath(Arguments[2]),
            Executable,
            GetOption(Arguments, "--Profile"),
            GetOption(Arguments, "--Section"),
            GetIntegerOption(Arguments, "--StartBar"),
            GetIntegerOption(Arguments, "--EndBar"),
            Arguments.Contains("--Flac", StringComparer.Ordinal),
            GetOption(Arguments, "--Ffmpeg"),
            Arguments.Contains("--Loudness", StringComparer.Ordinal),
            (GetIntegerOption(Arguments, "--MaximumMemoryMb") ?? 1536) * 1024L * 1024L,
            CacheMode: Arguments.Contains("--NoCache", StringComparer.Ordinal) ? "Bypass" : "Use"), CancellationSource.Token);
        Console.WriteLine(JsonSerializer.Serialize(Outcome, OutputOptions));
        if (Outcome.Peak > 1f)
        {
            Console.Error.WriteLine($"[MusicMcp:Audio] Master peak {Outcome.Peak:F4} exceeds full scale; float WAV was preserved without clipping.");
        }

        return 0;
    }

    private static async Task<int> AnalyzeAsync(string[] Arguments)
    {
        RequireCount(Arguments, 2, "Analyze <Audio.wav> [--Project <Project.json>] [--Ffmpeg <Path>]");
        var AudioPath = Path.GetFullPath(Arguments[1]);
        IReadOnlyList<CompiledSection> Sections = [];
        var ProjectPath = GetOption(Arguments, "--Project");
        if (ProjectPath is not null)
        {
            var Project = new ProjectLoader().Load(Path.GetFullPath(ProjectPath));
            Sections = new ProjectCompiler(new ProjectValidator()).Compile(Project).Sections;
        }

        var Analysis = new AudioAnalyzer().AnalyzeFile(AudioPath, Sections);
        var FfmpegPath = GetOption(Arguments, "--Ffmpeg");
        if (FfmpegPath is not null)
        {
            var Tool = new FfmpegTool();
            var Capabilities = await Tool.GetCapabilitiesAsync(FfmpegPath, CancellationToken.None);
            Analysis = Analysis with { Loudness = await Tool.AnalyzeLoudnessAsync(Capabilities, AudioPath, CancellationToken.None) };
        }

        Console.WriteLine(JsonSerializer.Serialize(Analysis, OutputOptions));
        return 0;
    }

    private static int Catalog(string[] Arguments)
    {
        RequireCount(Arguments, 2, "Catalog <Project.json>");
        var Catalog = new AssetCatalogService(new ProjectLoader()).GetCatalog(Path.GetFullPath(Arguments[1]));
        Console.WriteLine(JsonSerializer.Serialize(Catalog, OutputOptions));
        return 0;
    }

    private static int InspectAudioAssets(string[] Arguments)
    {
        RequireCount(Arguments, 2, "InspectAudioAssets <Project.json> [--Analyze] [--Maximum <N>]");
        var FullProjectPath = Path.GetFullPath(Arguments[1]);
        var Service = new SamplerAuthoringService(new ProjectLoader(), new AudioAnalyzer());
        var Result = Service.InspectAudioAssets(FullProjectPath, new AudioAssetInspectRequest(
            Path.GetFileName(FullProjectPath),
            MaximumAssets: GetIntegerOption(Arguments, "--Maximum") ?? 64,
            AnalyzeSignal: Arguments.Contains("--Analyze", StringComparer.Ordinal)));
        Console.WriteLine(JsonSerializer.Serialize(Result, OutputOptions));
        return 0;
    }

    private static int InspectSfz(string[] Arguments)
    {
        RequireCount(Arguments, 3, "InspectSfz <Project.json> <ProjectRelative.sfz> [--Maximum <N>]");
        var FullProjectPath = Path.GetFullPath(Arguments[1]);
        var Service = new SamplerAuthoringService(new ProjectLoader(), new AudioAnalyzer());
        var Result = Service.InspectSfz(FullProjectPath, new SfzInspectRequest(
            Path.GetFileName(FullProjectPath),
            Arguments[2],
            GetIntegerOption(Arguments, "--Maximum") ?? 256));
        Console.WriteLine(JsonSerializer.Serialize(Result, OutputOptions));
        return 0;
    }

    private static int ExportInterchange(string[] Arguments)
    {
        RequireCount(Arguments, 4, "ExportInterchange <Project.json> <MusicXml|DawProject> <Output> [--Profile <Id>]");
        var ProjectPath = Path.GetFullPath(Arguments[1]);
        var OutputPath = Path.GetFullPath(Arguments[3]);
        if (File.Exists(OutputPath))
        {
            throw new IOException($"Interchange output already exists: {OutputPath}");
        }

        var Loader = new ProjectLoader();
        var Project = Loader.Load(ProjectPath);
        var Plan = new ProjectCompiler(new ProjectValidator()).Compile(Project, GetOption(Arguments, "--Profile"));
        var Exporter = new InterchangeExporter(new MusicXmlExporter(), new DawProjectExporter());
        var Artifact = Exporter.Export(Project, Plan, Path.GetDirectoryName(ProjectPath)!, Arguments[2], OutputPath);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            OutputPath,
            Revision = Loader.GetCompositionHash(Project),
            Sha256 = MusicMcp.IO.FileHash.GetSha256(OutputPath),
            ByteSize = new FileInfo(OutputPath).Length,
            Artifact,
        }, OutputOptions));
        return 0;
    }

    private static int Benchmark(string[] Arguments)
    {
        RequireCount(Arguments, 2, "Benchmark <Project.json> [--Iterations <N>]");
        var Iterations = GetIntegerOption(Arguments, "--Iterations") ?? 10;
        if (Iterations is < 1 or > 1_000)
        {
            throw new ArgumentOutOfRangeException(nameof(Arguments), "Iterations must be between 1 and 1000.");
        }

        var Loader = new ProjectLoader();
        var Project = Loader.Load(Path.GetFullPath(Arguments[1]));
        var Compiler = new ProjectCompiler(new ProjectValidator());
        var Plan = Compiler.Compile(Project);
        var Stopwatch = System.Diagnostics.Stopwatch.StartNew();
        for (var Iteration = 0; Iteration < Iterations; Iteration++)
        {
            Plan = Compiler.Compile(Project);
        }

        Stopwatch.Stop();
        var Profile = Project.RenderProfiles.Single(Item => Item.Id == Plan.ProfileId);
        var Estimate = new RenderResourceEstimator().Estimate(Plan, Profile.BitDepth, Profile.BlockSize);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Project.ProjectId,
            Iterations,
            AverageCompileMilliseconds = Stopwatch.Elapsed.TotalMilliseconds / Iterations,
            TotalNotes = Plan.Tracks.Sum(Item => Item.Notes.Count),
            Estimate.DurationSeconds,
            Estimate.TrackCount,
            Estimate.BusStemCount,
            EstimatedPeakMemoryMiB = Estimate.EstimatedPeakMemoryBytes / (1024d * 1024),
            EstimatedArtifactMiB = Estimate.EstimatedArtifactBytes / (1024d * 1024),
            StreamingWorkingSetIsSongLengthIndependent = true,
        }, OutputOptions));
        return 0;
    }

    private static string? GetOption(string[] Arguments, string Name)
    {
        var Index = Array.IndexOf(Arguments, Name);
        if (Index < 0)
        {
            return null;
        }

        if (Index + 1 >= Arguments.Length)
        {
            throw new ArgumentException($"Option {Name} requires a value.");
        }

        return Arguments[Index + 1];
    }

    private static int? GetIntegerOption(string[] Arguments, string Name)
    {
        var Value = GetOption(Arguments, Name);
        if (Value is null)
        {
            return null;
        }

        return int.TryParse(Value, out var Result) ? Result : throw new ArgumentException($"Option {Name} requires an integer value.");
    }

    private static IReadOnlyList<PluginRootOption> ParsePluginRoots(string? Value)
    {
        if (string.IsNullOrWhiteSpace(Value)) return [];
        return Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Item =>
        {
            var Separator = Item.IndexOf('=');
            if (Separator is < 1 || Separator == Item.Length - 1) throw new ArgumentException("--PluginRoots entries must use Id=Path separated by semicolons.");
            return new PluginRootOption(Item[..Separator], Item[(Separator + 1)..]);
        }).ToArray();
    }

    private static void RequireCount(string[] Arguments, int Minimum, string Usage)
    {
        if (Arguments.Length < Minimum)
        {
            throw new ArgumentException($"Usage: MusicMcp.Cli {Usage}");
        }
    }

    private static int UnknownCommand(string Command)
    {
        Console.Error.WriteLine($"[MusicMcp:Cli] Unknown command '{Command}'.");
        WriteHelp();
        return 2;
    }

    private static void WriteHelp()
    {
        Console.WriteLine("MusicMCP CLI");
        Console.WriteLine("  Validate <Project.json> [--RenderReady] [--Profile <Id>]");
        Console.WriteLine("  Inspect <Project.json> [--Profile <Id>]");
        Console.WriteLine("  ExportMidi <Project.json> <Output.mid> [--Profile <Id>]");
        Console.WriteLine("  InspectMidi <Input.mid>");
        Console.WriteLine("  Render <Project.json> <OutputDirectory> [--FluidSynth <Path>] [--PluginWorker <Path> --PluginRoots <Id=Path;...>] [--Profile <Id>] [--Section <Id> | --StartBar <N> --EndBar <N>] [--Flac --Ffmpeg <Path>] [--Loudness] [--MaximumMemoryMb <N>] [--NoCache]");
        Console.WriteLine("  Analyze <Audio.wav> [--Project <Project.json>] [--Ffmpeg <Path>]");
        Console.WriteLine("  Catalog <Project.json>");
        Console.WriteLine("  InspectAudioAssets <Project.json> [--Analyze] [--Maximum <N>]");
        Console.WriteLine("  InspectSfz <Project.json> <ProjectRelative.sfz> [--Maximum <N>]");
        Console.WriteLine("  ExportInterchange <Project.json> <MusicXml|DawProject> <Output> [--Profile <Id>]");
        Console.WriteLine("  Benchmark <Project.json> [--Iterations <N>]");
    }
}
