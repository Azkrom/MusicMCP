using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using MusicMcp.Audio;
using MusicMcp.Compiler;
using MusicMcp.Domain;
using MusicMcp.IO;
using MusicMcp.Midi;
using MusicMcp.Renderers.Abstractions;

namespace MusicMcp.Renderers.FluidSynth;

public sealed record FluidSynthCapabilities(string ExecutablePath, string ExecutableSha256, string VersionText);

public sealed record RenderedTrack(string TrackId, string MidiPath, string RawWavPath, long Length, string SoundFontPath, string SoundFontSha256);

public sealed class FluidSynthRenderer(MidiExporter MidiExporter) : IInstrumentRenderer
{
    public string Backend => "FluidSynth";

    public async Task<IInstrumentRendererSession> OpenSessionAsync(InstrumentRendererSessionRequest Request, CancellationToken CancellationToken)
    {
        if (!Request.RuntimeOptions.TryGetValue("FluidSynthExecutable", out var Executable))
        {
            throw new InvalidOperationException("FluidSynthExecutable runtime option is required for the FluidSynth renderer.");
        }

        var Capabilities = await GetCapabilitiesAsync(Executable, CancellationToken);
        return new Session(this, Request, Capabilities);
    }

    public async Task<FluidSynthCapabilities> GetCapabilitiesAsync(string Executable, CancellationToken CancellationToken)
    {
        var ExecutablePath = ResolveExecutable(Executable);
        var Result = await RunAsync(ExecutablePath, ["-ni", "-a", "file", "-V"], Path.GetTempPath(), CancellationToken);
        if (Result.ExitCode != 0)
        {
            throw new InvalidOperationException($"FluidSynth capability probe failed: {Result.Error}");
        }

        var Version = string.Join("; ", new[] { Result.Output, Result.Error }
            .SelectMany(Item => Item.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(Item =>
                Item.StartsWith("FluidSynth runtime version", StringComparison.Ordinal) ||
                Item.StartsWith("FluidSynth executable version", StringComparison.Ordinal) ||
                Item.StartsWith("Sample type=", StringComparison.Ordinal)));
        return new FluidSynthCapabilities(ExecutablePath, FileHash.GetSha256(ExecutablePath), Version);
    }

    public async Task<RenderedTrack> RenderTrackAsync(
        RenderPlan Plan,
        CompiledTrack Track,
        ProjectAsset SoundFont,
        string ProjectRoot,
        string JobDirectory,
        FluidSynthCapabilities Capabilities,
        CancellationToken CancellationToken)
    {
        var FileSystem = new WorkspaceFileSystem(ProjectRoot);
        var SoundFontPath = FileSystem.ResolveExistingFile(SoundFont.Path);
        var SoundFontHash = FileHash.GetSha256(SoundFontPath);
        if (!string.IsNullOrWhiteSpace(SoundFont.Sha256) && !string.Equals(SoundFont.Sha256, SoundFontHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"SoundFont '{SoundFont.Id}' does not match its declared SHA-256 hash.");
        }

        var FileName = GetSafeFileName(Track.Id);
        var MidiPath = Path.Combine(JobDirectory, $"{FileName}.mid");
        var WavPath = Path.Combine(JobDirectory, $"{FileName}.raw.wav");
        MidiExporter.WriteTrack(Plan, Track.Id, MidiPath);
        var Arguments = new[]
        {
            "-ni",
            "-F", WavPath,
            "-T", "wav",
            "-O", "float",
            "-r", Plan.SampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-g", "1",
            "-R", "0",
            "-C", "0",
            SoundFontPath,
            MidiPath,
        };
        FileSystem.RevalidateExistingFile(SoundFontPath);
        var Result = await RunAsync(Capabilities.ExecutablePath, Arguments, JobDirectory, CancellationToken);
        if (Result.ExitCode != 0 || !File.Exists(WavPath))
        {
            throw new InvalidOperationException($"FluidSynth failed for track '{Track.Id}' with exit code {Result.ExitCode}: {Result.Error}");
        }

        FileSystem.RevalidateExistingFile(SoundFontPath);
        using var Audio = new WavBlockSource(WavPath);
        if (Audio.SampleRate != Plan.SampleRate)
        {
            throw new InvalidDataException($"FluidSynth returned {Audio.SampleRate} Hz for a {Plan.SampleRate} Hz render.");
        }

        return new RenderedTrack(Track.Id, MidiPath, WavPath, Audio.Length, SoundFontPath, SoundFontHash);
    }

    public static string ResolveExecutable(string Executable)
    {
        if (Path.IsPathRooted(Executable))
        {
            var FullPath = Path.GetFullPath(Executable);
            return File.Exists(FullPath) ? FullPath : throw new FileNotFoundException("FluidSynth executable was not found.", FullPath);
        }

        var Extensions = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", ".bat", string.Empty } : new[] { string.Empty };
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

        throw new FileNotFoundException($"FluidSynth executable '{Executable}' was not found. Pass --FluidSynth with an absolute path.");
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

        StartInfo.Environment.Clear();
        StartInfo.Environment["PATH"] = Path.GetDirectoryName(ExecutablePath) ?? string.Empty;
        StartInfo.Environment["LANG"] = "C";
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

            if (Total < 64 * 1024)
            {
                var Retained = Math.Min(Count, (64 * 1024) - Total);
                Result.Append(Buffer, 0, Retained);
                Total += Retained;
            }
        }

        return Result.ToString();
    }

