using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Text.Json.Serialization.Metadata;
using MusicMcp.Analysis;
using MusicMcp.Application;
using MusicMcp.Audio;
using MusicMcp.Compiler;
using MusicMcp.Composition;
using MusicMcp.Midi;
using MusicMcp.Interchange;
using MusicMcp.ProjectModel;
using MusicMcp.Renderers.FluidSynth;
using MusicMcp.Renderers.Abstractions;
using MusicMcp.Renderers.Builtin;
using MusicMcp.Renderers.LayeredSampler;
using MusicMcp.Renderers.Samples;
using MusicMcp.Renderers.Wavetable;
using MusicMcp.Validation;

namespace MusicMcp.Server;

public static class Program
{
    public static async Task Main(string[] Arguments)
    {
        var Builder = Host.CreateApplicationBuilder(Arguments);
        Builder.Logging.ClearProviders();
        Builder.Logging.AddConsole(Options => Options.LogToStandardErrorThreshold = LogLevel.Trace);

        var Root = GetOption(Arguments, "--ProjectRoot") ?? Environment.GetEnvironmentVariable("MUSICMCP_PROJECT_ROOT") ?? Environment.CurrentDirectory;
        var FluidSynth = GetOption(Arguments, "--FluidSynth") ?? Environment.GetEnvironmentVariable("MUSICMCP_FLUIDSYNTH") ?? "fluidsynth";
        var Ffmpeg = GetOption(Arguments, "--Ffmpeg") ?? Environment.GetEnvironmentVariable("MUSICMCP_FFMPEG");
        var PluginWorker = GetOption(Arguments, "--PluginWorker") ?? Environment.GetEnvironmentVariable("MUSICMCP_PLUGIN_WORKER");
        var PluginRoots = ParsePluginRoots(GetOption(Arguments, "--PluginRoots") ?? Environment.GetEnvironmentVariable("MUSICMCP_PLUGIN_ROOTS"));

        Builder.Services.AddSingleton(new ProjectWorkspace(Root));
        Builder.Services.AddSingleton(new RenderServerOptions(FluidSynth, Ffmpeg, PluginWorker, PluginRoots));
        Builder.Services.AddSingleton<ProjectLoader>();
        Builder.Services.AddSingleton<ProjectValidator>();
        Builder.Services.AddSingleton<ProjectCompiler>();
        Builder.Services.AddSingleton<MidiExporter>();
        Builder.Services.AddSingleton<MidiImporter>();
        Builder.Services.AddSingleton<ChordVoicer>();
        Builder.Services.AddSingleton<PatternTransformer>();
        Builder.Services.AddSingleton<BeatMaterializer>();
        Builder.Services.AddSingleton<MusicXmlExporter>();
        Builder.Services.AddSingleton<DawProjectExporter>();
        Builder.Services.AddSingleton<InterchangeExporter>();
        Builder.Services.AddSingleton<MusicXmlImporter>();
        Builder.Services.AddSingleton<DawProjectImporter>();
        Builder.Services.AddSingleton<InterchangeImporter>();
        Builder.Services.AddSingleton<FluidSynthRenderer>();
        Builder.Services.AddSingleton<BuiltinSynthRenderer>();
        Builder.Services.AddSingleton<LayeredSamplerVoicePlanner>();
        Builder.Services.AddSingleton<LayeredSamplerRenderer>();
        Builder.Services.AddSingleton<WavetableSynthRenderer>();
        Builder.Services.AddSingleton<PluginInstrumentRenderer>();
        Builder.Services.AddSingleton<IInstrumentRenderer>(Provider => Provider.GetRequiredService<FluidSynthRenderer>());
        Builder.Services.AddSingleton<IInstrumentRenderer>(Provider => Provider.GetRequiredService<BuiltinSynthRenderer>());
        Builder.Services.AddSingleton<IInstrumentRenderer>(Provider => Provider.GetRequiredService<LayeredSamplerRenderer>());
        Builder.Services.AddSingleton<IInstrumentRenderer>(Provider => Provider.GetRequiredService<WavetableSynthRenderer>());
        Builder.Services.AddSingleton<IInstrumentRenderer>(Provider => Provider.GetRequiredService<PluginInstrumentRenderer>());
        Builder.Services.AddSingleton<SampleRenderer>();
        Builder.Services.AddSingleton<StreamingMixer>();
        Builder.Services.AddSingleton<AudioAnalyzer>();
        Builder.Services.AddSingleton<SamplerAuthoringService>();
        Builder.Services.AddSingleton<FfmpegTool>();
        Builder.Services.AddSingleton<RenderResourceEstimator>();
        Builder.Services.AddSingleton<InstrumentRenderCache>();
        Builder.Services.AddSingleton<RenderService>();
        Builder.Services.AddSingleton<ProjectAgentService>();
        Builder.Services.AddSingleton<PluginInspectionService>();
        Builder.Services.AddSingleton<RenderJobService>();

        var ToolJsonOptions = ProjectLoader.GetOptions(false);
        ToolJsonOptions.TypeInfoResolver = new DefaultJsonTypeInfoResolver();
        Builder.Services.AddMcpServer()
            .WithStdioServerTransport()
            .WithTools<MusicTools>(ToolJsonOptions)
            .WithResources<MusicResources>();

        await Builder.Build().RunAsync();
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
            throw new ArgumentException($"{Name} requires a value.");
        }

        return Arguments[Index + 1];
    }

    private static IReadOnlyList<PluginRootOption> ParsePluginRoots(string? Value)
    {
        if (string.IsNullOrWhiteSpace(Value)) return [];
        var Results = new List<PluginRootOption>();
        foreach (var Entry in Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var Separator = Entry.IndexOf('=');
            if (Separator is < 1 || Separator == Entry.Length - 1) throw new ArgumentException("Each --PluginRoots entry must use Id=AbsolutePath; entries are separated by semicolons.");
            Results.Add(new PluginRootOption(Entry[..Separator], Entry[(Separator + 1)..]));
        }

        return Results;
    }
}
