using ModelContextProtocol.Client;
using System.Text.Json;

namespace MusicMcp.McpSmoke;

public static class Program
{
    public static async Task<int> Main(string[] Arguments)
    {
        var RepositoryRoot = Arguments.Length > 0 ? Path.GetFullPath(Arguments[0]) : FindRepositoryRoot();
        var ServerProject = Path.Combine(RepositoryRoot, "src", "MusicMcp.Server", "MusicMcp.Server.csproj");
        var Transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "MusicMCP smoke test",
            Command = "dotnet",
            Arguments = [
                "run", "--no-build", "--configuration", "Release", "--project", ServerProject,
                "--", "--ProjectRoot", RepositoryRoot,
            ],
            WorkingDirectory = RepositoryRoot,
        });

        await using var Client = await McpClient.CreateAsync(Transport);
        var Tools = await Client.ListToolsAsync();
        string[] ExpectedTools = [
            "AudioAnalyze", "AudioAssetInspect", "BeatWrite", "CacheInspect", "CachePrune", "CatalogSearch", "ChordWrite", "InstrumentCatalog", "InterchangeCapabilities", "InterchangeExport", "InterchangeImport", "InterchangeImportInspect", "MidiExport", "MidiImport", "MidiInspect", "MusicTransform", "MusicWrite",
            "PluginDescribe", "PluginEffectRender", "PluginHostCapabilities", "PluginInspect", "PluginScanModule", "PluginTrackRender", "ProjectApply", "ProjectCreate", "ProjectInspect", "ProjectValidate", "RenderCancel", "RenderGet", "RenderStart", "SamplerMapGenerate", "SfzImport", "SfzInspect",
        ];
        var ActualTools = Tools.Select(Item => Item.Name).OrderBy(Item => Item, StringComparer.Ordinal).ToArray();
        if (!ExpectedTools.SequenceEqual(ActualTools, StringComparer.Ordinal))
        {
            throw new InvalidOperationException($"Unexpected MCP tools: {string.Join(", ", ActualTools)}");
        }

        var Result = await Client.CallToolAsync("ProjectInspect", new Dictionary<string, object?>
        {
            ["ProjectPath"] = "examples/Phase1/Project.json",
            ["MaximumEvents"] = 0,
        });
        if (Result.IsError is true || Result.StructuredContent is null)
        {
            throw new InvalidOperationException("ProjectInspect did not return successful structured content.");
        }

        var InstrumentCatalog = await Client.CallToolAsync("InstrumentCatalog", new Dictionary<string, object?>());
        EnsureSuccess(InstrumentCatalog.IsError, InstrumentCatalog.StructuredContent, "InstrumentCatalog");
        var InstrumentBackends = GetProperty(InstrumentCatalog.StructuredContent!.Value, "Backends");
        if (!InstrumentBackends.EnumerateArray().Any(Item => GetString(Item, "Backend") == "LayeredSampler"))
        {
            throw new InvalidOperationException("InstrumentCatalog omitted LayeredSampler.");
        }
        if (!InstrumentBackends.EnumerateArray().Any(Item => GetString(Item, "Backend") == "WavetableSynth"))
        {
            throw new InvalidOperationException("InstrumentCatalog omitted WavetableSynth.");
        }

        var PluginCapabilities = await Client.CallToolAsync("PluginHostCapabilities", new Dictionary<string, object?>());
        EnsureSuccess(PluginCapabilities.IsError, PluginCapabilities.StructuredContent, "PluginHostCapabilities");

        var InterchangeCapabilities = await Client.CallToolAsync("InterchangeCapabilities", new Dictionary<string, object?>());
        EnsureSuccess(InterchangeCapabilities.IsError, InterchangeCapabilities.StructuredContent, "InterchangeCapabilities");
        var Formats = GetProperty(InterchangeCapabilities.StructuredContent!.Value, "Formats");
        if (Formats.GetArrayLength() != 2)
        {
            throw new InvalidOperationException("InterchangeCapabilities did not expose both formats.");
        }

        var AudioAssets = await Client.CallToolAsync("AudioAssetInspect", new Dictionary<string, object?>
        {
            ["Request"] = new Dictionary<string, object?>
            {
                ["ProjectPath"] = "examples/LayeredSampler/Project.json",
                ["AssetIds"] = new[] { "Asset.Keys.SoftA" },
                ["MaximumAssets"] = 1,
            },
        });
        EnsureSuccess(AudioAssets.IsError, AudioAssets.StructuredContent, "AudioAssetInspect");

        var Sfz = await Client.CallToolAsync("SfzInspect", new Dictionary<string, object?>
        {
            ["Request"] = new Dictionary<string, object?>
            {
                ["ProjectPath"] = "examples/LayeredSampler/Project.json",
                ["SfzPath"] = "Instrument.sfz",
                ["MaximumRegions"] = 2,
            },
        });
        EnsureSuccess(Sfz.IsError, Sfz.StructuredContent, "SfzInspect");
        if (GetProperty(Sfz.StructuredContent!.Value, "ReturnedRegionCount").GetInt32() != 2)
        {
            throw new InvalidOperationException("SfzInspect did not honor its bounded region result.");
        }

        var Rejected = await Client.CallToolAsync("ProjectInspect", new Dictionary<string, object?>
        {
            ["ProjectPath"] = "../Outside.json",
            ["MaximumEvents"] = 0,
        });
        if (Rejected.IsError is not true)
        {
            throw new InvalidOperationException("ProjectInspect did not reject a workspace escape as a tool error.");
        }

        var SmokeRelativeDirectory = $".musicmcp/McpSmoke/{Guid.NewGuid():N}";
        var SmokeFullDirectory = Path.Combine(RepositoryRoot, SmokeRelativeDirectory.Replace('/', Path.DirectorySeparatorChar));
        var ProjectPath = $"{SmokeRelativeDirectory}/Project.json";
        var MidiPath = $"{SmokeRelativeDirectory}/Input.mid";
        var MusicXmlPath = $"{SmokeRelativeDirectory}/Phase1.musicxml";
        try
        {
            var PhaseOneRevision = GetString(Result.StructuredContent!.Value, "Revision");
            var Interchange = await Client.CallToolAsync("InterchangeExport", new Dictionary<string, object?>
            {
                ["Request"] = new Dictionary<string, object?>
                {
                    ["ProjectPath"] = "examples/Phase1/Project.json",
                    ["ExpectedRevision"] = PhaseOneRevision,
                    ["OutputPath"] = MusicXmlPath,
                    ["Format"] = "MusicXml",
                    ["ProfileId"] = "Profile.Preview",
                },
            });
            EnsureSuccess(Interchange.IsError, Interchange.StructuredContent, "InterchangeExport");

            var Created = await Client.CallToolAsync("ProjectCreate", new Dictionary<string, object?>
            {
                ["Request"] = new Dictionary<string, object?>
                {
                    ["ProjectPath"] = ProjectPath,
                    ["Title"] = "MCP musical capability smoke",
                    ["Bpm"] = 120,
                },
            });
            EnsureSuccess(Created.IsError, Created.StructuredContent, "ProjectCreate");
            var Revision = GetString(Created.StructuredContent!.Value, "NewRevision");

            var CacheInspection = await Client.CallToolAsync("CacheInspect", new Dictionary<string, object?>
            {
                ["Request"] = new Dictionary<string, object?> { ["ProjectPath"] = ProjectPath },
            });
            EnsureSuccess(CacheInspection.IsError, CacheInspection.StructuredContent, "CacheInspect");
            var CachePrune = await Client.CallToolAsync("CachePrune", new Dictionary<string, object?>
            {
                ["Request"] = new Dictionary<string, object?> { ["ProjectPath"] = ProjectPath, ["MaximumMb"] = 0, ["DryRun"] = true },
            });
            EnsureSuccess(CachePrune.IsError, CachePrune.StructuredContent, "CachePrune");

            var Applied = await Client.CallToolAsync("ProjectApply", new Dictionary<string, object?>
            {
                ["Request"] = new Dictionary<string, object?>
                {
                    ["ProjectPath"] = ProjectPath,
                    ["ExpectedRevision"] = Revision,
                    ["Operations"] = new object[]
                    {
                        new Dictionary<string, object?> { ["Type"] = "AddPattern", ["Id"] = "Pattern.Main", ["LengthQ"] = "4" },
                    },
                },
            });
            EnsureSuccess(Applied.IsError, Applied.StructuredContent, "ProjectApply");
            Revision = GetString(Applied.StructuredContent!.Value, "NewRevision");

            var Beat = await Client.CallToolAsync("BeatWrite", new Dictionary<string, object?>
            {
                ["Request"] = new Dictionary<string, object?>
                {
                    ["ProjectPath"] = ProjectPath,
                    ["ExpectedRevision"] = Revision,
                    ["PatternId"] = "Pattern.Main",
                    ["Mode"] = "ReplaceAllDrums",
                    ["StepQ"] = "1/4",
                    ["SwingPercent"] = 58,
                    ["Seed"] = 41,
                    ["Lanes"] = new object[]
                    {
                        new Dictionary<string, object?> { ["Sound"] = "Kick", ["Sequence"] = "x---x---x---x---" },
                        new Dictionary<string, object?> { ["Sound"] = "Snare", ["Sequence"] = "----X-------X---" },
                        new Dictionary<string, object?>
                        {
                            ["Sound"] = "ClosedHat",
                            ["Sequence"] = "xxxxxxxxxxxxxxxx",
                            ["VelocityCycle"] = new[] { 84, 61, 76, 58 },
                            ["Overrides"] = new object[]
                            {
                                new Dictionary<string, object?> { ["Step"] = 14, ["RatchetCount"] = 3, ["Probability"] = 0.85, ["Pan"] = 0.12 },
                            },
                        },
                    },
                },
            });
            EnsureSuccess(Beat.IsError, Beat.StructuredContent, "BeatWrite");
            if (GetProperty(Beat.StructuredContent!.Value, "GeneratedHitCount").GetInt32() < 20)
            {
                throw new InvalidOperationException("BeatWrite did not materialize the expected multi-lane beat.");
            }
            Revision = GetString(GetProperty(Beat.StructuredContent!.Value, "Mutation"), "NewRevision");

            var Chords = await Client.CallToolAsync("ChordWrite", new Dictionary<string, object?>
            {
                ["Request"] = new Dictionary<string, object?>
                {
                    ["ProjectPath"] = ProjectPath,
                    ["ExpectedRevision"] = Revision,
                    ["PatternId"] = "Pattern.Main",
                    ["Mode"] = "ReplaceAll",
                    ["Chords"] = new object[]
                    {
                        new Dictionary<string, object?> { ["Id"] = "Chord.C", ["Symbol"] = "Cmaj7", ["OffsetQ"] = "0", ["DurationQ"] = "1" },
                        new Dictionary<string, object?> { ["Id"] = "Chord.A", ["Symbol"] = "Am7", ["OffsetQ"] = "1", ["DurationQ"] = "1" },
                        new Dictionary<string, object?> { ["Id"] = "Chord.D", ["Symbol"] = "Dm7", ["OffsetQ"] = "2", ["DurationQ"] = "1" },
                        new Dictionary<string, object?> { ["Id"] = "Chord.G", ["Symbol"] = "G7", ["OffsetQ"] = "3", ["DurationQ"] = "1" },
                    },
                },
            });
            EnsureSuccess(Chords.IsError, Chords.StructuredContent, "ChordWrite");
            Revision = GetString(Chords.StructuredContent!.Value, "NewRevision");

            var Transformed = await Client.CallToolAsync("MusicTransform", new Dictionary<string, object?>
            {
                ["Request"] = new Dictionary<string, object?>
                {
                    ["ProjectPath"] = ProjectPath,
                    ["ExpectedRevision"] = Revision,
                    ["PatternId"] = "Pattern.Main",
                    ["QuantizeGridQ"] = "1/8",
                    ["HumanizeVelocity"] = 2,
                    ["Seed"] = 9,
                },
            });
            EnsureSuccess(Transformed.IsError, Transformed.StructuredContent, "MusicTransform");
            Revision = GetString(Transformed.StructuredContent!.Value, "NewRevision");

            var Exported = await Client.CallToolAsync("MidiExport", new Dictionary<string, object?>
            {
                ["Request"] = new Dictionary<string, object?>
                {
                    ["ProjectPath"] = "examples/Phase1/Project.json",
                    ["OutputPath"] = MidiPath,
                    ["ProfileId"] = "Profile.Preview",
                },
            });
            EnsureSuccess(Exported.IsError, Exported.StructuredContent, "MidiExport");
            var Midi = await Client.CallToolAsync("MidiInspect", new Dictionary<string, object?> { ["MidiPath"] = MidiPath });
            EnsureSuccess(Midi.IsError, Midi.StructuredContent, "MidiInspect");
            var Tracks = GetProperty(Midi.StructuredContent!.Value, "Tracks");
            if (Tracks.GetArrayLength() < 1)
            {
                throw new InvalidOperationException("MidiInspect returned no importable note streams.");
            }

            var FirstTrack = Tracks[0];
            var Imported = await Client.CallToolAsync("MidiImport", new Dictionary<string, object?>
            {
                ["Request"] = new Dictionary<string, object?>
                {
                    ["ProjectPath"] = ProjectPath,
                    ["ExpectedRevision"] = Revision,
                    ["MidiPath"] = MidiPath,
                    ["PatternId"] = "Pattern.Main",
                    ["SourceTrackIndex"] = GetProperty(FirstTrack, "TrackIndex").GetInt32(),
                    ["Channel"] = GetProperty(FirstTrack, "Channel").GetInt32(),
                    ["Mode"] = "ReplaceAll",
                },
            });
            EnsureSuccess(Imported.IsError, Imported.StructuredContent, "MidiImport");
        }
        finally
        {
            if (Directory.Exists(SmokeFullDirectory))
            {
                Directory.Delete(SmokeFullDirectory, true);
            }
        }

        var Resources = await Client.ListResourcesAsync();
        var Templates = await Client.ListResourceTemplatesAsync();
        if (Resources.Count != 1 || Templates.Count != 1)
        {
            throw new InvalidOperationException($"Expected one fixed resource and one resource template, received {Resources.Count} and {Templates.Count}.");
        }

        var Resource = await Client.ReadResourceAsync("musicmcp://server/info");
        if (Resource.Contents.Count != 1)
        {
            throw new InvalidOperationException("Server information resource was empty.");
        }

        if (Arguments.Contains("--Render", StringComparer.Ordinal))
        {
            var RenderInspection = await Client.CallToolAsync("ProjectInspect", new Dictionary<string, object?>
            {
                ["ProjectPath"] = "examples/Phase2/Project.json",
                ["MaximumEvents"] = 0,
            });
            EnsureSuccess(RenderInspection.IsError, RenderInspection.StructuredContent, "Phase-two ProjectInspect");
            var Revision = GetString(RenderInspection.StructuredContent!.Value, "Revision");
            var Started = await Client.CallToolAsync("RenderStart", new Dictionary<string, object?>
            {
                ["Request"] = new Dictionary<string, object?>
                {
                    ["ProjectPath"] = "examples/Phase2/Project.json",
                    ["ExpectedRevision"] = Revision,
                    ["ProfileId"] = "Profile.Preview",
                    ["StartBar"] = 1,
                    ["EndBar"] = 2,
                },
            });
            EnsureSuccess(Started.IsError, Started.StructuredContent, "RenderStart");
            var JobId = GetString(Started.StructuredContent!.Value, "JobId");
            var Completed = await Client.CallToolAsync("RenderGet", new Dictionary<string, object?>
            {
                ["JobId"] = JobId,
                ["WaitMilliseconds"] = 30_000,
            });
            EnsureSuccess(Completed.IsError, Completed.StructuredContent, "RenderGet");
            var State = GetString(Completed.StructuredContent!.Value, "State");
            if (State != "Completed")
            {
                var Error = TryGetProperty(Completed.StructuredContent.Value, "Error", out var ErrorProperty) ? ErrorProperty.GetString() : null;
                throw new InvalidOperationException($"Render job ended in state '{State}': {Error}");
            }
        }

        Console.WriteLine($"[MusicMcp:McpSmoke] PASS discovered {ActualTools.Length} tools, 2 resources, and exercised beat, chord, transform, MIDI, sampler/SFZ, interchange, and security workflows over stdio.");
        return 0;
    }

    private static void EnsureSuccess(bool? IsError, JsonElement? StructuredContent, string Operation)
    {
        if (IsError is true || StructuredContent is null)
        {
            throw new InvalidOperationException($"{Operation} did not return successful structured content.");
        }
    }

    private static string GetString(JsonElement Element, string Name)
    {
        return TryGetProperty(Element, Name, out var Property) && Property.GetString() is { } Value
            ? Value
            : throw new InvalidOperationException($"Structured content omitted {Name}: {Element}");
    }

    private static JsonElement GetProperty(JsonElement Element, string Name)
    {
        return TryGetProperty(Element, Name, out var Property)
            ? Property
            : throw new InvalidOperationException($"Structured content omitted {Name}: {Element}");
    }

    private static bool TryGetProperty(JsonElement Element, string Name, out JsonElement Property)
    {
        return Element.TryGetProperty(Name, out Property) || Element.TryGetProperty(char.ToLowerInvariant(Name[0]) + Name[1..], out Property);
    }

    private static string FindRepositoryRoot()
    {
        var DirectoryPath = new DirectoryInfo(AppContext.BaseDirectory);
        while (DirectoryPath is not null && !File.Exists(Path.Combine(DirectoryPath.FullName, "MusicMCP.slnx")))
        {
            DirectoryPath = DirectoryPath.Parent;
        }

        return DirectoryPath?.FullName ?? throw new DirectoryNotFoundException("Repository root was not found.");
    }
}
