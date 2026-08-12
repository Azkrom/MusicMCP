using System.Text.Json;
using MusicMcp.PluginProtocol;

namespace MusicMcp.Application;

public sealed class PluginDependencyStore(ProjectWorkspace Workspace)
{
    public const string LockFileName = "PluginDependencies.lock.json";
    public const string LocationFileName = ".musicmcp/PluginLocations.local.json";
    private static readonly JsonSerializerOptions Json = PluginProtocolJson.CreateOptions(true);

    public PluginDependencyEntry? FindApproval(PluginDescriptorSnapshot Descriptor, PluginModuleSnapshot Module)
    {
        var Lock = ReadLock();
        return Lock.Plugins.SingleOrDefault(Item =>
            Item.Identity.Format == Descriptor.Identity.Format &&
            string.Equals(Item.Identity.PluginId, Descriptor.Identity.PluginId, StringComparison.Ordinal) &&
            string.Equals(Item.Identity.ClassId, Descriptor.Identity.ClassId, StringComparison.Ordinal) &&
            string.Equals(Item.Module.ModuleSha256, Module.ModuleSha256, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Item.Module.DescriptorSha256, Descriptor.DescriptorSha256, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Item.Module.PackageSha256, Module.PackageSha256, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Item.Module.PackageManifestFormat, Module.PackageManifestFormat, StringComparison.Ordinal) &&
            Item.Module.Platform == Module.Platform &&
            Item.Module.Architecture == Module.Architecture);
    }

    public PluginDependencyEntry? FindApproval(PluginIdentity Identity, PluginModuleIdentity Module)
    {
        var Lock = ReadLock();
        return Lock.Plugins.SingleOrDefault(Item =>
            Item.Identity == Identity &&
            string.Equals(Item.Module.ModuleSha256, Module.ModuleSha256, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Item.Module.PackageSha256, Module.PackageSha256, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Item.Module.PackageManifestFormat, Module.PackageManifestFormat, StringComparison.Ordinal) &&
            string.Equals(Item.Module.DescriptorSha256, Module.DescriptorSha256, StringComparison.OrdinalIgnoreCase) &&
            Item.Module.Platform == Module.Platform && Item.Module.Architecture == Module.Architecture);
    }

    public PluginLocationEntry? FindLocation(string PackageSha256, string ModuleSha256)
    {
        var FullPath = Workspace.ResolveFile(LocationFileName, false);
        if (!File.Exists(FullPath)) return null;
        Workspace.RevalidateExistingFile(FullPath);
        if (new FileInfo(FullPath).Length > 1024 * 1024) throw new InvalidDataException("Local plugin location map exceeds 1 MiB.");
        var Existing = JsonSerializer.Deserialize<PluginLocationMap>(File.ReadAllText(FullPath), Json) ?? throw new InvalidDataException("Local plugin location map is invalid.");
        if (Existing.ProtocolVersion != PluginProtocolVersion.Current) throw new InvalidDataException("Local plugin location map protocol is unsupported.");
        return Existing.Modules.SingleOrDefault(Item =>
            string.Equals(Item.PackageSha256, PackageSha256, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Item.ModuleSha256, ModuleSha256, StringComparison.OrdinalIgnoreCase));
    }

    public PluginDependencyLock ReadLock()
    {
        var FullPath = Workspace.ResolveFile(LockFileName, false);
        if (!File.Exists(FullPath)) return new PluginDependencyLock(PluginProtocolVersion.Current, []);
        Workspace.RevalidateExistingFile(FullPath);
        if (new FileInfo(FullPath).Length > 1024 * 1024) throw new InvalidDataException("Plugin dependency lock exceeds 1 MiB.");
        var Result = JsonSerializer.Deserialize<PluginDependencyLock>(File.ReadAllText(FullPath), Json) ?? throw new InvalidDataException("Plugin dependency lock is invalid.");
        if (Result.ProtocolVersion != PluginProtocolVersion.Current) throw new InvalidDataException($"Plugin dependency protocol {Result.ProtocolVersion} is unsupported.");
        if (Result.Plugins.Count > 4096) throw new InvalidDataException("Plugin dependency lock exceeds 4096 entries.");
        return Result;
    }

    public void RememberLocation(PluginModuleSnapshot Module, ResolvedPluginModule Resolved)
    {
        var FullPath = Workspace.ResolveFile(LocationFileName, false);
        var DirectoryPath = Path.GetDirectoryName(FullPath) ?? throw new InvalidOperationException("Plugin location directory could not be resolved.");
        Directory.CreateDirectory(DirectoryPath);
        PluginLocationMap Existing;
        if (File.Exists(FullPath))
        {
            Workspace.RevalidateExistingFile(FullPath);
            Existing = JsonSerializer.Deserialize<PluginLocationMap>(File.ReadAllText(FullPath), Json) ?? throw new InvalidDataException("Local plugin location map is invalid.");
            if (Existing.ProtocolVersion != PluginProtocolVersion.Current) throw new InvalidDataException("Local plugin location map protocol is unsupported.");
        }
        else
        {
            Existing = new PluginLocationMap(PluginProtocolVersion.Current, []);
        }

        var Updated = Existing.Modules
            .Where(Item => !string.Equals(Item.ModuleSha256, Module.ModuleSha256, StringComparison.OrdinalIgnoreCase))
            .Append(new PluginLocationEntry(Module.ModuleSha256, Resolved.PluginRootId, Resolved.RequestedModulePath, Resolved.ResolvedPath, DateTimeOffset.UtcNow, Module.PackageSha256))
            .OrderBy(Item => Item.ModuleSha256, StringComparer.Ordinal)
            .ToArray();
        var TemporaryPath = FullPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(TemporaryPath, JsonSerializer.Serialize(new PluginLocationMap(PluginProtocolVersion.Current, Updated), Json) + Environment.NewLine);
            Workspace.RevalidateNewFile(TemporaryPath);
            File.Move(TemporaryPath, FullPath, true);
        }
        finally
        {
            if (File.Exists(TemporaryPath)) File.Delete(TemporaryPath);
        }
    }
}
