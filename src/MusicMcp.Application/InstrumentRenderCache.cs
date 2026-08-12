using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using MusicMcp.Audio;
using MusicMcp.Compiler;
using MusicMcp.IO;
using MusicMcp.Renderers.Abstractions;

namespace MusicMcp.Application;

public sealed record InstrumentCacheRequest(
    RenderPlan Plan,
    CompiledTrack Track,
    RendererBackendInfo Renderer,
    InstrumentRenderDescriptor Descriptor,
    string ProjectRoot,
    int BlockSize,
    string Mode);

public sealed record CachedInstrumentSource(
    IAudioBlockSource Source,
    IReadOnlyList<RendererAssetUse> Assets,
    InstrumentRenderProvenance Provenance,
    string? CacheKey,
    string Status,
    string AudioSha256);

public sealed record InstrumentCacheEntryInspection(
    string Key,
    string Backend,
    string TrackId,
    long LengthFrames,
    long SizeBytes,
    DateTimeOffset CreatedAtUtc,
    string AudioSha256,
    string State);

public sealed record InstrumentCacheInspection(
    string CacheDirectory,
    int EntryCount,
    int ReturnedEntryCount,
    bool Truncated,
    long TotalBytes,
    IReadOnlyList<InstrumentCacheEntryInspection> Entries);

public sealed record InstrumentCachePruneResult(
    string CacheDirectory,
    bool DryRun,
    long MaximumBytes,
    int RemovedEntryCount,
    long ReclaimedBytes,
    long RemainingBytes,
    bool RemovedKeysTruncated,
    IReadOnlyList<string> RemovedKeys);

public sealed class InstrumentRenderCache
{
    private const int CacheFormatVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public async Task<CachedInstrumentSource> OpenTrackAsync(
        InstrumentCacheRequest Request,
        Func<Task<RenderedInstrumentSource>> Render,
        CancellationToken CancellationToken)
    {
        var Mode = ParseMode(Request.Mode);
        if (Mode == "Bypass")
        {
            var BypassedRendered = await Render();
            return new CachedInstrumentSource(BypassedRendered.Source, BypassedRendered.Assets, BypassedRendered.Provenance, null, "Bypassed", string.Empty);
        }

        var Key = GetKey(Request);
        var Paths = GetPaths(Request.ProjectRoot, Key, true);
        await using var Lock = await AcquireLockAsync(Paths.LockPath, CancellationToken);
        var Hit = TryOpenHit(Paths, Key, Request.Plan.SampleRate);
        if (Hit is not null)
        {
            return Hit;
        }

        var Rendered = await Render();
        try
        {
            ValidateDescriptor(Request.Descriptor, Rendered);
            var TemporaryAudioPath = Paths.AudioPath + $".{Guid.NewGuid():N}.tmp";
            var TemporaryMetadataPath = Paths.MetadataPath + $".{Guid.NewGuid():N}.tmp";
            try
            {
                WriteSource(Rendered.Source, TemporaryAudioPath, Request.BlockSize, CancellationToken);
                var AudioSha256 = FileHash.GetSha256(TemporaryAudioPath);
                var Metadata = new CacheMetadata(
                    CacheFormatVersion,
                    Key,
                    Request.Renderer.Backend,
                    Request.Renderer.Version,
                    Request.Renderer.Determinism,
                    Request.Renderer.ImplementationSha256,
                    Request.Track.Id,
                    Request.Plan.SampleRate,
                    Rendered.Source.Length,
                    AudioSha256,
                    Rendered.Assets,
                    Rendered.Provenance,
                    DateTimeOffset.UtcNow);
                File.WriteAllText(TemporaryMetadataPath, JsonSerializer.Serialize(Metadata, JsonOptions) + Environment.NewLine);
                File.Move(TemporaryAudioPath, Paths.AudioPath, true);
                File.Move(TemporaryMetadataPath, Paths.MetadataPath, true);
                return new CachedInstrumentSource(
                    new WavBlockSource(Paths.AudioPath),
                    Metadata.Assets,
                    Metadata.Provenance,
                    Key,
                    "Miss",
                    AudioSha256);
            }
            finally
            {
                DeleteIfExists(TemporaryAudioPath);
                DeleteIfExists(TemporaryMetadataPath);
            }
        }
        finally
        {
            Rendered.Source.Dispose();
        }
    }

