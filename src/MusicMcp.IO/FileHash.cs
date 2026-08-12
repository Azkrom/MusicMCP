using System.Security.Cryptography;

namespace MusicMcp.IO;

public static class FileHash
{
    public static string GetSha256(string Path)
    {
        using var Stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
        return Convert.ToHexStringLower(SHA256.HashData(Stream));
    }
}
