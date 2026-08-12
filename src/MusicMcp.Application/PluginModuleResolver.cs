using MusicMcp.IO;
using MusicMcp.PluginProtocol;
using System.Runtime.InteropServices;

namespace MusicMcp.Application;

public sealed record ResolvedPluginModule(
    string PluginRootId,
    string RequestedModulePath,
    string BinaryPath,
    string ResolvedPath,
    string PackagePath);

public sealed class PluginModuleResolver
{
    private readonly IReadOnlyDictionary<string, ApprovedRoot> Roots;

    public PluginModuleResolver(RenderServerOptions Options)
    {
        var RootOptions = Options.PluginRoots ?? [];
        if (RootOptions.Count > 32) throw new ArgumentException("At most 32 plugin roots may be configured.", nameof(Options));
        var RootsById = new Dictionary<string, ApprovedRoot>(StringComparer.Ordinal);
        foreach (var RootOption in RootOptions)
        {
            ValidateRootId(RootOption.Id);
            if (!Directory.Exists(RootOption.Path)) throw new DirectoryNotFoundException($"Approved plugin root '{RootOption.Id}' does not exist.");
            if (!RootsById.TryAdd(RootOption.Id, new ApprovedRoot(RootOption.Id, new WorkspaceFileSystem(RootOption.Path))))
            {
                throw new ArgumentException($"Approved plugin root id '{RootOption.Id}' is duplicated.", nameof(Options));
            }
        }

        Roots = RootsById;
    }

    public IReadOnlyList<string> GetRootIds() => Roots.Keys.Order(StringComparer.Ordinal).ToArray();

    public ResolvedPluginModule Resolve(string PluginRootId, string ModulePath, PluginFormat Format)
    {
        if (!Roots.TryGetValue(PluginRootId, out var Root)) throw new UnauthorizedAccessException($"Plugin root '{PluginRootId}' is not approved by server configuration.");
        return Format switch
        {
            PluginFormat.Clap => ResolveClap(Root, ModulePath),
            PluginFormat.Vst3 => ResolveVst3(Root, ModulePath),
            _ => throw new ArgumentOutOfRangeException(nameof(Format)),
        };
    }

    public void Revalidate(ResolvedPluginModule Module)
    {
        if (!Roots.TryGetValue(Module.PluginRootId, out var Root)) throw new UnauthorizedAccessException("The approved plugin root is no longer configured.");
        Root.FileSystem.RevalidateExistingFile(Module.ResolvedPath);
    }

    private static ResolvedPluginModule ResolveClap(ApprovedRoot Root, string ModulePath)
    {
        if (!Path.GetExtension(ModulePath).Equals(".clap", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("CLAP modules must use the .clap extension.");
        var FullPath = Root.FileSystem.ResolveExistingFile(ModulePath);
        return new ResolvedPluginModule(Root.Id, Normalize(ModulePath), Normalize(ModulePath), FullPath, FullPath);
    }

    private static ResolvedPluginModule ResolveVst3(ApprovedRoot Root, string ModulePath)
    {
        if (!Path.GetExtension(ModulePath).Equals(".vst3", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("VST3 modules or bundles must use the .vst3 extension.");
        var CandidateFile = Root.FileSystem.ResolveNewFile(ModulePath);
        if (File.Exists(CandidateFile))
        {
            var FullPath = Root.FileSystem.ResolveExistingFile(ModulePath);
            return new ResolvedPluginModule(Root.Id, Normalize(ModulePath), Normalize(ModulePath), FullPath, FullPath);
        }

        var Bundle = Root.FileSystem.ResolveDirectory(ModulePath, true);
        var ArchitectureFolder = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => OperatingSystem.IsWindows() ? "x86_64-win" : OperatingSystem.IsLinux() ? "x86_64-linux" : "MacOS",
            Architecture.Arm64 => OperatingSystem.IsWindows() ? "arm64-win" : OperatingSystem.IsLinux() ? "aarch64-linux" : "MacOS",
            var ArchitectureValue => throw new PlatformNotSupportedException($"VST3 architecture {ArchitectureValue} is unsupported."),
        };
        var ContentsPath = Path.Combine(ModulePath, "Contents", ArchitectureFolder);
        _ = Root.FileSystem.ResolveDirectory(ContentsPath, true);
        var Binaries = Directory.EnumerateFiles(Path.Combine(Bundle, "Contents", ArchitectureFolder), "*.vst3", SearchOption.TopDirectoryOnly).Take(2).ToArray();
        if (Binaries.Length != 1) throw new InvalidDataException("A VST3 bundle must contain exactly one architecture-matched module binary.");
        var RelativeBinary = Root.FileSystem.GetRelativePath(Binaries[0]);
        var Resolved = Root.FileSystem.ResolveExistingFile(RelativeBinary);
        return new ResolvedPluginModule(Root.Id, Normalize(ModulePath), RelativeBinary, Resolved, Bundle);
    }

    private static void ValidateRootId(string Id)
    {
        if (string.IsNullOrWhiteSpace(Id) || Id.Length > 64 || Id.Any(Character => !char.IsAsciiLetterOrDigit(Character) && Character is not ('.' or '_' or '-')))
        {
            throw new ArgumentException("Plugin root ids must contain 1..64 ASCII letters, digits, dots, underscores, or hyphens.", nameof(Id));
        }
    }

    private static string Normalize(string Value) => Value.Replace('\\', '/');

    private sealed record ApprovedRoot(string Id, WorkspaceFileSystem FileSystem);
}
