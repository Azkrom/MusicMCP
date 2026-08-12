using MusicMcp.Audio;
using MusicMcp.Domain;
using MusicMcp.IO;
using MusicMcp.ProjectModel;

namespace MusicMcp.Application;

public sealed record AssetCatalogItem(
    string Id,
    string Kind,
    string RelativePath,
    bool Exists,
    long? ByteSize,
    string? Sha256,
    bool? HashMatches,
    int? SampleRate,
    int? Channels,
    double? DurationSeconds,
    string? License,
    string? Source);

public sealed record AssetCatalog(string ProjectId, string Revision, IReadOnlyList<AssetCatalogItem> Assets);

public sealed class AssetCatalogService(ProjectLoader ProjectLoader)
{
    public AssetCatalog GetCatalog(string ProjectPath)
    {
        var FullProjectPath = Path.GetFullPath(ProjectPath);
        var Root = Path.GetDirectoryName(FullProjectPath) ?? throw new InvalidOperationException("Project path has no directory.");
        var FileSystem = new WorkspaceFileSystem(Root);
        var Project = ProjectLoader.Load(FullProjectPath);
        var Items = Project.Assets.Select(Item => GetItem(Item, FileSystem)).OrderBy(Item => Item.Id, StringComparer.Ordinal).ToArray();
        return new AssetCatalog(Project.ProjectId, ProjectLoader.GetCompositionHash(Project), Items);
    }

    private static AssetCatalogItem GetItem(ProjectAsset Asset, WorkspaceFileSystem FileSystem)
    {
        string FullPath;
        try
        {
            FullPath = FileSystem.ResolveExistingFile(Asset.Path);
        }
        catch (IOException)
        {
            return new AssetCatalogItem(Asset.Id, Asset.Kind, Asset.Path, false, null, null, null, Asset.SampleRate, Asset.Channels, null, Asset.License, Asset.Source);
        }
        catch (ArgumentException)
        {
            return new AssetCatalogItem(Asset.Id, Asset.Kind, Asset.Path, false, null, null, null, Asset.SampleRate, Asset.Channels, null, Asset.License, Asset.Source);
        }
        catch (UnauthorizedAccessException)
        {
            return new AssetCatalogItem(Asset.Id, Asset.Kind, Asset.Path, false, null, null, null, Asset.SampleRate, Asset.Channels, null, Asset.License, Asset.Source);
        }

        var Hash = FileHash.GetSha256(FullPath);
        int? SampleRate = Asset.SampleRate;
        int? Channels = Asset.Channels;
        double? Duration = null;
        if (Asset.Kind == "Audio" && Path.GetExtension(FullPath).Equals(".wav", StringComparison.OrdinalIgnoreCase))
        {
            FileSystem.RevalidateExistingFile(FullPath);
            using var Audio = new WavBlockSource(FullPath);
            SampleRate = Audio.SampleRate;
            Channels = Audio.Channels;
            Duration = Audio.Length / (double)Audio.SampleRate;
        }

        return new AssetCatalogItem(
            Asset.Id,
            Asset.Kind,
            Asset.Path,
            true,
            new FileInfo(FullPath).Length,
            Hash,
            string.IsNullOrWhiteSpace(Asset.Sha256) ? null : string.Equals(Hash, Asset.Sha256, StringComparison.OrdinalIgnoreCase),
            SampleRate,
            Channels,
            Duration,
            Asset.License,
            Asset.Source);
    }
}
