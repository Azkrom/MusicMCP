using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MusicMcp.Audio;
using MusicMcp.Compiler;
using MusicMcp.Domain;
using MusicMcp.IO;
using MusicMcp.Renderers.Abstractions;

namespace MusicMcp.Application;

public sealed class PluginInstrumentRenderer(RenderServerOptions Options) : IInstrumentRenderer
{
    public const string BackendName = "Plugin";

    public string Backend => BackendName;

    public Task<IInstrumentRendererSession> OpenSessionAsync(InstrumentRendererSessionRequest Request, CancellationToken CancellationToken)
    {
        CancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(Options.PluginWorkerExecutable)) throw new InvalidOperationException("Plugin renderer requires --PluginWorker or MUSICMCP_PLUGIN_WORKER.");
        return Task.FromResult<IInstrumentRendererSession>(new Session(Request, Options));
    }

    private sealed class Session : IInstrumentRendererSession
    {
        private readonly InstrumentRendererSessionRequest Request;
        private readonly PluginInspectionService Hosting;
        private readonly Dictionary<string, PreparedTrack> Prepared = new(StringComparer.Ordinal);

        public Session(InstrumentRendererSessionRequest RequestValue, RenderServerOptions Options)
        {
            Request = RequestValue;
            Hosting = new PluginInspectionService(new ProjectWorkspace(Request.ProjectRoot), Options);
            Info = new RendererBackendInfo(BackendName, "15.0", "BestEffort", GetImplementationHash(Options), Options.PluginWorkerExecutable,
                typeof(PluginInstrumentRenderer).Assembly.GetName().Version?.ToString(), FileHash.GetSha256(Path.GetFullPath(Options.PluginWorkerExecutable!)));
        }

        public RendererBackendInfo Info { get; }

        public InstrumentRenderDescriptor DescribeTrack(CompiledTrack Track)
        {
            var Value = GetPrepared(Track);
            return new InstrumentRenderDescriptor(Value.AssetUses, Value.Provenance);
        }

        public async Task<RenderedInstrumentSource> OpenTrackAsync(CompiledTrack Track, CancellationToken CancellationToken)
        {
            var Value = GetPrepared(Track);
            var Result = await Hosting.RenderCompiledTrackAsync(Request.Plan, Track, Value.Binding, Request.Assets, Request.JobDirectory,
                GetBlockSize(Request.Plan.ProfileId), CancellationToken);
            var Assets = Result.StateAsset is null ? [] : new[] { new RendererAssetUse(Result.StateAsset.Id, Result.StateAsset.Path, Result.StateAssetSha256!) };
            return new RenderedInstrumentSource(new WavBlockSource(Result.OutputPath), Assets, Value.Provenance);
        }

        public ValueTask DisposeAsync()
        {
            Prepared.Clear();
            return ValueTask.CompletedTask;
        }

        private PreparedTrack GetPrepared(CompiledTrack Track)
        {
            if (Prepared.TryGetValue(Track.Id, out var Existing)) return Existing;
            var Plugin = Track.Binding?.Plugin ?? throw new InvalidDataException($"Plugin track '{Track.Id}' has no Plugin binding.");
            var AssetUses = new List<RendererAssetUse>();
            if (Plugin.StateAssetRef is not null)
            {
                if (!Request.Assets.TryGetValue(Plugin.StateAssetRef, out var Asset)) throw new InvalidDataException($"Plugin state asset '{Plugin.StateAssetRef}' is missing.");
                var FileSystem = new WorkspaceFileSystem(Request.ProjectRoot);
                var FullPath = FileSystem.ResolveExistingFile(Asset.Path);
                var Hash = FileHash.GetSha256(FullPath);
                if (string.IsNullOrWhiteSpace(Asset.Sha256) || !string.Equals(Asset.Sha256, Hash, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Plugin state asset hash is missing or changed.");
                AssetUses.Add(new RendererAssetUse(Asset.Id, Asset.Path, Hash));
            }
            var ParametersHash = GetParametersHash(Plugin, Track, Request.Plan.Automation);
            var Provenance = new InstrumentRenderProvenance(BackendName, $"{Plugin.Format}:{Plugin.PluginId}", ParametersHash);
            var Result = new PreparedTrack(Plugin, AssetUses, Provenance);
            Prepared.Add(Track.Id, Result);
            return Result;
        }

        private int GetBlockSize(string ProfileId)
        {
            if (Request.RuntimeOptions.TryGetValue("BlockSize", out var Value) && int.TryParse(Value, out var Parsed)) return Parsed;
            return 512;
        }

        private static string GetParametersHash(PluginRenderBinding Plugin, CompiledTrack Track, IReadOnlyList<CompiledAutomationLane> Automation)
        {
            var Canonical = new
            {
                Plugin.Format,
                Plugin.PluginId,
                Plugin.ClassId,
                Plugin.PackageSha256,
                Plugin.BinarySha256,
                Plugin.DescriptorSha256,
                Plugin.StateAssetRef,
                Parameters = Plugin.Parameters.OrderBy(Item => Item.Key, StringComparer.Ordinal).ToArray(),
                Notes = Track.Notes.Select(Item => new { Item.MidiNote, Item.Velocity, Item.StartSample, Item.DurationSamples, Item.Articulation }).ToArray(),
                Performance = Automation.Where(Item => Item.Target.StartsWith($"{Track.Id}/Performance/", StringComparison.Ordinal))
                    .OrderBy(Item => Item.Id, StringComparer.Ordinal).Select(Item => new { Item.Target, Item.Interpolation, Item.Points }).ToArray(),
            };
            return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(Canonical)));
        }

        private static string GetImplementationHash(RenderServerOptions Options)
        {
            var Worker = Path.GetFullPath(Options.PluginWorkerExecutable!);
            var Bridge = Environment.GetEnvironmentVariable("MUSICMCP_VST3_BRIDGE");
            var Seed = $"MusicMcp.PluginRenderer.V1\0{FileHash.GetSha256(Worker)}\0{(File.Exists(Bridge) ? FileHash.GetSha256(Path.GetFullPath(Bridge!)) : "NoBridge")}";
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Seed)));
        }

        private sealed record PreparedTrack(PluginRenderBinding Binding, IReadOnlyList<RendererAssetUse> AssetUses, InstrumentRenderProvenance Provenance);
    }
}
