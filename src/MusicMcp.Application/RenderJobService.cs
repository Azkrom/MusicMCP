using System.Collections.Concurrent;
using System.Text.Json;

namespace MusicMcp.Application;

public sealed class RenderJobService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly ProjectWorkspace Workspace;
    private readonly ProjectAgentService ProjectAgentService;
    private readonly RenderService RenderService;
    private readonly RenderServerOptions Options;
    private readonly string JobStateDirectory;
    private readonly ConcurrentDictionary<string, RenderJobStatus> Jobs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> Cancellations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> Tasks = new(StringComparer.Ordinal);

    public RenderJobService(
        ProjectWorkspace Workspace,
        ProjectAgentService ProjectAgentService,
        RenderService RenderService,
        RenderServerOptions Options)
    {
        this.Workspace = Workspace;
        this.ProjectAgentService = ProjectAgentService;
        this.RenderService = RenderService;
        this.Options = Options;
        JobStateDirectory = Workspace.ResolveDirectory(".musicmcp/Jobs");
        Directory.CreateDirectory(JobStateDirectory);
        _ = Workspace.ResolveDirectory(".musicmcp/Jobs", true);
        LoadExistingJobs();
    }

    public RenderJobStatus Start(RenderJobRequest Request)
    {
        var Inspection = ProjectAgentService.Inspect(Request.ProjectPath, MaximumEvents: 0);
        if (!Inspection.IsValid)
        {
            throw new InvalidOperationException("The project is invalid. Call ProjectValidate and repair its diagnostics before rendering.");
        }

        if (!string.Equals(Inspection.Revision, Request.ExpectedRevision, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Revision conflict: expected '{Request.ExpectedRevision}', current revision is '{Inspection.Revision}'.");
        }

        var ProjectFile = Workspace.ResolveFile(Request.ProjectPath);
        var ProjectDirectory = Path.GetDirectoryName(ProjectFile)!;
        var JobId = $"Render.{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.{Guid.NewGuid():N}";
        var OutputDirectory = Workspace.ResolveDirectory(Workspace.GetRelativePath(Path.Combine(ProjectDirectory, "Renders", JobId)));
        var Status = new RenderJobStatus(
            JobId,
            "Queued",
            Request.ProjectPath,
            Inspection.Revision,
            Workspace.GetRelativePath(OutputDirectory),
            DateTimeOffset.UtcNow);
        Jobs[JobId] = Status;
        Persist(Status);

        var Cancellation = new CancellationTokenSource();
        Cancellations[JobId] = Cancellation;
        Tasks[JobId] = Task.Run(() => RunAsync(Status, Request, ProjectFile, OutputDirectory, Cancellation.Token));
        return Status;
    }

    public async Task<RenderJobStatus> GetAsync(string JobId, int WaitMilliseconds = 0, CancellationToken CancellationToken = default)
    {
        WaitMilliseconds = Math.Clamp(WaitMilliseconds, 0, 30_000);
        if (!Jobs.TryGetValue(JobId, out var Status))
        {
            throw new KeyNotFoundException($"Render job '{JobId}' does not exist.");
        }

        if (WaitMilliseconds > 0 && Tasks.TryGetValue(JobId, out var Task) && !Task.IsCompleted)
        {
            await Task.WaitAsync(TimeSpan.FromMilliseconds(WaitMilliseconds), CancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            Status = Jobs[JobId];
        }

        return Status;
    }

    public RenderJobStatus Cancel(string JobId)
    {
        if (!Jobs.TryGetValue(JobId, out var Status))
        {
            throw new KeyNotFoundException($"Render job '{JobId}' does not exist.");
        }

        if (Cancellations.TryGetValue(JobId, out var Cancellation))
        {
            Cancellation.Cancel();
        }

        return Status;
    }

    private async Task RunAsync(RenderJobStatus Initial, RenderJobRequest Request, string ProjectFile, string OutputDirectory, CancellationToken CancellationToken)
    {
        Update(Initial with { State = "Running", StartedAtUtc = DateTimeOffset.UtcNow });
        try
        {
            Workspace.RevalidateExistingFile(ProjectFile);
            _ = Workspace.ResolveDirectory(Workspace.GetRelativePath(OutputDirectory));
            var Outcome = await RenderService.RenderAsync(new RenderRequest(
                ProjectFile,
                OutputDirectory,
                Options.FluidSynthExecutable,
                Request.ProfileId,
                Request.SectionId,
                Request.StartBar,
                Request.EndBar,
                Request.ExportFlac,
                Options.FfmpegExecutable,
                Request.AnalyzeLoudness,
                Math.Clamp(Request.MaximumMemoryMb, 64, 32_768) * 1024L * 1024L,
                Initial.Revision,
                Request.CacheMode), CancellationToken);
            var PublicOutcome = Outcome with
            {
                OutputDirectory = Workspace.GetRelativePath(Outcome.OutputDirectory),
                MasterPath = Workspace.GetRelativePath(Outcome.MasterPath),
                MidiPath = Workspace.GetRelativePath(Outcome.MidiPath),
                AnalysisPath = Workspace.GetRelativePath(Outcome.AnalysisPath),
                ManifestPath = Workspace.GetRelativePath(Outcome.ManifestPath),
                SnapshotPath = Workspace.GetRelativePath(Outcome.SnapshotPath),
                FlacPath = Outcome.FlacPath is null ? null : Workspace.GetRelativePath(Outcome.FlacPath),
            };
            Update(Jobs[Initial.JobId] with { State = "Completed", CompletedAtUtc = DateTimeOffset.UtcNow, Outcome = PublicOutcome });
        }
        catch (OperationCanceledException)
        {
            Update(Jobs[Initial.JobId] with { State = "Cancelled", CompletedAtUtc = DateTimeOffset.UtcNow });
        }
        catch (Exception Exception)
        {
            Update(Jobs[Initial.JobId] with { State = "Failed", CompletedAtUtc = DateTimeOffset.UtcNow, Error = Exception.Message });
        }
        finally
        {
            if (Cancellations.TryRemove(Initial.JobId, out var Source))
            {
                Source.Dispose();
            }

            Tasks.TryRemove(Initial.JobId, out _);
        }
    }

    private void Update(RenderJobStatus Status)
    {
        Jobs[Status.JobId] = Status;
        Persist(Status);
    }

    private void Persist(RenderJobStatus Status)
    {
        var Path = GetJobPath(Status.JobId);
        var TemporaryPath = Path + ".tmp";
        Workspace.RevalidateNewFile(TemporaryPath);
        File.WriteAllText(TemporaryPath, JsonSerializer.Serialize(Status, JsonOptions) + Environment.NewLine);
        Workspace.RevalidateExistingFile(TemporaryPath);
        Workspace.RevalidateNewFile(Path);
        File.Move(TemporaryPath, Path, true);
    }

    private void LoadExistingJobs()
    {
        foreach (var Path in Directory.EnumerateFiles(JobStateDirectory, "*.json"))
        {
            try
            {
                var Status = JsonSerializer.Deserialize<RenderJobStatus>(File.ReadAllText(Path), JsonOptions);
                if (Status is null)
                {
                    continue;
                }

                if (Status.State is "Queued" or "Running")
                {
                    Status = Status with { State = "Failed", CompletedAtUtc = DateTimeOffset.UtcNow, Error = "The MCP server exited before this render completed." };
                    Persist(Status);
                }

                Jobs[Status.JobId] = Status;
            }
            catch (JsonException)
            {
                // A malformed historical job record is ignored; project data is never affected.
            }
        }
    }

    private string GetJobPath(string JobId) => Path.Combine(JobStateDirectory, $"{string.Concat(JobId.Select(Character => char.IsLetterOrDigit(Character) || Character is '.' or '-' ? Character : '_'))}.json");
}
