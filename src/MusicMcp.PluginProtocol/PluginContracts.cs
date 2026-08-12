using System.Text.Json;
using System.Text.Json.Serialization;

namespace MusicMcp.PluginProtocol;

public static class PluginProtocolVersion
{
    public const int Current = 2;
    public const string DescriptorFormat = "MusicMcpPluginDescriptorV1";
    public const string PackageManifestFormat = "MusicMcpPluginPackageManifestV1";
}

[JsonConverter(typeof(JsonStringEnumConverter<PluginCompatibilityLevel>))]
public enum PluginCompatibilityLevel
{
    Certified,
    Compatible,
    Unsupported,
    Failed,
}

[JsonConverter(typeof(JsonStringEnumConverter<PluginRestartAction>))]
public enum PluginRestartAction
{
    Tolerated,
    RedescriptionRequired,
    RenderRejected,
}

[JsonConverter(typeof(JsonStringEnumConverter<PluginFormat>))]
public enum PluginFormat
{
    Clap,
    Vst3,
}

[JsonConverter(typeof(JsonStringEnumConverter<PluginPlatform>))]
public enum PluginPlatform
{
    Windows,
    MacOs,
    Linux,
}

[JsonConverter(typeof(JsonStringEnumConverter<PluginArchitecture>))]
public enum PluginArchitecture
{
    X64,
    Arm64,
}

[JsonConverter(typeof(JsonStringEnumConverter<PluginValueEncoding>))]
public enum PluginValueEncoding
{
    Plain,
    Normalized,
}

[JsonConverter(typeof(JsonStringEnumConverter<PluginFailureKind>))]
public enum PluginFailureKind
{
    InvalidRequest,
    NotApproved,
    UnsupportedFormat,
    UnsupportedPlatform,
    UnsupportedArchitecture,
    ModuleNotFound,
    ModuleChanged,
    LoadFailed,
    EntryPointMissing,
    AbiIncompatible,
    PluginRejected,
    WorkerCrashed,
    WorkerTimedOut,
    ResourceLimit,
    InvalidWorkerResponse,
    ProcessingFailed,
}

public sealed record PluginIdentity(PluginFormat Format, string PluginId, string? ClassId = null);

public sealed record PluginModuleIdentity(
    string ModuleSha256,
    string DescriptorSha256,
    PluginPlatform Platform,
    PluginArchitecture Architecture,
    string? PackageSha256 = null,
    string PackageManifestFormat = PluginProtocolVersion.PackageManifestFormat);

public sealed record PluginDependencyEntry(
    PluginIdentity Identity,
    PluginModuleIdentity Module,
    string? Version = null);

public sealed record PluginDependencyLock(
    int ProtocolVersion,
    IReadOnlyList<PluginDependencyEntry> Plugins);

public sealed record PluginLocationEntry(
    string ModuleSha256,
    string PluginRootId,
    string ModulePath,
    string ResolvedPath,
    DateTimeOffset LastResolvedAtUtc,
    string? PackageSha256 = null);

public sealed record PluginLocationMap(
    int ProtocolVersion,
    IReadOnlyList<PluginLocationEntry> Modules);

public sealed record PluginDescriptorSnapshot(
    PluginIdentity Identity,
    string Name,
    string? Vendor,
    string? Version,
    string? Description,
    string? Url,
    string? ManualUrl,
    string? SupportUrl,
    IReadOnlyList<string> Features,
    string ApiVersion,
    string DescriptorSha256,
    string DescriptorFormat = PluginProtocolVersion.DescriptorFormat);

public sealed record PluginModuleSnapshot(
    string ModuleSha256,
    long ByteSize,
    string BinaryFormat,
    PluginPlatform Platform,
    PluginArchitecture Architecture,
    IReadOnlyList<PluginDescriptorSnapshot> Plugins,
    string? PackageSha256 = null,
    string PackageManifestFormat = PluginProtocolVersion.PackageManifestFormat);

public sealed record PluginWorkerRequest(
    int ProtocolVersion,
    string RequestId,
    string Operation,
    PluginFormat Format,
    string ModulePath,
    string ExpectedSha256,
    string? PackagePath = null,
    string? ExpectedPackageSha256 = null);

public sealed record PluginFailure(
    PluginFailureKind Kind,
    string Stage,
    string Message,
    bool Retryable = false,
    int? ExitCode = null);

public sealed record PluginWorkerResponse(
    int ProtocolVersion,
    string RequestId,
    string Operation,
    bool Success,
    PluginModuleSnapshot? Module = null,
    PluginFailure? Failure = null);

public sealed record PluginParameterDescriptor(
    string ParameterId,
    string Name,
    string? Module,
    double Minimum,
    double Maximum,
    double DefaultValue,
    double? CurrentValue,
    string? DisplayValue,
    ulong Flags,
    PluginValueEncoding ValueEncoding);

public sealed record PluginDescribePluginRequest(
    int ProtocolVersion,
    string RequestId,
    string Operation,
    PluginIdentity Identity,
    PluginModuleIdentity Module,
    string ModulePath,
    string? StateOutputPath = null,
    string? PackagePath = null,
    string? StateInputPath = null,
    IReadOnlyDictionary<string, double>? ParameterValues = null);

