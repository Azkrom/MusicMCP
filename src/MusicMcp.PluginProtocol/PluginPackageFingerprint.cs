using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace MusicMcp.PluginProtocol;

public sealed record PluginPackageFingerprintResult(string Sha256, int FileCount, long ByteSize);

public static class PluginPackageFingerprint
{
    private const int MaximumFiles = 100_000;
    private const int MaximumDirectories = 100_000;

    public static PluginPackageFingerprintResult Compute(string PackagePath)
    {
        var FullPath = Path.GetFullPath(PackagePath);
        if (!File.Exists(FullPath) && !Directory.Exists(FullPath)) throw new FileNotFoundException("Plugin package does not exist.", FullPath);
        RejectReparsePoint(FullPath);
        var Root = Directory.Exists(FullPath) ? FullPath : Path.GetDirectoryName(FullPath)!;
        var Files = Directory.Exists(FullPath) ? EnumeratePackageFiles(FullPath) : [FullPath];
        if (Files.Length is 0 or > MaximumFiles) throw new InvalidDataException($"Plugin package must contain 1..{MaximumFiles} files.");

        var Entries = new List<(string RelativePath, string FullPath)>(Files.Length);
        foreach (var FilePath in Files)
        {
            RejectAncestors(Root, FilePath);
            var Relative = Directory.Exists(FullPath) ? Path.GetRelativePath(FullPath, FilePath) : Path.GetFileName(FilePath);
            Relative = Relative.Replace('\\', '/');
            if (Relative.Length > 4096) throw new InvalidDataException("Plugin package contains an overlong relative path.");
            Entries.Add((Relative, FilePath));
        }
        Entries.Sort((Left, Right) => StringComparer.Ordinal.Compare(Left.RelativePath, Right.RelativePath));

        using var Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Hash.AppendData(Encoding.UTF8.GetBytes($"MusicMcp.PluginPackage\0{PluginProtocolVersion.PackageManifestFormat}\0"));
        long TotalBytes = 0;
        Span<byte> Number = stackalloc byte[8];
        foreach (var Entry in Entries)
        {
            var PathBytes = Encoding.UTF8.GetBytes(Entry.RelativePath);
            BinaryPrimitives.WriteInt64LittleEndian(Number, PathBytes.Length);
            Hash.AppendData(Number);
            Hash.AppendData(PathBytes);
            var Info = new FileInfo(Entry.FullPath);
            TotalBytes = checked(TotalBytes + Info.Length);
            BinaryPrimitives.WriteInt64LittleEndian(Number, Info.Length);
            Hash.AppendData(Number);
            using var Stream = new FileStream(Entry.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
            var FileHash = SHA256.HashData(Stream);
            Hash.AppendData(FileHash);
        }
        return new PluginPackageFingerprintResult(Convert.ToHexStringLower(Hash.GetHashAndReset()), Entries.Count, TotalBytes);
    }

    private static string[] EnumeratePackageFiles(string Root)
    {
        var Files = new List<string>();
        var Pending = new Stack<string>();
        Pending.Push(Root);
        var DirectoryCount = 0;
        while (Pending.Count > 0)
        {
            var DirectoryPath = Pending.Pop();
            if (++DirectoryCount > MaximumDirectories) throw new InvalidDataException($"Plugin package exceeds {MaximumDirectories} directories.");
            RejectReparsePoint(DirectoryPath);
            foreach (var FilePath in Directory.EnumerateFiles(DirectoryPath, "*", SearchOption.TopDirectoryOnly))
            {
                RejectReparsePoint(FilePath);
                Files.Add(Path.GetFullPath(FilePath));
                if (Files.Count > MaximumFiles) throw new InvalidDataException($"Plugin package exceeds {MaximumFiles} files.");
            }
            foreach (var Child in Directory.EnumerateDirectories(DirectoryPath, "*", SearchOption.TopDirectoryOnly))
            {
                RejectReparsePoint(Child);
                Pending.Push(Path.GetFullPath(Child));
            }
        }
        return Files.ToArray();
    }

    private static void RejectAncestors(string Root, string FilePath)
    {
        var Current = new FileInfo(FilePath);
        RejectReparsePoint(Current.FullName);
        var DirectoryValue = Current.Directory;
        while (DirectoryValue is not null && DirectoryValue.FullName.StartsWith(Root, StringComparison.OrdinalIgnoreCase))
        {
            RejectReparsePoint(DirectoryValue.FullName);
            if (string.Equals(DirectoryValue.FullName, Root, StringComparison.OrdinalIgnoreCase)) break;
            DirectoryValue = DirectoryValue.Parent;
        }
    }

    private static void RejectReparsePoint(string PathValue)
    {
        if ((File.GetAttributes(PathValue) & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException("Plugin packages cannot contain symbolic links, junctions, or reparse points.");
    }
}
