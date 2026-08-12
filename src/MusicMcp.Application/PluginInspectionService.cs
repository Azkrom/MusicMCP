using System.Diagnostics;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using MusicMcp.IO;
using MusicMcp.PluginProtocol;
using MusicMcp.ProjectModel;
using MusicMcp.Compiler;
using MusicMcp.Domain;

namespace MusicMcp.Application;

public sealed record PluginHostCapabilities(
    IReadOnlyList<string> InspectFormats,
    IReadOnlyList<string> ScanFormats,
    string Isolation,
    bool LoadsPluginsDuringScan,
    bool RendersAudio,
    string? WorkerExecutable,
    IReadOnlyList<string> ApprovedPluginRootIds,
    IReadOnlyList<string> SecurityGuarantees,
    IReadOnlyList<string> SecurityLimits);

public sealed record PluginInspectRequest(string PluginPath, string Format, string? ExpectedSha256 = null, int TimeoutMilliseconds = 5_000);

public sealed record PluginInspection(
    string PluginPath, string Format, string Sha256, string BinaryFormat, long ByteSize,
    string? ProductName, string? FileVersion, bool EntryPointMarkerFound,
    string Confidence, IReadOnlyList<string> Warnings);

public sealed record PluginScanRequest(
    string PluginRootId,
    string ModulePath,
    string Format,
    string? ExpectedSha256 = null,
    int TimeoutMilliseconds = 10_000);

public sealed record ScannedPlugin(PluginDescriptorSnapshot Descriptor, bool ApprovedForRendering);

public sealed record PluginScanResult(
    string PluginRootId,
    string ModulePath,
    string BinaryPath,
    PluginModuleSnapshot Module,
    IReadOnlyList<ScannedPlugin> Plugins,
    bool AllPluginsApprovedForRendering,
    IReadOnlyList<string> Warnings);

public sealed record PluginScanOutcome(bool Success, PluginScanResult? Result = null, PluginFailure? Failure = null);

public sealed record PluginDescribeRequest(
    string PluginRootId,
    string ModulePath,
    string Format,
    string PluginId,
    string? ExpectedModuleSha256 = null,
    string? CaptureStatePath = null,
    int TimeoutMilliseconds = 15_000);

public sealed record PluginDescribeResult(
    PluginDescriptorSnapshot Descriptor,
    PluginModuleIdentity Module,
    IReadOnlyList<PluginParameterDescriptor> Parameters,
    IReadOnlyList<PluginPortDescriptor> AudioPorts,
    IReadOnlyList<PluginPortDescriptor> NotePorts,
    bool SupportsState,
    string? CapturedStatePath,
    PluginStateReference? CapturedState,
    uint? ReportedLatencySamples,
    ulong? ReportedTailSamples,
    bool SupportsOfflineRender);

public sealed record PluginDescribeOutcome(bool Success, PluginDescribeResult? Result = null, PluginFailure? Failure = null);

public sealed record PluginTrackRenderRequest(
    string ProjectPath,
    string ExpectedRevision,
    string TrackId,
    string PluginRootId,
    string ModulePath,
    string Format,
    string PluginId,
    string OutputPath,
    string? ProfileId = null,
    string? ExpectedModuleSha256 = null,
    string? StatePath = null,
    string? ExpectedStateSha256 = null,
    IReadOnlyDictionary<string, double>? ParameterValues = null,
    double MaximumTailSeconds = 10,
    int TimeoutMilliseconds = 120_000);

public sealed record PluginTrackRenderResult(
    string OutputPath,
    string OutputSha256,
    long OutputFrames,
    float Peak,
    string ProjectRevision,
    string TrackId,
    PluginRenderProvenance Provenance);

public sealed record PluginTrackRenderOutcome(bool Success, PluginTrackRenderResult? Result = null, PluginFailure? Failure = null);