public sealed record PluginRestartObservation(
    string Flag,
    PluginRestartAction Action,
    string Detail);

public sealed record PluginPortDescriptor(
    uint Id,
    string Name,
    uint ChannelCount,
    bool IsInput,
    bool IsMain,
    IReadOnlyList<string> Dialects);

public sealed record PluginDescribePluginResponse(
    int ProtocolVersion,
    string RequestId,
    bool Success,
    IReadOnlyList<PluginParameterDescriptor> Parameters,
    IReadOnlyList<PluginPortDescriptor> AudioPorts,
    IReadOnlyList<PluginPortDescriptor> NotePorts,
    bool SupportsState,
    PluginStateReference? CapturedState,
    uint? ReportedLatencySamples,
    ulong? ReportedTailSamples,
    bool SupportsOfflineRender,
    PluginFailure? Failure = null,
    PluginCompatibilityLevel Compatibility = PluginCompatibilityLevel.Compatible,
    IReadOnlyList<string>? CompatibilityNotes = null,
    IReadOnlyList<PluginRestartObservation>? RestartObservations = null);

public sealed record PluginStateReference(
    string AssetId,
    string Sha256,
    long ByteSize,
    string StateFormatVersion);

public sealed record PluginTailReport(
    ulong? ReportedSamples,
    ulong ObservedSamples,
    ulong RenderedSamples,
    string TerminationReason);

public sealed record PluginRenderProvenance(
    PluginIdentity Identity,
    PluginModuleIdentity Module,
    string? StateSha256,
    uint ReportedLatencySamples,
    PluginTailReport Tail,
    string Determinism,
    int WorkerProtocolVersion);

public sealed record PluginRenderInstrumentRequest(
    int ProtocolVersion,
    string RequestId,
    string Operation,
    PluginIdentity Identity,
    PluginModuleIdentity Module,
    string ModulePath,
    int SampleRate,
    int BlockSize,
    ulong Seed,
    string EventStreamPath,
    string OutputPath,
    long MusicalLengthSamples,
    long MaximumTailSamples,
    IReadOnlyList<PluginTransportPoint> Transport,
    IReadOnlyDictionary<string, double>? ParameterValues = null,
    PluginStateReference? State = null,
    string? StatePath = null,
    string? PackagePath = null);

public sealed record PluginTransportPoint(
    ulong Frame,
    double SongPositionBeats,
    double Tempo,
    int TimeSignatureNumerator,
    int TimeSignatureDenominator,
    bool IsPlaying);

public sealed record PluginRenderInstrumentResponse(
    int ProtocolVersion,
    string RequestId,
    bool Success,
    string? OutputSha256,
    long OutputFrames,
    float Peak,
    PluginRenderProvenance? Provenance,
    PluginFailure? Failure = null,
    PluginCompatibilityLevel Compatibility = PluginCompatibilityLevel.Compatible,
    IReadOnlyList<PluginRestartObservation>? RestartObservations = null);

public sealed record PluginRenderEffectRequest(
    int ProtocolVersion,
    string RequestId,
    string Operation,
    PluginIdentity Identity,
    PluginModuleIdentity Module,
    string ModulePath,
    int SampleRate,
    int BlockSize,
    ulong Seed,
    string InputPath,
    string InputSha256,
    long InputFrames,
    string ParameterEventStreamPath,
    string OutputPath,
    long MaximumOutputFrames,
    IReadOnlyList<PluginTransportPoint> Transport,
    IReadOnlyDictionary<string, double>? ParameterValues = null,
    PluginStateReference? State = null,
    string? StatePath = null,
    string? PackagePath = null);

public sealed record PluginRenderEffectResponse(
    int ProtocolVersion,
    string RequestId,
    bool Success,
    string? OutputSha256,
    long OutputFrames,
    float Peak,
    PluginRenderProvenance? Provenance,
    PluginFailure? Failure = null,
    PluginCompatibilityLevel Compatibility = PluginCompatibilityLevel.Compatible,
    IReadOnlyList<PluginRestartObservation>? RestartObservations = null);

public static class PluginDescriptorHash
{
    public static string Compute(ReadOnlySpan<byte> CanonicalDescriptor)
    {
        var Domain = System.Text.Encoding.UTF8.GetBytes($"MusicMcp.PluginDescriptor\0{PluginProtocolVersion.DescriptorFormat}\0");
        var Input = new byte[Domain.Length + CanonicalDescriptor.Length];
        Domain.CopyTo(Input, 0);
        CanonicalDescriptor.CopyTo(Input.AsSpan(Domain.Length));
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Input));
    }
}

public static class PluginProtocolJson
{
    public static JsonSerializerOptions CreateOptions(bool WriteIndented = false) => new()
    {
        PropertyNamingPolicy = null,
        PropertyNameCaseInsensitive = false,
        WriteIndented = WriteIndented,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter() },
    };
}
