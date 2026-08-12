using System.Diagnostics;
using System.Text.Json;

namespace MusicMcp.Application;

public sealed record PluginHostCapabilities(
    IReadOnlyList<string> Formats,
    string Isolation,
    bool LoadsPlugins,
    bool RendersAudio,
    string? WorkerExecutable,
    IReadOnlyList<string> SecurityLimits);

public sealed record PluginInspectRequest(string PluginPath, string Format, string? ExpectedSha256 = null, int TimeoutMilliseconds = 5_000);

public sealed record PluginInspection(
    string PluginPath, string Format, string Sha256, string BinaryFormat, long ByteSize,
    string? ProductName, string? FileVersion, bool EntryPointMarkerFound,
    string Confidence, IReadOnlyList<string> Warnings);

public sealed class PluginInspectionService(ProjectWorkspace Workspace, RenderServerOptions Options)
{
    public PluginHostCapabilities GetCapabilities() => new(
        ["Clap", "Vst3"], "DedicatedProcess", false, false, Options.PluginWorkerExecutable,
        ["Workspace-contained exact binary paths", "512 MiB binary limit", "Bounded request/output", "Hard timeout with process-tree termination", "No dynamic library loading in discovery slice"]);

    public async Task<PluginInspection> InspectAsync(PluginInspectRequest Request, CancellationToken CancellationToken)
    {
        if (Request.Format is not ("Clap" or "Vst3")) throw new ArgumentException("Format must be Clap or Vst3.", nameof(Request));
        if (Request.TimeoutMilliseconds is < 100 or > 30_000) throw new ArgumentOutOfRangeException(nameof(Request.TimeoutMilliseconds), "TimeoutMilliseconds must be 100..30000.");
        var FullPath = Workspace.ResolveFile(Request.PluginPath);
        Workspace.RevalidateExistingFile(FullPath);
        var Worker = Options.PluginWorkerExecutable ?? throw new InvalidOperationException("Plugin worker is not configured. Set --PluginWorker or MUSICMCP_PLUGIN_WORKER to the trusted MusicMcp.PluginWorker executable or DLL.");
        var WorkerPath = Path.GetFullPath(Worker);
        if (!File.Exists(WorkerPath)) throw new FileNotFoundException("Configured plugin worker does not exist.", WorkerPath);
        var Start = new ProcessStartInfo { FileName = WorkerPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? "dotnet" : WorkerPath, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        if (Start.FileName == "dotnet") Start.ArgumentList.Add(WorkerPath);
        using var Process = new Process { StartInfo = Start };
        if (!Process.Start()) throw new InvalidOperationException("Plugin worker failed to start.");
        await Process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { Command = "Inspect", Request.Format, Path = FullPath }));
        Process.StandardInput.Close();
        using var Timeout = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        Timeout.CancelAfter(Request.TimeoutMilliseconds);
        string Output;
        try
        {
            var OutputTask = Process.StandardOutput.ReadToEndAsync(Timeout.Token);
            var ErrorTask = Process.StandardError.ReadToEndAsync(Timeout.Token);
            await Process.WaitForExitAsync(Timeout.Token);
            Output = await OutputTask;
            var Error = await ErrorTask;
            if (Output.Length > 64 * 1024 || Error.Length > 16 * 1024) throw new InvalidDataException("Plugin worker output exceeded its bound.");
        }
        catch (OperationCanceledException)
        {
            try { Process.Kill(true); } catch (InvalidOperationException) { }
            throw new TimeoutException("Plugin inspection worker exceeded its deadline.");
        }

        var Response = JsonSerializer.Deserialize<WorkerResponse>(Output.Trim()) ?? throw new InvalidDataException("Plugin worker returned invalid JSON.");
        if (!Response.Success) throw new InvalidDataException($"Plugin worker rejected the binary: {Response.Error}");
        Workspace.RevalidateExistingFile(FullPath);
        if (!string.IsNullOrWhiteSpace(Request.ExpectedSha256) && !string.Equals(Request.ExpectedSha256, Response.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Plugin hash does not match ExpectedSha256.");
        return new PluginInspection(Workspace.GetRelativePath(FullPath), Request.Format, Response.Sha256!, Response.BinaryFormat!, Response.ByteSize,
            Response.ProductName, Response.FileVersion, Response.EntryPointMarkerFound, "StaticMarkerOnly",
            ["Entry-point presence is a byte-marker hint, not proof that the plugin is safe, compatible, or loadable.", "This phase does not execute or render through third-party plugin code."]);
    }

    private sealed record WorkerResponse(bool Success, string? Sha256, string? BinaryFormat, long ByteSize, string? ProductName, string? FileVersion, bool EntryPointMarkerFound, string? Error);
}