    public InstrumentCacheInspection Inspect(string ProjectRoot, int MaximumEntries = 200)
    {
        MaximumEntries = Math.Clamp(MaximumEntries, 0, 2_000);
        var CacheDirectory = GetCacheDirectory(ProjectRoot, false);
        if (!Directory.Exists(CacheDirectory))
        {
            return new InstrumentCacheInspection(".musicmcp/Cache/Instrument", 0, 0, false, 0, []);
        }

        var AllEntries = EnumerateEntries(ProjectRoot, CacheDirectory).OrderByDescending(Item => Item.CreatedAtUtc).ThenBy(Item => Item.Key, StringComparer.Ordinal).ToArray();
        var Entries = AllEntries.Take(MaximumEntries).ToArray();
        return new InstrumentCacheInspection(
            ".musicmcp/Cache/Instrument",
            AllEntries.Length,
            Entries.Length,
            Entries.Length < AllEntries.Length,
            AllEntries.Sum(Item => Item.SizeBytes),
            Entries);
    }

    public async Task<InstrumentCachePruneResult> PruneAsync(string ProjectRoot, long MaximumBytes, bool DryRun, CancellationToken CancellationToken)
    {
        if (MaximumBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaximumBytes), "Maximum cache size cannot be negative.");
        }

        var CacheDirectory = GetCacheDirectory(ProjectRoot, false);
        if (!Directory.Exists(CacheDirectory))
        {
            return new InstrumentCachePruneResult(".musicmcp/Cache/Instrument", DryRun, MaximumBytes, 0, 0, 0, false, []);
        }

        var Entries = EnumerateEntries(ProjectRoot, CacheDirectory)
            .OrderBy(Item => Item.CreatedAtUtc)
            .ThenBy(Item => Item.Key, StringComparer.Ordinal)
            .ToArray();
        var Remaining = Entries.Sum(Item => Item.SizeBytes);
        var RemovedKeys = new List<string>();
        var RemovedEntryCount = 0;
        long Reclaimed = 0;
        foreach (var Entry in Entries)
        {
            if (Remaining <= MaximumBytes)
            {
                break;
            }

            CancellationToken.ThrowIfCancellationRequested();
            var Paths = GetPaths(ProjectRoot, Entry.Key, false);
            if (!DryRun)
            {
                await using var Lock = await AcquireLockAsync(Paths.LockPath, CancellationToken);
                DeleteIfExists(Paths.MetadataPath);
                DeleteIfExists(Paths.AudioPath);
            }

            RemovedEntryCount++;
            if (RemovedKeys.Count < 200)
            {
                RemovedKeys.Add(Entry.Key);
            }
            Reclaimed += Entry.SizeBytes;
            Remaining -= Entry.SizeBytes;
        }

        return new InstrumentCachePruneResult(
            ".musicmcp/Cache/Instrument",
            DryRun,
            MaximumBytes,
            RemovedEntryCount,
            Reclaimed,
            Remaining,
            RemovedEntryCount > RemovedKeys.Count,
            RemovedKeys);
    }

    private static string ParseMode(string Mode) => Mode switch
    {
        "Use" => Mode,
        "Bypass" => Mode,
        _ => throw new ArgumentException("CacheMode must be Use or Bypass.", nameof(Mode)),
    };

    private static string GetKey(InstrumentCacheRequest Request)
    {
        var Binding = Request.Track.Binding ?? throw new InvalidOperationException($"Track '{Request.Track.Id}' has no render binding.");
        var KeyDocument = new
        {
            CacheFormatVersion,
            Runtime = new
            {
                Framework = RuntimeInformation.FrameworkDescription,
                OperatingSystem = RuntimeInformation.OSDescription,
                Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            },
            Renderer = new
            {
                Request.Renderer.Backend,
                Request.Renderer.Version,
                Request.Renderer.Determinism,
                Request.Renderer.ImplementationSha256,
                Request.Renderer.ExecutableVersion,
                Request.Renderer.ExecutableSha256,
            },
            Plan = new
            {
                Request.Plan.PulsesPerQuarter,
                Request.Plan.SampleRate,
                Request.Plan.Seed,
                Request.Plan.LengthSamples,
                TempoMap = Request.Plan.TempoMap.OrderBy(Item => Item.Tick).ToArray(),
                MeterMap = Request.Plan.MeterMap.OrderBy(Item => Item.Tick).ToArray(),
            },
            Track = new
            {
                Request.Track.Id,
                Request.Track.Name,
                Request.Track.Kind,
                Binding = new
                {
                    Binding.Backend,
                    Binding.AssetRef,
                    Binding.Preset,
                    Binding.Bank,
                    Binding.Program,
                    Parameters = (Binding.Parameters ?? new Dictionary<string, double>()).OrderBy(Item => Item.Key, StringComparer.Ordinal).ToArray(),
                    DrumMap = Binding.DrumMap.OrderBy(Item => Item.Key, StringComparer.Ordinal).ToArray(),
                    Binding.Sampler,
                },
                Notes = Request.Track.Notes.OrderBy(Item => Item.StartTick).ThenBy(Item => Item.Id, StringComparer.Ordinal).ToArray(),
            },
            Assets = Request.Descriptor.Assets.OrderBy(Item => Item.Id, StringComparer.Ordinal).Select(Item => new { Item.Id, Item.Sha256 }).ToArray(),
            Request.Descriptor.Provenance,
        };
        var Bytes = JsonSerializer.SerializeToUtf8Bytes(KeyDocument);
        return Convert.ToHexStringLower(SHA256.HashData(Bytes));
    }

    private static CachedInstrumentSource? TryOpenHit(CachePaths Paths, string Key, int SampleRate)
    {
        if (!File.Exists(Paths.MetadataPath) || !File.Exists(Paths.AudioPath))
        {
            return null;
        }

        try
        {
            var Metadata = JsonSerializer.Deserialize<CacheMetadata>(File.ReadAllText(Paths.MetadataPath));
            if (Metadata is null || Metadata.FormatVersion != CacheFormatVersion || Metadata.Key != Key || Metadata.SampleRate != SampleRate)
            {
                throw new InvalidDataException("Cache metadata does not match the requested key.");
            }

            var AudioSha256 = FileHash.GetSha256(Paths.AudioPath);
            if (!string.Equals(AudioSha256, Metadata.AudioSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Cached audio hash does not match its metadata.");
            }

            var Source = new WavBlockSource(Paths.AudioPath);
            if (Source.SampleRate != Metadata.SampleRate || Source.Length != Metadata.LengthFrames)
            {
                Source.Dispose();
                throw new InvalidDataException("Cached audio dimensions do not match its metadata.");
            }

            return new CachedInstrumentSource(Source, Metadata.Assets, Metadata.Provenance, Key, "Hit", AudioSha256);
        }
        catch (Exception Exception) when (Exception is IOException or JsonException or InvalidDataException)
        {
            DeleteIfExists(Paths.MetadataPath);
            DeleteIfExists(Paths.AudioPath);
            return null;
        }
    }

    private static void WriteSource(IAudioBlockSource Source, string Path, int BlockSize, CancellationToken CancellationToken)
    {
        var Left = ArrayPool<float>.Shared.Rent(BlockSize);
        var Right = ArrayPool<float>.Shared.Rent(BlockSize);
        try
        {
            using var Writer = new StreamingWavWriter(Path, Source.SampleRate, 32, 0);
            for (long Start = 0; Start < Source.Length; Start += BlockSize)
            {
                CancellationToken.ThrowIfCancellationRequested();
                var Count = checked((int)Math.Min(BlockSize, Source.Length - Start));
                var LeftBlock = Left.AsSpan(0, Count);
                var RightBlock = Right.AsSpan(0, Count);
                _ = Source.ReadBlock(Start, LeftBlock, RightBlock);
                Writer.Write(LeftBlock, RightBlock);
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(Left);
            ArrayPool<float>.Shared.Return(Right);
        }
    }

    private static void ValidateDescriptor(InstrumentRenderDescriptor Expected, RenderedInstrumentSource Actual)
    {
        if (Expected.Provenance != Actual.Provenance || !Expected.Assets.SequenceEqual(Actual.Assets))
        {
            throw new InvalidDataException("Renderer output provenance changed after its cache descriptor was calculated.");
        }
    }

    private static CachePaths GetPaths(string ProjectRoot, string Key, bool Create)
    {
        if (Key.Length != 64 || Key.Any(Character => !Uri.IsHexDigit(Character)))
        {
            throw new ArgumentException("A cache key must be 64 hexadecimal characters.", nameof(Key));
        }

        var CacheDirectory = GetCacheDirectory(ProjectRoot, Create);
        var FileSystem = new WorkspaceFileSystem(ProjectRoot);
        var Shard = Path.Combine(CacheDirectory, Key[..2]);
        if (Create)
        {
            Directory.CreateDirectory(Shard);
            _ = FileSystem.ResolveDirectory(Path.GetRelativePath(ProjectRoot, Shard), true);
        }

        var Paths = new CachePaths(
            Path.Combine(Shard, Key + ".wav"),
            Path.Combine(Shard, Key + ".json"),
            Path.Combine(Shard, Key + ".lock"));
        foreach (var ExistingPath in new[] { Paths.AudioPath, Paths.MetadataPath, Paths.LockPath }.Where(File.Exists))
        {
            FileSystem.RevalidateExistingFile(ExistingPath);
        }

        return Paths;
    }

    private static string GetCacheDirectory(string ProjectRoot, bool Create)
    {
        var FileSystem = new WorkspaceFileSystem(ProjectRoot);
        var DirectoryPath = FileSystem.ResolveDirectory(Path.Combine(".musicmcp", "Cache", "Instrument"));
        if (Create)
        {
            Directory.CreateDirectory(DirectoryPath);
            _ = FileSystem.ResolveDirectory(Path.Combine(".musicmcp", "Cache", "Instrument"), true);
        }

        return DirectoryPath;
    }

    private static IReadOnlyList<InstrumentCacheEntryInspection> EnumerateEntries(string ProjectRoot, string CacheDirectory)
    {
        var Entries = new List<InstrumentCacheEntryInspection>();
        var FileSystem = new WorkspaceFileSystem(ProjectRoot);
        foreach (var Shard in Directory.EnumerateDirectories(CacheDirectory))
        {
            var ShardName = Path.GetFileName(Shard);
            if (ShardName.Length != 2 || ShardName.Any(Character => !Uri.IsHexDigit(Character)))
            {
                continue;
            }

            _ = FileSystem.ResolveDirectory(Path.GetRelativePath(ProjectRoot, Shard), true);
            var Keys = Directory.EnumerateFiles(Shard, "*.*", SearchOption.TopDirectoryOnly)
                .Where(Item => Path.GetExtension(Item) is ".json" or ".wav")
                .Select(Item => Path.GetFileNameWithoutExtension(Item)!)
                .Where(Item => Item.Length == 64 && Item.All(Uri.IsHexDigit))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(Item => Item, StringComparer.Ordinal);
            foreach (var Key in Keys)
            {
                var MetadataPath = Path.Combine(Shard, Key + ".json");
                var AudioPath = Path.Combine(Shard, Key + ".wav");
                if (!File.Exists(MetadataPath))
                {
                    FileSystem.RevalidateExistingFile(AudioPath);
                    Entries.Add(new InstrumentCacheEntryInspection(
                        Key,
                        "Unknown",
                        "Unknown",
                        0,
                        new FileInfo(AudioPath).Length,
                        File.GetCreationTimeUtc(AudioPath),
                        string.Empty,
                        "Orphan"));
                    continue;
                }

                try
                {
                    FileSystem.RevalidateExistingFile(MetadataPath);
                    if (File.Exists(AudioPath))
                    {
                        FileSystem.RevalidateExistingFile(AudioPath);
                    }

                    var Metadata = JsonSerializer.Deserialize<CacheMetadata>(File.ReadAllText(MetadataPath));
                    if (Metadata is null || Metadata.Key != Key)
                    {
                        throw new InvalidDataException();
                    }

                    var Size = new FileInfo(MetadataPath).Length + (File.Exists(AudioPath) ? new FileInfo(AudioPath).Length : 0);
                    Entries.Add(new InstrumentCacheEntryInspection(Key, Metadata.Backend, Metadata.TrackId, Metadata.LengthFrames, Size, Metadata.CreatedAtUtc, Metadata.AudioSha256, File.Exists(AudioPath) ? "Ready" : "Corrupt"));
                }
                catch (Exception Exception) when (Exception is IOException or JsonException or InvalidDataException)
                {
                    var Size = new FileInfo(MetadataPath).Length + (File.Exists(AudioPath) ? new FileInfo(AudioPath).Length : 0);
                    Entries.Add(new InstrumentCacheEntryInspection(Key, "Unknown", "Unknown", 0, Size, File.GetCreationTimeUtc(MetadataPath), string.Empty, "Corrupt"));
                }
            }
        }

        return Entries;
    }

    private static async Task<FileStream> AcquireLockAsync(string Path, CancellationToken CancellationToken)
    {
        while (true)
        {
            CancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(Path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.Asynchronous);
            }
            catch (IOException)
            {
                await Task.Delay(50, CancellationToken);
            }
        }
    }

    private static void DeleteIfExists(string Path)
    {
        if (File.Exists(Path))
        {
            File.Delete(Path);
        }
    }

    private sealed record CachePaths(string AudioPath, string MetadataPath, string LockPath);

    private sealed record CacheMetadata(
        int FormatVersion,
        string Key,
        string Backend,
        string RendererVersion,
        string Determinism,
        string RendererImplementationSha256,
        string TrackId,
        int SampleRate,
        long LengthFrames,
        string AudioSha256,
        IReadOnlyList<RendererAssetUse> Assets,
        InstrumentRenderProvenance Provenance,
        DateTimeOffset CreatedAtUtc);
}
