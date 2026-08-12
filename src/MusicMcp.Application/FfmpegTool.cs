using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using MusicMcp.IO;
using MusicMcp.Analysis;

namespace MusicMcp.Application;

public sealed record FfmpegCapabilities(string ExecutablePath, string ExecutableSha256, string VersionText);

public sealed class FfmpegTool
{
    public async Task<FfmpegCapabilities> GetCapabilitiesAsync(string Executable, CancellationToken CancellationToken)
    {
        var ExecutablePath = ResolveExecutable(Executable);
        var Result = await RunAsync(ExecutablePath, ["-version"], Path.GetTempPath(), CancellationToken);
        if (Result.ExitCode != 0)
        {
            throw new InvalidOperationException($"FFmpeg capability probe failed: {Result.Error}");
        }

        var Version = Result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "unknown";
        return new FfmpegCapabilities(ExecutablePath, GetFileHash(ExecutablePath), Version);
    }

    public async Task EncodeFlacAsync(FfmpegCapabilities Capabilities, string InputWav, string OutputFlac, CancellationToken CancellationToken)
    {
        var Result = await RunAsync(Capabilities.ExecutablePath, [
            "-nostdin", "-hide_banner", "-loglevel", "error",
            "-i", InputWav,
            "-map_metadata", "-1",
            "-c:a", "flac",
            "-compression_level", "8",
            OutputFlac,
        ], Path.GetDirectoryName(OutputFlac)!, CancellationToken);
        if (Result.ExitCode != 0 || !File.Exists(OutputFlac))
        {
            throw new InvalidOperationException($"FFmpeg FLAC export failed: {Result.Error}");
        }
    }

    public async Task<LoudnessMetrics> AnalyzeLoudnessAsync(FfmpegCapabilities Capabilities, string InputWav, CancellationToken CancellationToken)
    {
        var Result = await RunAsync(Capabilities.ExecutablePath, [
            "-nostdin", "-hide_banner", "-i", InputWav,
            "-af", "loudnorm=I=-23:LRA=7:TP=-2:print_format=json",
            "-f", "null", "-",
        ], Path.GetDirectoryName(InputWav)!, CancellationToken);
        if (Result.ExitCode != 0)
        {
            throw new InvalidOperationException($"FFmpeg loudness analysis failed: {Result.Error}");
        }

        var Start = Result.Error.LastIndexOf('{');
        var End = Result.Error.LastIndexOf('}');
        if (Start < 0 || End <= Start)
        {
            throw new InvalidDataException("FFmpeg loudnorm did not return its JSON measurement object.");
        }

        using var Document = JsonDocument.Parse(Result.Error[(Start)..(End + 1)]);
        var Root = Document.RootElement;
        return new LoudnessMetrics(
            GetNumber(Root, "input_i"),
            GetNumber(Root, "input_lra"),
            GetNumber(Root, "input_tp"),
            GetNumber(Root, "input_thresh"),
            "FFmpeg.loudnorm");
    }

    public static string ResolveExecutable(string Executable)
    {
        if (Path.IsPathRooted(Executable))
        {
            var FullPath = Path.GetFullPath(Executable);
            return File.Exists(FullPath) ? FullPath : throw new FileNotFoundException("FFmpeg executable was not found.", FullPath);
        }

        var Extensions = OperatingSystem.IsWindows() ? new[] { ".exe", string.Empty } : new[] { string.Empty };
        foreach (var DirectoryPath in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var Extension in Extensions)
            {
                var Candidate = Path.Combine(DirectoryPath, Executable + Extension);
                if (File.Exists(Candidate))
                {
                    return Path.GetFullPath(Candidate);
                }
            }
        }

        throw new FileNotFoundException($"FFmpeg executable '{Executable}' was not found. Pass --Ffmpeg with an absolute path.");
    }

    private static async Task<ProcessResult> RunAsync(string ExecutablePath, IEnumerable<string> Arguments, string WorkingDirectory, CancellationToken CancellationToken)
    {
        var StartInfo = new ProcessStartInfo
        {
            FileName = ExecutablePath,
            WorkingDirectory = WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var Argument in Arguments)
        {
            StartInfo.ArgumentList.Add(Argument);
        }

        using var Process = new Process { StartInfo = StartInfo };
        if (!Process.Start())
        {
            throw new InvalidOperationException($"Unable to start '{ExecutablePath}'.");
        }

        var OutputTask = ReadBoundedAsync(Process.StandardOutput, CancellationToken);
        var ErrorTask = ReadBoundedAsync(Process.StandardError, CancellationToken);
        try
        {
            await Process.WaitForExitAsync(CancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (!Process.HasExited)
            {
                Process.Kill(true);
            }

            throw;
        }

        return new ProcessResult(Process.ExitCode, await OutputTask, await ErrorTask);
    }

    private static async Task<string> ReadBoundedAsync(StreamReader Reader, CancellationToken CancellationToken)
    {
        var Buffer = new char[4096];
        var Total = 0;
        var Result = new System.Text.StringBuilder();
        while (true)
        {
            var Count = await Reader.ReadAsync(Buffer, CancellationToken);
            if (Count == 0)
            {
                break;
            }

            if (Total < 256 * 1024)
            {
                var Retained = Math.Min(Count, (256 * 1024) - Total);
                Result.Append(Buffer, 0, Retained);
                Total += Retained;
            }
        }

        return Result.ToString();
    }

    private static double GetNumber(JsonElement Root, string Name)
    {
        var Text = Root.GetProperty(Name).GetString() ?? throw new InvalidDataException($"FFmpeg loudnorm field '{Name}' is empty.");
        return double.Parse(Text, NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    private static string GetFileHash(string Path) => FileHash.GetSha256(Path);

    private sealed record ProcessResult(int ExitCode, string Output, string Error);
}