public sealed class PluginInspectionService
{
    private const ulong MaximumWorkerMemoryBytes = 1024UL * 1024 * 1024;
    private static readonly JsonSerializerOptions ProtocolJson = PluginProtocolJson.CreateOptions();
    private readonly ProjectWorkspace Workspace;
    private readonly RenderServerOptions Options;
    private readonly PluginModuleResolver Resolver;
    private readonly PluginDependencyStore Dependencies;
    private readonly ProjectLoader? ProjectLoader;
    private readonly ProjectCompiler? ProjectCompiler;

    public PluginInspectionService(ProjectWorkspace WorkspaceValue, RenderServerOptions OptionsValue)
        : this(WorkspaceValue, OptionsValue, null, null)
    {
    }

    public PluginInspectionService(ProjectWorkspace WorkspaceValue, RenderServerOptions OptionsValue, ProjectLoader? ProjectLoaderValue, ProjectCompiler? ProjectCompilerValue)
    {
        Workspace = WorkspaceValue;
        Options = OptionsValue;
        Resolver = new PluginModuleResolver(OptionsValue);
        Dependencies = new PluginDependencyStore(WorkspaceValue);
        ProjectLoader = ProjectLoaderValue;
        ProjectCompiler = ProjectCompilerValue;
    }

    public PluginHostCapabilities GetCapabilities() => new(
        ["Clap", "Vst3"], ["Clap"], "DisposableProcessPerOperation", true, true, Options.PluginWorkerExecutable,
        Resolver.GetRootIds(),
        OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? ["Windows x64", "Approved-root and reparse-point containment", "Module hash checked before and after worker execution", "1 GiB worker memory cap", "One-process job limit", "Kill-on-job-close", "Bounded IPC", "Hard deadline"]
            : ["Approved-root and reparse-point containment", "Module hash checked before and after worker execution", "Bounded IPC", "Hard deadline"],
        ["Plugin operations execute third-party module code", "Network access is not OS-blocked", "Filesystem writes outside the project are not OS-blocked", "VST3 class enumeration is not enabled", "CLAP rendering currently supports instrument plugins with no audio inputs and one mono/stereo output"]);