    private static string GetSafeFileName(string Value) => string.Concat(Value.Select(Character => char.IsLetterOrDigit(Character) || Character is '-' or '_' ? Character : '_'));

    private sealed record ProcessResult(int ExitCode, string Output, string Error);

    private sealed class Session(FluidSynthRenderer Renderer, InstrumentRendererSessionRequest Request, FluidSynthCapabilities Capabilities) : IInstrumentRendererSession
    {
        public RendererBackendInfo Info { get; } = new(
            "FluidSynth",
            typeof(FluidSynthRenderer).Assembly.GetName().Version?.ToString() ?? "unknown",
            "StrictOnPinnedRuntime",
            FileHash.GetSha256(typeof(FluidSynthRenderer).Assembly.Location),
            Capabilities.ExecutablePath,
            Capabilities.VersionText,
            Capabilities.ExecutableSha256);

        public InstrumentRenderDescriptor DescribeTrack(CompiledTrack Track)
        {
            var (Binding, Asset, SoundFontHash) = GetInputs(Track);
            return new InstrumentRenderDescriptor(
                [new RendererAssetUse(Asset.Id, Asset.Path, SoundFontHash)],
                GetProvenance(Binding));
        }

        public async Task<RenderedInstrumentSource> OpenTrackAsync(CompiledTrack Track, CancellationToken CancellationToken)
        {
            var (Binding, Asset, _) = GetInputs(Track);

            var Rendered = await Renderer.RenderTrackAsync(Request.Plan, Track, Asset, Request.ProjectRoot, Request.JobDirectory, Capabilities, CancellationToken);
            return new RenderedInstrumentSource(
                new WavBlockSource(Rendered.RawWavPath),
                [new RendererAssetUse(Asset.Id, Asset.Path, Rendered.SoundFontSha256)],
                GetProvenance(Binding));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private (RenderBinding Binding, ProjectAsset Asset, string SoundFontHash) GetInputs(CompiledTrack Track)
        {
            var Binding = Track.Binding ?? throw new InvalidOperationException($"Track '{Track.Id}' has no render binding.");
            if (string.IsNullOrWhiteSpace(Binding.AssetRef) || !Request.Assets.TryGetValue(Binding.AssetRef, out var Asset))
            {
                throw new InvalidDataException($"FluidSynth track '{Track.Id}' has no resolvable SoundFont asset.");
            }

            var FileSystem = new WorkspaceFileSystem(Request.ProjectRoot);
            var SoundFontPath = FileSystem.ResolveExistingFile(Asset.Path);
            var SoundFontHash = FileHash.GetSha256(SoundFontPath);
            if (!string.IsNullOrWhiteSpace(Asset.Sha256) && !string.Equals(Asset.Sha256, SoundFontHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"SoundFont '{Asset.Id}' does not match its declared SHA-256 hash.");
            }

            FileSystem.RevalidateExistingFile(SoundFontPath);
            return (Binding, Asset, SoundFontHash);
        }

        private static InstrumentRenderProvenance GetProvenance(RenderBinding Binding)
        {
            var Parameters = $"Bank={Binding.Bank};Program={Binding.Program};DrumMap={string.Join(',', Binding.DrumMap.OrderBy(Item => Item.Key, StringComparer.Ordinal).Select(Item => $"{Item.Key}:{Item.Value}"))}";
            return new InstrumentRenderProvenance(
                "FluidSynth",
                $"Bank{Binding.Bank}.Program{Binding.Program}",
                Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Parameters))));
        }
    }
}
