using MusicMcp.Audio;
using MusicMcp.Compiler;
using MusicMcp.Domain;

namespace MusicMcp.Renderers.Abstractions;

public sealed record InstrumentRendererSessionRequest(
    RenderPlan Plan,
    string ProjectRoot,
    string JobDirectory,
    IReadOnlyDictionary<string, ProjectAsset> Assets,
    IReadOnlyDictionary<string, string> RuntimeOptions);

public sealed record RendererBackendInfo(
    string Backend,
    string Version,
    string Determinism,
    string ImplementationSha256,
    string? ExecutablePath = null,
    string? ExecutableVersion = null,
    string? ExecutableSha256 = null);

public sealed record RendererAssetUse(string Id, string Path, string Sha256);

public sealed record InstrumentRenderProvenance(string Backend, string? Preset, string ParametersSha256);

public sealed record InstrumentRenderDescriptor(
    IReadOnlyList<RendererAssetUse> Assets,
    InstrumentRenderProvenance Provenance);

public sealed record RenderedInstrumentSource(
    IAudioBlockSource Source,
    IReadOnlyList<RendererAssetUse> Assets,
    InstrumentRenderProvenance Provenance);

public interface IInstrumentRenderer
{
    string Backend { get; }

    Task<IInstrumentRendererSession> OpenSessionAsync(InstrumentRendererSessionRequest Request, CancellationToken CancellationToken);
}

public interface IInstrumentRendererSession : IAsyncDisposable
{
    RendererBackendInfo Info { get; }

    InstrumentRenderDescriptor DescribeTrack(CompiledTrack Track);

    Task<RenderedInstrumentSource> OpenTrackAsync(CompiledTrack Track, CancellationToken CancellationToken);
}
