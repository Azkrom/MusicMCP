using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MusicMcp.IO;

namespace MusicMcp.PluginWorker;

public static class Program
{
    private const long MaximumPluginBytes = 512L * 1024 * 1024;

    public static async Task<int> Main()
    {
        try
        {
            var Line = await Console.In.ReadLineAsync() ?? throw new InvalidDataException("Missing worker request.");
            if (Encoding.UTF8.GetByteCount(Line) > 16 * 1024) throw new InvalidDataException("Worker request exceeds 16 KiB.");
            var Request = JsonSerializer.Deserialize<WorkerRequest>(Line) ?? throw new InvalidDataException("Invalid worker request.");
            var Result = Inspect(Request);
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(Result));
            return 0;
        }
        catch (Exception Exception)
        {
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new WorkerResponse(false, null, null, 0, null, null, false, Exception.Message)));
            return 1;
        }
    }

    private static WorkerResponse Inspect(WorkerRequest Request)
    {
        if (Request.Command != "Inspect" || Request.Format is not ("Clap" or "Vst3")) throw new InvalidDataException("Command must be Inspect and format must be Clap or Vst3.");
        var FullPath = Path.GetFullPath(Request.Path);
        var Info = new FileInfo(FullPath);
        if (!Info.Exists || Info.Length is < 4 or > MaximumPluginBytes) throw new InvalidDataException("Plugin binary is missing, empty, or exceeds 512 MiB.");
        var RequiredExtension = Request.Format == "Clap" ? ".clap" : ".vst3";
        if (!Info.Extension.Equals(RequiredExtension, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException($"{Request.Format} binary must use {RequiredExtension}.");
        var Header = new byte[4];
        using (var Stream = new FileStream(FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan)) Stream.ReadExactly(Header);
        var BinaryFormat = Header[0] == (byte)'M' && Header[1] == (byte)'Z' ? "PE" :
            Header.SequenceEqual(new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F' }) ? "ELF" :
            Header.SequenceEqual(new byte[] { 0xcf, 0xfa, 0xed, 0xfe }) || Header.SequenceEqual(new byte[] { 0xfe, 0xed, 0xfa, 0xcf }) ? "MachO" : "Unknown";
        var Symbol = Request.Format == "Clap" ? "clap_entry" : "GetPluginFactory";
        var HasMarker = ContainsAscii(FullPath, Symbol);
        var Version = FileVersionInfo.GetVersionInfo(FullPath);
        return new WorkerResponse(true, FileHash.GetSha256(FullPath), BinaryFormat, Info.Length, Version.ProductName, Version.FileVersion, HasMarker, null);
    }

    private static bool ContainsAscii(string Path, string Value)
    {
        var Needle = Encoding.ASCII.GetBytes(Value); var Match = 0;
        using var Stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        var Buffer = new byte[64 * 1024]; int Read;
        while ((Read = Stream.Read(Buffer)) > 0)
        {
            for (var Index = 0; Index < Read; Index++)
            {
                Match = Buffer[Index] == Needle[Match] ? Match + 1 : Buffer[Index] == Needle[0] ? 1 : 0;
                if (Match == Needle.Length) return true;
            }
        }
        return false;
    }

    private sealed record WorkerRequest(string Command, string Format, string Path);
    private sealed record WorkerResponse(bool Success, string? Sha256, string? BinaryFormat, long ByteSize, string? ProductName, string? FileVersion, bool EntryPointMarkerFound, string? Error);
}