    public async Task<PluginInspection> InspectAsync(PluginInspectRequest Request, CancellationToken CancellationToken)
    {
        if (Request.Format is not ("Clap" or "Vst3")) throw new ArgumentException("Format must be Clap or Vst3.", nameof(Request));
        ValidateTimeout(Request.TimeoutMilliseconds);
        var FullPath = Workspace.ResolveFile(Request.PluginPath);
        Workspace.RevalidateExistingFile(FullPath);
        var Payload = JsonSerializer.Serialize(new { Command = "Inspect", Request.Format, Path = FullPath });
        var Execution = await ExecuteWorkerAsync(Payload, Request.TimeoutMilliseconds, CancellationToken);
        if (Execution.TimedOut) throw new TimeoutException("Plugin inspection worker exceeded its deadline.");
        var Response = JsonSerializer.Deserialize<LegacyWorkerResponse>(Execution.Output.Trim()) ?? throw new InvalidDataException("Plugin worker returned invalid JSON.");
        if (!Response.Success) throw new InvalidDataException($"Plugin worker rejected the binary: {Response.Error}");
        Workspace.RevalidateExistingFile(FullPath);
        if (!string.IsNullOrWhiteSpace(Request.ExpectedSha256) && !string.Equals(Request.ExpectedSha256, Response.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Plugin hash does not match ExpectedSha256.");
        return new PluginInspection(Workspace.GetRelativePath(FullPath), Request.Format, Response.Sha256!, Response.BinaryFormat!, Response.ByteSize,
            Response.ProductName, Response.FileVersion, Response.EntryPointMarkerFound, "StaticMarkerOnly",
            ["Entry-point presence is a byte-marker hint, not proof that the plugin is safe, compatible, or loadable.", "Use PluginScanModule with a configured approved plugin root for class enumeration."]);
    }

    public async Task<PluginScanOutcome> ScanAsync(PluginScanRequest Request, CancellationToken CancellationToken)
    {
        if (!Enum.TryParse<PluginFormat>(Request.Format, false, out var Format)) throw new ArgumentException("Format must be Clap or Vst3 with exact casing.", nameof(Request));
        ValidateTimeout(Request.TimeoutMilliseconds);
        var Resolved = Resolver.Resolve(Request.PluginRootId, Request.ModulePath, Format);
        var BeforeHash = FileHash.GetSha256(Resolved.ResolvedPath);
        if (!string.IsNullOrWhiteSpace(Request.ExpectedSha256) && !string.Equals(Request.ExpectedSha256, BeforeHash, StringComparison.OrdinalIgnoreCase))
        {
            return Failure(PluginFailureKind.ModuleChanged, "Resolve", "Module hash does not match ExpectedSha256.");
        }

        var RequestId = Guid.NewGuid().ToString("N");
        var WorkerRequest = new PluginWorkerRequest(PluginProtocolVersion.Current, RequestId, "ScanModule", Format, Resolved.ResolvedPath, BeforeHash);
        var Execution = await ExecuteWorkerAsync(JsonSerializer.Serialize(WorkerRequest, ProtocolJson), Request.TimeoutMilliseconds, CancellationToken);
        if (Execution.TimedOut) return Failure(PluginFailureKind.WorkerTimedOut, "ScanModule", "Plugin scan exceeded its deadline.", true, Execution.ExitCode);
        PluginWorkerResponse? Response;
        try
        {
            Response = JsonSerializer.Deserialize<PluginWorkerResponse>(Execution.Output.Trim(), ProtocolJson);
        }
        catch (JsonException)
        {
            Response = null;
        }

        if (Response is null)
        {
            return Failure(PluginFailureKind.WorkerCrashed, "ScanModule", "Plugin worker exited without a valid structured response.", false, Execution.ExitCode);
        }

        if (Response.ProtocolVersion != PluginProtocolVersion.Current || Response.RequestId != RequestId || Response.Operation != "ScanModule")
        {
            return Failure(PluginFailureKind.InvalidWorkerResponse, "ScanModule", "Plugin worker response did not match the request envelope.", false, Execution.ExitCode);
        }

        if (!Response.Success || Response.Module is null) return new PluginScanOutcome(false, Failure: Response.Failure ?? new PluginFailure(PluginFailureKind.WorkerCrashed, "ScanModule", "Plugin worker failed without a structured reason.", ExitCode: Execution.ExitCode));
        Resolver.Revalidate(Resolved);
        var AfterHash = FileHash.GetSha256(Resolved.ResolvedPath);
        if (!string.Equals(BeforeHash, AfterHash, StringComparison.OrdinalIgnoreCase) || !string.Equals(BeforeHash, Response.Module.ModuleSha256, StringComparison.OrdinalIgnoreCase))
        {
            return Failure(PluginFailureKind.ModuleChanged, "Publish", "Plugin module changed during scanning.");
        }

        var Plugins = Response.Module.Plugins.Select(Item => new ScannedPlugin(Item, Dependencies.FindApproval(Item, Response.Module) is not null)).ToArray();
        Dependencies.RememberLocation(Response.Module, Resolved);
        var Result = new PluginScanResult(
            Resolved.PluginRootId,
            Resolved.RequestedModulePath,
            Resolved.BinaryPath,
            Response.Module,
            Plugins,
            Plugins.Length > 0 && Plugins.All(Item => Item.ApprovedForRendering),
            ["Discovery loaded and executed third-party module code only inside the disposable worker.", "A scan is descriptive, not an approval. Rendering will require an exact entry in PluginDependencies.lock.json."]);
        return new PluginScanOutcome(true, Result);
    }

    public async Task<PluginDescribeOutcome> DescribeAsync(PluginDescribeRequest Request, CancellationToken CancellationToken)
    {
        ValidateTimeout(Request.TimeoutMilliseconds);
        var Scan = await ScanAsync(new PluginScanRequest(Request.PluginRootId, Request.ModulePath, Request.Format, Request.ExpectedModuleSha256, Request.TimeoutMilliseconds), CancellationToken);
        if (!Scan.Success || Scan.Result is null) return new PluginDescribeOutcome(false, Failure: Scan.Failure);
        var Plugin = Scan.Result.Plugins.SingleOrDefault(Item => string.Equals(Item.Descriptor.Identity.PluginId, Request.PluginId, StringComparison.Ordinal));
        if (Plugin is null) return DescribeFailure(PluginFailureKind.PluginRejected, "DescribePlugin", $"Plugin id '{Request.PluginId}' was not found in the module.");
        if (!Plugin.ApprovedForRendering) return DescribeFailure(PluginFailureKind.NotApproved, "Approval", "Plugin identity, module, platform, architecture, and descriptor hash are not exactly approved in PluginDependencies.lock.json.");
        var Resolved = Resolver.Resolve(Request.PluginRootId, Request.ModulePath, Plugin.Descriptor.Identity.Format);
        var ModuleIdentity = GetModuleIdentity(Scan.Result.Module, Plugin.Descriptor);
        string? StateOutput = null;
        string? StateTemporary = null;
        if (Request.CaptureStatePath is not null)
        {
            StateOutput = Workspace.ResolveFile(Request.CaptureStatePath, false);
            if (File.Exists(StateOutput)) throw new IOException("CaptureStatePath already exists.");
            Directory.CreateDirectory(Path.GetDirectoryName(StateOutput) ?? throw new InvalidOperationException("CaptureStatePath has no directory."));
            StateTemporary = StateOutput + $".{Guid.NewGuid():N}.tmp";
            Workspace.RevalidateNewFile(StateTemporary);
        }

        try
        {
            var RequestId = Guid.NewGuid().ToString("N");
            var WorkerRequest = new PluginDescribePluginRequest(PluginProtocolVersion.Current, RequestId, "DescribePlugin", Plugin.Descriptor.Identity, ModuleIdentity, Resolved.ResolvedPath, StateTemporary);
            var Execution = await ExecuteWorkerAsync(JsonSerializer.Serialize(WorkerRequest, ProtocolJson), Request.TimeoutMilliseconds, CancellationToken, 1024 * 1024);
            if (Execution.TimedOut) return DescribeFailure(PluginFailureKind.WorkerTimedOut, "DescribePlugin", "Plugin description exceeded its deadline.", true, Execution.ExitCode);
            var Response = DeserializeResponse<PluginDescribePluginResponse>(Execution, RequestId, "DescribePlugin");
            if (!Response.Success) return new PluginDescribeOutcome(false, Failure: Response.Failure);
            Resolver.Revalidate(Resolved);
            if (!string.Equals(FileHash.GetSha256(Resolved.ResolvedPath), ModuleIdentity.ModuleSha256, StringComparison.OrdinalIgnoreCase)) return DescribeFailure(PluginFailureKind.ModuleChanged, "Publish", "Plugin module changed during description.");
            string? CapturedRelative = null;
            if (StateTemporary is not null && StateOutput is not null)
            {
                if (Response.CapturedState is null || !File.Exists(StateTemporary)) return DescribeFailure(PluginFailureKind.InvalidWorkerResponse, "State", "Worker did not publish the requested state capture.");
                Workspace.RevalidateExistingFile(StateTemporary);
                if (!string.Equals(FileHash.GetSha256(StateTemporary), Response.CapturedState.Sha256, StringComparison.OrdinalIgnoreCase)) return DescribeFailure(PluginFailureKind.InvalidWorkerResponse, "State", "Captured state hash does not match the worker response.");
                File.Move(StateTemporary, StateOutput);
                CapturedRelative = Workspace.GetRelativePath(StateOutput);
            }

            var Result = new PluginDescribeResult(Plugin.Descriptor, ModuleIdentity, Response.Parameters, Response.AudioPorts, Response.NotePorts,
                Response.SupportsState, CapturedRelative, Response.CapturedState, Response.ReportedLatencySamples, Response.ReportedTailSamples, Response.SupportsOfflineRender);
            return new PluginDescribeOutcome(true, Result);
        }
        finally
        {
            if (StateTemporary is not null && File.Exists(StateTemporary)) File.Delete(StateTemporary);
        }
    }

    public async Task<PluginTrackRenderOutcome> RenderTrackAsync(PluginTrackRenderRequest Request, CancellationToken CancellationToken)
    {
        if (ProjectLoader is null || ProjectCompiler is null) throw new InvalidOperationException("Project services are unavailable to plugin rendering.");
        if (Request.TimeoutMilliseconds is < 1_000 or > 600_000) throw new ArgumentOutOfRangeException(nameof(Request.TimeoutMilliseconds), "TimeoutMilliseconds must be 1000..600000.");
        if (!double.IsFinite(Request.MaximumTailSeconds) || Request.MaximumTailSeconds is < 0 or > 60) throw new ArgumentOutOfRangeException(nameof(Request.MaximumTailSeconds), "MaximumTailSeconds must be 0..60.");
        if (Request.ParameterValues is { Count: > 256 } || Request.ParameterValues?.Any(Item => !uint.TryParse(Item.Key, out _) || !double.IsFinite(Item.Value)) == true) throw new ArgumentException("ParameterValues supports at most 256 uint parameter IDs with finite plain values.", nameof(Request));
        var Scan = await ScanAsync(new PluginScanRequest(Request.PluginRootId, Request.ModulePath, Request.Format, Request.ExpectedModuleSha256, Math.Min(Request.TimeoutMilliseconds, 30_000)), CancellationToken);
        if (!Scan.Success || Scan.Result is null) return new PluginTrackRenderOutcome(false, Failure: Scan.Failure);
        var Plugin = Scan.Result.Plugins.SingleOrDefault(Item => string.Equals(Item.Descriptor.Identity.PluginId, Request.PluginId, StringComparison.Ordinal));
        if (Plugin is null) return RenderFailure(PluginFailureKind.PluginRejected, "RenderInstrument", $"Plugin id '{Request.PluginId}' was not found in the module.");
        if (!Plugin.ApprovedForRendering) return RenderFailure(PluginFailureKind.NotApproved, "Approval", "Plugin is not exactly approved in PluginDependencies.lock.json.");

        var ProjectPath = Workspace.ResolveFile(Request.ProjectPath);
        var Project = ProjectLoader.Load(ProjectPath);
        var Revision = ProjectLoader.GetCompositionHash(Project);
        if (!string.Equals(Revision, Request.ExpectedRevision, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException($"Revision conflict: expected '{Request.ExpectedRevision}', current '{Revision}'.");
        var Plan = ProjectCompiler.Compile(Project, Request.ProfileId);
        var Track = Plan.Tracks.SingleOrDefault(Item => string.Equals(Item.Id, Request.TrackId, StringComparison.Ordinal)) ?? throw new ArgumentException($"Track '{Request.TrackId}' does not exist.", nameof(Request));
        if (Track.Notes.Count == 0) throw new InvalidOperationException("Selected track has no compiled notes.");
        var Profile = Project.RenderProfiles.Single(Item => Item.Id == Plan.ProfileId);
        var OutputPath = Workspace.ResolveFile(Request.OutputPath, false);
        if (File.Exists(OutputPath)) throw new IOException("OutputPath already exists.");
        var OutputDirectory = Path.GetDirectoryName(OutputPath) ?? throw new InvalidOperationException("OutputPath has no directory.");
        Directory.CreateDirectory(OutputDirectory);
        var JobDirectory = Workspace.ResolveDirectory($".musicmcp/PluginJobs/{Guid.NewGuid():N}");
        Directory.CreateDirectory(JobDirectory);
        var EventPath = Path.Combine(JobDirectory, "Events.mmpevt");
        var TemporaryOutput = Path.Combine(JobDirectory, "Track.wav");
        string? StatePath = null;
        PluginStateReference? State = null;
        if (Request.StatePath is not null)
        {
            StatePath = Workspace.ResolveFile(Request.StatePath);
            var Hash = FileHash.GetSha256(StatePath);
            if (!string.IsNullOrWhiteSpace(Request.ExpectedStateSha256) && !string.Equals(Hash, Request.ExpectedStateSha256, StringComparison.OrdinalIgnoreCase)) return RenderFailure(PluginFailureKind.ModuleChanged, "State", "State hash does not match ExpectedStateSha256.");
            State = new PluginStateReference(Workspace.GetRelativePath(StatePath), Hash, new FileInfo(StatePath).Length, "ClapOpaqueV1");
        }

        try
        {
            using (var EventFile = new FileStream(EventPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) PluginEventCodec.Write(EventFile, CreateTrackEvents(Plan.SampleRate, Track));
            var Resolved = Resolver.Resolve(Request.PluginRootId, Request.ModulePath, Plugin.Descriptor.Identity.Format);
            var ModuleIdentity = GetModuleIdentity(Scan.Result.Module, Plugin.Descriptor);
            var MaximumTailSamples = checked((long)Math.Round(Request.MaximumTailSeconds * Plan.SampleRate, MidpointRounding.ToEven));
            var RequestId = Guid.NewGuid().ToString("N");
            var WorkerRequest = new PluginRenderInstrumentRequest(PluginProtocolVersion.Current, RequestId, "RenderInstrument", Plugin.Descriptor.Identity, ModuleIdentity,
                Resolved.ResolvedPath, Plan.SampleRate, Profile.BlockSize, (ulong)(uint)Plan.Seed, EventPath, TemporaryOutput, Track.LengthSamples, MaximumTailSamples,
                CreateTransport(Plan), Request.ParameterValues, State, StatePath);
            var Execution = await ExecuteWorkerAsync(JsonSerializer.Serialize(WorkerRequest, ProtocolJson), Request.TimeoutMilliseconds, CancellationToken);
            if (Execution.TimedOut) return RenderFailure(PluginFailureKind.WorkerTimedOut, "RenderInstrument", "Plugin rendering exceeded its deadline.", true, Execution.ExitCode);
            var Response = DeserializeResponse<PluginRenderInstrumentResponse>(Execution, RequestId, "RenderInstrument");
            if (!Response.Success || Response.Provenance is null || Response.OutputSha256 is null) return new PluginTrackRenderOutcome(false, Failure: Response.Failure ?? new PluginFailure(PluginFailureKind.ProcessingFailed, "RenderInstrument", "Worker failed without a structured reason."));
            Resolver.Revalidate(Resolved);
            if (!File.Exists(TemporaryOutput) || !string.Equals(FileHash.GetSha256(TemporaryOutput), Response.OutputSha256, StringComparison.OrdinalIgnoreCase)) return RenderFailure(PluginFailureKind.InvalidWorkerResponse, "Publish", "Rendered audio is missing or does not match its worker hash.");
            Workspace.RevalidateNewFile(OutputPath);
            File.Move(TemporaryOutput, OutputPath);
            return new PluginTrackRenderOutcome(true, new PluginTrackRenderResult(Workspace.GetRelativePath(OutputPath), Response.OutputSha256, Response.OutputFrames, Response.Peak, Revision, Track.Id, Response.Provenance));
        }
        finally
        {
            try { Directory.Delete(JobDirectory, true); } catch (IOException) { }
        }
    }

    private static PluginModuleIdentity GetModuleIdentity(PluginModuleSnapshot Module, PluginDescriptorSnapshot Descriptor) =>
        new(Module.ModuleSha256, Descriptor.DescriptorSha256, Module.Platform, Module.Architecture);

    private static PluginEventStream CreateTrackEvents(int SampleRate, CompiledTrack Track)
    {
        var Events = new List<PluginEvent>(Track.Notes.Count * 2);
        uint Sequence = 0;
        var NoteId = 0;
        foreach (var Note in Track.Notes.OrderBy(Item => Item.StartSample).ThenBy(Item => Item.MidiNote).ThenBy(Item => Item.Id, StringComparer.Ordinal))
        {
            var Velocity = Math.Clamp(Note.Velocity / 127d, 0, 1);
            Events.Add(new PluginEvent((ulong)Note.StartSample, Sequence++, PluginEventType.NoteOn, PluginEventFlags.None,
                PluginEventPayloadCodec.WriteNote(new PluginNotePayload(NoteId, 0, 0, (short)Note.MidiNote, Velocity))));
            Events.Add(new PluginEvent((ulong)(Note.StartSample + Note.DurationSamples), Sequence++, PluginEventType.NoteOff, PluginEventFlags.None,
                PluginEventPayloadCodec.WriteNote(new PluginNotePayload(NoteId, 0, 0, (short)Note.MidiNote, 0))));
            NoteId++;
        }

        return new PluginEventStream((uint)SampleRate, Events);
    }

    private static IReadOnlyList<PluginTransportPoint> CreateTransport(RenderPlan Plan)
    {
        var Quarters = Plan.TempoMap.Select(Item => Item.Quarter).Concat(Plan.MeterMap.Select(Item => Item.Quarter)).Distinct().Order().ToArray();
        var Results = new List<PluginTransportPoint>(Quarters.Length);
        foreach (var Quarter in Quarters)
        {
            var Tempo = Plan.TempoMap.Last(Item => Item.Quarter <= Quarter).Bpm;
            var Meter = Plan.MeterMap.Last(Item => Item.Quarter <= Quarter);
            Results.Add(new PluginTransportPoint((ulong)GetSampleAtQuarter(Plan, Quarter), (double)Quarter.ToDecimal(), Tempo, Meter.Numerator, Meter.Denominator, true));
        }

        return Results;
    }

    private static long GetSampleAtQuarter(RenderPlan Plan, Rational Target)
    {
        decimal Seconds = 0;
        var Changes = Plan.TempoMap.OrderBy(Item => Item.Quarter).ToArray();
        for (var Index = 0; Index < Changes.Length; Index++)
        {
            var Start = Changes[Index].Quarter;
            if (Target <= Start) break;
            var End = Index + 1 < Changes.Length && Changes[Index + 1].Quarter < Target ? Changes[Index + 1].Quarter : Target;
            Seconds += (End - Start).ToDecimal() * 60m / (decimal)Changes[Index].Bpm;
            if (End == Target) break;
        }

        return decimal.ToInt64(decimal.Round(Seconds * Plan.SampleRate, 0, MidpointRounding.ToEven));
    }

    private static TResponse DeserializeResponse<TResponse>(WorkerExecution Execution, string RequestId, string Operation) where TResponse : class
    {
        TResponse? Response;
        try { Response = JsonSerializer.Deserialize<TResponse>(Execution.Output.Trim(), ProtocolJson); }
        catch (JsonException) { Response = null; }
        if (Response is null) throw new InvalidDataException($"Plugin worker exited with code {Execution.ExitCode} without a valid {Operation} response.");
        var EnvelopeMatches = Response switch
        {
            PluginDescribePluginResponse Describe => Describe.ProtocolVersion == PluginProtocolVersion.Current && Describe.RequestId == RequestId,
            PluginRenderInstrumentResponse Render => Render.ProtocolVersion == PluginProtocolVersion.Current && Render.RequestId == RequestId,
            _ => false,
        };
        if (!EnvelopeMatches) throw new InvalidDataException("Plugin worker response did not match its request envelope.");
        return Response;
    }

    private static PluginDescribeOutcome DescribeFailure(PluginFailureKind Kind, string Stage, string Message, bool Retryable = false, int? ExitCode = null) =>
        new(false, Failure: new PluginFailure(Kind, Stage, Message, Retryable, ExitCode));

    private static PluginTrackRenderOutcome RenderFailure(PluginFailureKind Kind, string Stage, string Message, bool Retryable = false, int? ExitCode = null) =>
        new(false, Failure: new PluginFailure(Kind, Stage, Message, Retryable, ExitCode));

    private async Task<WorkerExecution> ExecuteWorkerAsync(string Payload, int TimeoutMilliseconds, CancellationToken CancellationToken, int MaximumOutputCharacters = 64 * 1024)
    {
        var Worker = Options.PluginWorkerExecutable ?? throw new InvalidOperationException("Plugin worker is not configured. Set --PluginWorker or MUSICMCP_PLUGIN_WORKER to the trusted MusicMcp.PluginWorker executable or DLL.");
        var WorkerPath = Path.GetFullPath(Worker);
        if (!File.Exists(WorkerPath)) throw new FileNotFoundException("Configured plugin worker does not exist.", WorkerPath);
        var IsDll = WorkerPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        var WorkingDirectory = Path.Combine(Path.GetTempPath(), $"MusicMcp.PluginWorker.{Guid.NewGuid():N}");
        Directory.CreateDirectory(WorkingDirectory);
        try
        {
            var Start = new ProcessStartInfo
            {
                FileName = IsDll ? "dotnet" : WorkerPath,
                WorkingDirectory = WorkingDirectory,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            if (IsDll) Start.ArgumentList.Add(WorkerPath);
            MinimizeEnvironment(Start);
            using var Process = new Process { StartInfo = Start };
            if (!Process.Start()) throw new InvalidOperationException("Plugin worker failed to start.");
            using var Job = PluginWorkerJob.Attach(Process, MaximumWorkerMemoryBytes);
            await Process.StandardInput.WriteLineAsync(Payload);
            Process.StandardInput.Close();
            using var Timeout = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
            Timeout.CancelAfter(TimeoutMilliseconds);
            try
            {
                var OutputTask = ReadBoundedAsync(Process.StandardOutput, MaximumOutputCharacters, Timeout.Token);
                var ErrorTask = ReadBoundedAsync(Process.StandardError, 16 * 1024, Timeout.Token);
                await Process.WaitForExitAsync(Timeout.Token);
                var Output = await OutputTask;
                var Error = await ErrorTask;
                return new WorkerExecution(Output, Error, Process.ExitCode, false);
            }
            catch (OperationCanceledException) when (!CancellationToken.IsCancellationRequested)
            {
                TryKill(Process);
                return new WorkerExecution(string.Empty, string.Empty, Process.HasExited ? Process.ExitCode : null, true);
            }
            catch
            {
                TryKill(Process);
                throw;
            }
        }
        finally
        {
            try { Directory.Delete(WorkingDirectory, true); } catch (IOException) { }
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader Reader, int MaximumCharacters, CancellationToken CancellationToken)
    {
        var Result = new StringBuilder();
        var Buffer = new char[4096];
        int Read;
        while ((Read = await Reader.ReadAsync(Buffer, CancellationToken)) > 0)
        {
            if (Result.Length + Read > MaximumCharacters) throw new InvalidDataException("Plugin worker output exceeded its bound.");
            Result.Append(Buffer, 0, Read);
        }

        return Result.ToString();
    }

    private static void MinimizeEnvironment(ProcessStartInfo Start)
    {
        var Allowed = new[] { "SystemRoot", "WINDIR", "TEMP", "TMP", "PATH", "DOTNET_ROOT", "DOTNET_HOST_PATH", "ProgramData", "CommonProgramFiles", "LOCALAPPDATA" };
        var Values = Allowed.ToDictionary(Item => Item, Environment.GetEnvironmentVariable, StringComparer.OrdinalIgnoreCase);
        Start.Environment.Clear();
        foreach (var Pair in Values)
        {
            if (!string.IsNullOrWhiteSpace(Pair.Value)) Start.Environment[Pair.Key] = Pair.Value;
        }

        Start.Environment["MUSICMCP_PLUGIN_WORKER"] = "1";
    }

    private static void ValidateTimeout(int TimeoutMilliseconds)
    {
        if (TimeoutMilliseconds is < 100 or > 30_000) throw new ArgumentOutOfRangeException(nameof(TimeoutMilliseconds), "TimeoutMilliseconds must be 100..30000.");
    }

    private static PluginScanOutcome Failure(PluginFailureKind Kind, string Stage, string Message, bool Retryable = false, int? ExitCode = null) =>
        new(false, Failure: new PluginFailure(Kind, Stage, Message, Retryable, ExitCode));

    private static void TryKill(Process Process)
    {
        try { Process.Kill(true); } catch (InvalidOperationException) { }
    }

    private sealed record LegacyWorkerResponse(bool Success, string? Sha256, string? BinaryFormat, long ByteSize, string? ProductName, string? FileVersion, bool EntryPointMarkerFound, string? Error);
    private sealed record WorkerExecution(string Output, string Error, int? ExitCode, bool TimedOut);
}
