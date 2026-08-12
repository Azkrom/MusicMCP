using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MusicMcp.IO;
using MusicMcp.PluginProtocol;

namespace MusicMcp.PluginWorker;

public static class Program
{
    private const long MaximumPluginBytes = 512L * 1024 * 1024;
    private static readonly JsonSerializerOptions ProtocolJson = PluginProtocolJson.CreateOptions();

    public static async Task<int> Main()
    {
        string? RequestId = null;
        string Operation = "Unknown";
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            var Line = await Console.In.ReadLineAsync() ?? throw new InvalidDataException("Missing worker request.");
            if (Encoding.UTF8.GetByteCount(Line) > 16 * 1024) throw new InvalidDataException("Worker request exceeds 16 KiB.");
            using var Document = JsonDocument.Parse(Line, new JsonDocumentOptions { MaxDepth = 16 });
            if (Document.RootElement.TryGetProperty("Command", out _))
            {
                var LegacyRequest = JsonSerializer.Deserialize<LegacyWorkerRequest>(Line) ?? throw new InvalidDataException("Invalid legacy worker request.");
                await Console.Out.WriteLineAsync(JsonSerializer.Serialize(InspectStatic(LegacyRequest)));
                return 0;
            }

            Operation = Document.RootElement.GetProperty("Operation").GetString() ?? throw new InvalidDataException("Worker operation is missing.");
            RequestId = Document.RootElement.GetProperty("RequestId").GetString() ?? throw new InvalidDataException("Worker request ID is missing.");
            object Response;
            switch (Operation)
            {
                case "ScanModule":
                    Response = ScanModule(JsonSerializer.Deserialize<PluginWorkerRequest>(Line, ProtocolJson) ?? throw new InvalidDataException("Invalid scan request."));
                    break;
                case "DescribePlugin":
                {
                    var Request = JsonSerializer.Deserialize<PluginDescribePluginRequest>(Line, ProtocolJson) ?? throw new InvalidDataException("Invalid describe request.");
                    _ = ValidateModuleFile(Request.ModulePath, Request.Identity.Format == PluginFormat.Clap ? ".clap" : ".vst3");
                    Response = Request.Identity.Format == PluginFormat.Clap ? ClapPluginHost.Describe(Request) : Vst3NativeHost.Describe(Request);
                    break;
                }
                case "RenderInstrument":
                {
                    var Request = JsonSerializer.Deserialize<PluginRenderInstrumentRequest>(Line, ProtocolJson) ?? throw new InvalidDataException("Invalid render request.");
                    _ = ValidateModuleFile(Request.ModulePath, Request.Identity.Format == PluginFormat.Clap ? ".clap" : ".vst3");
                    Response = Request.Identity.Format == PluginFormat.Clap ? ClapPluginHost.Render(Request) : Vst3NativeHost.Render(Request);
                    break;
                }
                case "RenderEffect":
                {
                    var Request = JsonSerializer.Deserialize<PluginRenderEffectRequest>(Line, ProtocolJson) ?? throw new InvalidDataException("Invalid effect render request.");
                    _ = ValidateModuleFile(Request.ModulePath, Request.Identity.Format == PluginFormat.Clap ? ".clap" : ".vst3");
                    Response = Request.Identity.Format == PluginFormat.Clap ? ClapPluginHost.RenderEffect(Request) : Vst3NativeHost.RenderEffect(Request);
                    break;
                }
                default:
                    throw new InvalidDataException("Worker operation is unsupported.");
            }

            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(Response, ProtocolJson));
            return 0;
        }
        catch (Exception Exception)
        {
            var FailureKind = Operation is "RenderInstrument" or "RenderEffect" && Exception is InvalidDataException ? PluginFailureKind.ProcessingFailed : Classify(Exception);
            var Failure = new PluginFailure(FailureKind, "Worker", BoundMessage(Exception.Message), false);
            object Response = Operation switch
            {
                "DescribePlugin" => new PluginDescribePluginResponse(PluginProtocolVersion.Current, RequestId ?? string.Empty, false, [], [], [], false, null, null, null, false, Failure),
                "RenderInstrument" => new PluginRenderInstrumentResponse(PluginProtocolVersion.Current, RequestId ?? string.Empty, false, null, 0, 0, null, Failure),
                "RenderEffect" => new PluginRenderEffectResponse(PluginProtocolVersion.Current, RequestId ?? string.Empty, false, null, 0, 0, null, Failure),
                _ => new PluginWorkerResponse(PluginProtocolVersion.Current, RequestId ?? string.Empty, Operation, false, Failure: Failure),
            };
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(Response, ProtocolJson));
            return 1;
        }
    }

    private static PluginWorkerResponse ScanModule(PluginWorkerRequest Request)
    {
        if (Request.ProtocolVersion != PluginProtocolVersion.Current) throw new InvalidDataException($"Plugin protocol {Request.ProtocolVersion} is unsupported.");
        if (Request.Operation != "ScanModule") throw new InvalidDataException("Operation must be ScanModule.");
        if (string.IsNullOrWhiteSpace(Request.RequestId) || Request.RequestId.Length > 128) throw new InvalidDataException("RequestId is missing or too long.");
        if (Request.ExpectedSha256.Length != 64) throw new InvalidDataException("ExpectedSha256 must be a lowercase or uppercase SHA-256 hex string.");

        var RequiredExtension = Request.Format == PluginFormat.Clap ? ".clap" : ".vst3";
        var FullPath = ValidateModuleFile(Request.ModulePath, RequiredExtension);
        var Inspection = InspectBinary(FullPath, true);
        if (!string.Equals(Inspection.Sha256, Request.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new PluginModuleChangedException("The module changed between resolution and worker loading.");
        }

        if (Inspection.Architecture != GetCurrentArchitecture())
        {
            throw new BadImageFormatException($"Module architecture {Inspection.Architecture} does not match worker architecture {GetCurrentArchitecture()}.");
        }

        var Package = PluginPackageFingerprint.Compute(Request.PackagePath ?? Request.ModulePath);
        if (!string.IsNullOrWhiteSpace(Request.ExpectedPackageSha256) && !string.Equals(Package.Sha256, Request.ExpectedPackageSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new PluginModuleChangedException("The plugin package changed between resolution and worker loading.");
        }

        var Descriptors = Request.Format switch
        {
            PluginFormat.Clap => ClapScanner.Scan(FullPath),
            PluginFormat.Vst3 => Vst3NativeHost.Scan(Request.PackagePath ?? Request.ModulePath),
            _ => throw new NotSupportedException("Plugin format is unsupported."),
        };
        if (Descriptors.Count == 0) throw new InvalidDataException("The plugin factory reported no descriptors.");
        var Module = new PluginModuleSnapshot(
            Inspection.Sha256,
            Inspection.ByteSize,
            Inspection.BinaryFormat,
            GetCurrentPlatform(),
            Inspection.Architecture,
            Descriptors,
            Package.Sha256);
        return new PluginWorkerResponse(PluginProtocolVersion.Current, Request.RequestId, Request.Operation, true, Module);
    }

    private static LegacyWorkerResponse InspectStatic(LegacyWorkerRequest Request)
    {
        if (Request.Command != "Inspect" || Request.Format is not ("Clap" or "Vst3")) throw new InvalidDataException("Command must be Inspect and format must be Clap or Vst3.");
        var Extension = Request.Format == "Clap" ? ".clap" : ".vst3";
        var FullPath = ValidateModuleFile(Request.Path, Extension);
        var Inspection = InspectBinary(FullPath, false);
        var Symbol = Request.Format == "Clap" ? "clap_entry" : "GetPluginFactory";
        var Version = FileVersionInfo.GetVersionInfo(FullPath);
        return new LegacyWorkerResponse(true, Inspection.Sha256, Inspection.BinaryFormat, Inspection.ByteSize, Version.ProductName, Version.FileVersion, ContainsAscii(FullPath, Symbol), null);
    }

    private static string ValidateModuleFile(string PathValue, string RequiredExtension)
    {
        if (string.IsNullOrWhiteSpace(PathValue) || !Path.IsPathFullyQualified(PathValue)) throw new InvalidDataException("ModulePath must be a fully-qualified path supplied by the host.");
        var FullPath = Path.GetFullPath(PathValue);
        var Info = new FileInfo(FullPath);
        if (!Info.Exists || Info.Length is < 64 or > MaximumPluginBytes) throw new InvalidDataException("Plugin binary is missing, too small, or exceeds 512 MiB.");
        if ((Info.Attributes & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException("Plugin binaries cannot be symbolic links or reparse points.");
        if (!Info.Extension.Equals(RequiredExtension, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException($"Plugin binary must use {RequiredExtension}.");
        return FullPath;
    }

    private static BinaryInspection InspectBinary(string FullPath, bool RequireNativeArchitecture)
    {
        var Info = new FileInfo(FullPath);
        Span<byte> Header = stackalloc byte[64];
        using (var Stream = new FileStream(FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan))
        {
            Stream.ReadExactly(Header);
        }

        var BinaryFormat = Header[0] == (byte)'M' && Header[1] == (byte)'Z' ? "PE" :
            Header[..4].SequenceEqual(new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F' }) ? "ELF" :
            Header[..4].SequenceEqual(new byte[] { 0xcf, 0xfa, 0xed, 0xfe }) || Header[..4].SequenceEqual(new byte[] { 0xfe, 0xed, 0xfa, 0xcf }) ? "MachO" : "Unknown";
        var Architecture = RequireNativeArchitecture ? BinaryFormat switch
        {
            "PE" => ReadPeArchitecture(FullPath),
            "ELF" => ReadElfArchitecture(Header),
            "MachO" => ReadMachOArchitecture(Header),
            _ => throw new BadImageFormatException("Plugin module format is not PE, ELF, or Mach-O."),
        } : GetCurrentArchitecture();
        return new BinaryInspection(FileHash.GetSha256(FullPath), BinaryFormat, Info.Length, Architecture);
    }

    private static PluginArchitecture ReadPeArchitecture(string FullPath)
    {
        Span<byte> Header = stackalloc byte[6];
        Span<byte> OffsetBytes = stackalloc byte[4];
        using var Stream = new FileStream(FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.RandomAccess);
        Stream.Position = 0x3c;
        Stream.ReadExactly(OffsetBytes);
        var Offset = BitConverter.ToUInt32(OffsetBytes);
        if (Offset > Stream.Length - Header.Length) throw new BadImageFormatException("PE header offset is invalid.");
        Stream.Position = Offset;
        Stream.ReadExactly(Header);
        if (!Header[..4].SequenceEqual("PE\0\0"u8)) throw new BadImageFormatException("PE signature is invalid.");
        return BitConverter.ToUInt16(Header[4..]) switch
        {
            0x8664 => PluginArchitecture.X64,
            0xaa64 => PluginArchitecture.Arm64,
            var Machine => throw new BadImageFormatException($"PE machine 0x{Machine:x4} is unsupported."),
        };
    }

    private static PluginArchitecture ReadElfArchitecture(ReadOnlySpan<byte> Header)
    {
        if (Header[4] != 2) throw new BadImageFormatException("Only 64-bit ELF modules are supported.");
        var Machine = Header[5] switch
        {
            1 => System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(Header[18..]),
            2 => System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(Header[18..]),
            _ => throw new BadImageFormatException("ELF byte order is invalid."),
        };
        return Machine switch
        {
            62 => PluginArchitecture.X64,
            183 => PluginArchitecture.Arm64,
            _ => throw new BadImageFormatException($"ELF machine {Machine} is unsupported."),
        };
    }

    private static PluginArchitecture ReadMachOArchitecture(ReadOnlySpan<byte> Header)
    {
        var LittleEndian = Header[..4].SequenceEqual(new byte[] { 0xcf, 0xfa, 0xed, 0xfe });
        var CpuType = LittleEndian
            ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(Header[4..])
            : System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(Header[4..]);
        return CpuType switch
        {
            0x01000007 => PluginArchitecture.X64,
            0x0100000c => PluginArchitecture.Arm64,
            _ => throw new BadImageFormatException($"Mach-O CPU type 0x{CpuType:x8} is unsupported."),
        };
    }

    private static bool ContainsAscii(string FullPath, string Value)
    {
        var Needle = Encoding.ASCII.GetBytes(Value);
        var Match = 0;
        using var Stream = new FileStream(FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        var Buffer = new byte[64 * 1024];
        int Read;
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

    private static PluginFailureKind Classify(Exception Exception) => Exception switch
    {
        PluginModuleChangedException => PluginFailureKind.ModuleChanged,
        FileNotFoundException => PluginFailureKind.ModuleNotFound,
        BadImageFormatException => PluginFailureKind.UnsupportedArchitecture,
        DllNotFoundException => PluginFailureKind.LoadFailed,
        EntryPointNotFoundException => PluginFailureKind.EntryPointMissing,
        NotSupportedException => PluginFailureKind.UnsupportedFormat,
        UnauthorizedAccessException => PluginFailureKind.InvalidRequest,
        InvalidDataException => PluginFailureKind.PluginRejected,
        _ => PluginFailureKind.LoadFailed,
    };

    private static PluginPlatform GetCurrentPlatform() => OperatingSystem.IsWindows() ? PluginPlatform.Windows : OperatingSystem.IsMacOS() ? PluginPlatform.MacOs : PluginPlatform.Linux;

    private static PluginArchitecture GetCurrentArchitecture() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => PluginArchitecture.X64,
        Architecture.Arm64 => PluginArchitecture.Arm64,
        var ArchitectureValue => throw new PlatformNotSupportedException($"Worker architecture {ArchitectureValue} is unsupported."),
    };

    private static string BoundMessage(string Message) => Message.Length <= 1024 ? Message : Message[..1024];

    private sealed record LegacyWorkerRequest(string Command, string Format, string Path);
    private sealed record LegacyWorkerResponse(bool Success, string? Sha256, string? BinaryFormat, long ByteSize, string? ProductName, string? FileVersion, bool EntryPointMarkerFound, string? Error);
    private sealed record BinaryInspection(string Sha256, string BinaryFormat, long ByteSize, PluginArchitecture Architecture);
    private sealed class PluginModuleChangedException(string Message) : Exception(Message);
}

internal static class ClapScanner
{
    private const int MaximumPlugins = 4096;
    private const int MaximumFeatures = 128;
    private const int MaximumStringBytes = 4096;
    private static readonly JsonSerializerOptions ProtocolJson = PluginProtocolJson.CreateOptions();

    public static IReadOnlyList<PluginDescriptorSnapshot> Scan(string FullPath)
    {
        using var Module = NativePluginModule.Load(FullPath);
        var EntryPointer = Module.GetExport("clap_entry");
        var Entry = Marshal.PtrToStructure<ClapPluginEntry>(EntryPointer);
        if (Entry.Version.Major < 1) throw new InvalidDataException($"CLAP ABI {Entry.Version.Major}.{Entry.Version.Minor}.{Entry.Version.Revision} is incompatible.");
        if (Entry.Init == IntPtr.Zero || Entry.Deinit == IntPtr.Zero || Entry.GetFactory == IntPtr.Zero) throw new InvalidDataException("CLAP entry contains null callbacks.");

        var Init = Marshal.GetDelegateForFunctionPointer<ClapInit>(Entry.Init);
        var Deinit = Marshal.GetDelegateForFunctionPointer<ClapDeinit>(Entry.Deinit);
        var GetFactory = Marshal.GetDelegateForFunctionPointer<ClapGetFactory>(Entry.GetFactory);
        var PathBytes = Marshal.StringToCoTaskMemUTF8(FullPath);
        var Initialized = false;
        try
        {
            Initialized = Init(PathBytes) != 0;
            if (!Initialized) throw new InvalidDataException("CLAP entry init rejected the module.");
            var FactoryName = Marshal.StringToCoTaskMemUTF8("clap.plugin-factory");
            try
            {
                var FactoryPointer = GetFactory(FactoryName);
                if (FactoryPointer == IntPtr.Zero) throw new InvalidDataException("CLAP module does not expose clap.plugin-factory.");
                return ReadFactory(FactoryPointer, Entry.Version);
            }
            finally
            {
                Marshal.FreeCoTaskMem(FactoryName);
            }
        }
        finally
        {
            if (Initialized) Deinit();
            Marshal.FreeCoTaskMem(PathBytes);
        }
    }

    private static IReadOnlyList<PluginDescriptorSnapshot> ReadFactory(IntPtr FactoryPointer, ClapVersion EntryVersion)
    {
        var Factory = Marshal.PtrToStructure<ClapPluginFactory>(FactoryPointer);
        if (Factory.GetPluginCount == IntPtr.Zero || Factory.GetPluginDescriptor == IntPtr.Zero) throw new InvalidDataException("CLAP factory contains null callbacks.");
        var GetCount = Marshal.GetDelegateForFunctionPointer<ClapGetPluginCount>(Factory.GetPluginCount);
        var GetDescriptor = Marshal.GetDelegateForFunctionPointer<ClapGetPluginDescriptor>(Factory.GetPluginDescriptor);
        var Count = GetCount(FactoryPointer);
        if (Count > MaximumPlugins) throw new InvalidDataException($"CLAP factory exceeds {MaximumPlugins} descriptors.");
        var Results = new List<PluginDescriptorSnapshot>((int)Count);
        var Ids = new HashSet<string>(StringComparer.Ordinal);
        for (uint Index = 0; Index < Count; Index++)
        {
            var DescriptorPointer = GetDescriptor(FactoryPointer, Index);
            if (DescriptorPointer == IntPtr.Zero) throw new InvalidDataException($"CLAP descriptor {Index} is null.");
            var Descriptor = Marshal.PtrToStructure<ClapPluginDescriptor>(DescriptorPointer);
            if (Descriptor.Version.Major < 1) throw new InvalidDataException($"CLAP descriptor {Index} uses an incompatible ABI.");
            var Id = ReadRequiredString(Descriptor.Id, "id");
            var Name = ReadRequiredString(Descriptor.Name, "name");
            if (!Ids.Add(Id)) throw new InvalidDataException($"CLAP plugin id '{Id}' is duplicated in the module.");
            var Features = ReadFeatures(Descriptor.Features);
            var Seed = new
            {
                Format = "Clap",
                PluginId = Id,
                Name,
                Vendor = ReadOptionalString(Descriptor.Vendor),
                Version = ReadOptionalString(Descriptor.PluginVersion),
                Description = ReadOptionalString(Descriptor.Description),
                Url = ReadOptionalString(Descriptor.Url),
                ManualUrl = ReadOptionalString(Descriptor.ManualUrl),
                SupportUrl = ReadOptionalString(Descriptor.SupportUrl),
                Features,
                ApiVersion = $"{Descriptor.Version.Major}.{Descriptor.Version.Minor}.{Descriptor.Version.Revision}",
            };
            var Hash = PluginDescriptorHash.Compute(JsonSerializer.SerializeToUtf8Bytes(Seed, ProtocolJson));
            Results.Add(new PluginDescriptorSnapshot(
                new PluginIdentity(PluginFormat.Clap, Id), Name, Seed.Vendor, Seed.Version, Seed.Description,
                Seed.Url, Seed.ManualUrl, Seed.SupportUrl, Features, Seed.ApiVersion, Hash));
        }

        _ = EntryVersion;
        return Results;
    }

    private static IReadOnlyList<string> ReadFeatures(IntPtr FeaturesPointer)
    {
        if (FeaturesPointer == IntPtr.Zero) return [];
        var Features = new List<string>();
        for (var Index = 0; Index < MaximumFeatures; Index++)
        {
            var FeaturePointer = Marshal.ReadIntPtr(FeaturesPointer, Index * IntPtr.Size);
            if (FeaturePointer == IntPtr.Zero) return Features;
            Features.Add(ReadRequiredString(FeaturePointer, "feature"));
        }

        throw new InvalidDataException($"CLAP feature list is not terminated within {MaximumFeatures} entries.");
    }

    private static string ReadRequiredString(IntPtr Pointer, string Field)
    {
        var Value = ReadOptionalString(Pointer);
        if (string.IsNullOrWhiteSpace(Value)) throw new InvalidDataException($"CLAP descriptor {Field} is required.");
        return Value;
    }

    private static string? ReadOptionalString(IntPtr Pointer)
    {
        if (Pointer == IntPtr.Zero) return null;
        var Length = 0;
        while (Length < MaximumStringBytes && Marshal.ReadByte(Pointer, Length) != 0) Length++;
        if (Length == MaximumStringBytes) throw new InvalidDataException($"CLAP descriptor string exceeds {MaximumStringBytes} bytes.");
        return Marshal.PtrToStringUTF8(Pointer, Length);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct ClapVersion
    {
        public readonly uint Major;
        public readonly uint Minor;
        public readonly uint Revision;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct ClapPluginEntry
    {
        public readonly ClapVersion Version;
        public readonly IntPtr Init;
        public readonly IntPtr Deinit;
        public readonly IntPtr GetFactory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct ClapPluginFactory
    {
        public readonly IntPtr GetPluginCount;
        public readonly IntPtr GetPluginDescriptor;
        public readonly IntPtr CreatePlugin;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct ClapPluginDescriptor
    {
        public readonly ClapVersion Version;
        public readonly IntPtr Id;
        public readonly IntPtr Name;
        public readonly IntPtr Vendor;
        public readonly IntPtr Url;
        public readonly IntPtr ManualUrl;
        public readonly IntPtr SupportUrl;
        public readonly IntPtr PluginVersion;
        public readonly IntPtr Description;
        public readonly IntPtr Features;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte ClapInit(IntPtr PluginPath);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ClapDeinit();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr ClapGetFactory(IntPtr FactoryId);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint ClapGetPluginCount(IntPtr Factory);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr ClapGetPluginDescriptor(IntPtr Factory, uint Index);
}

internal sealed class NativePluginModule : IDisposable
{
    private const uint LoadLibrarySearchDllLoadDir = 0x00000100;
    private const uint LoadLibrarySearchDefaultDirs = 0x00001000;
    private readonly bool UsesWindowsLoader;
    private IntPtr Handle;

    private NativePluginModule(IntPtr HandleValue, bool UsesWindowsLoaderValue)
    {
        Handle = HandleValue;
        UsesWindowsLoader = UsesWindowsLoaderValue;
    }

    public static NativePluginModule Load(string FullPath)
    {
        if (OperatingSystem.IsWindows())
        {
            var Handle = LoadLibraryExW(FullPath, IntPtr.Zero, LoadLibrarySearchDllLoadDir | LoadLibrarySearchDefaultDirs);
            if (Handle == IntPtr.Zero) throw new DllNotFoundException($"LoadLibraryExW failed with Win32 error {Marshal.GetLastWin32Error()}.");
            return new NativePluginModule(Handle, true);
        }

        return new NativePluginModule(NativeLibrary.Load(FullPath), false);
    }

    public IntPtr GetExport(string Name)
    {
        var Pointer = UsesWindowsLoader ? GetProcAddress(Handle, Name) : NativeLibrary.GetExport(Handle, Name);
        if (Pointer == IntPtr.Zero) throw new EntryPointNotFoundException($"Required export '{Name}' was not found.");
        return Pointer;
    }

    public void Dispose()
    {
        if (Handle == IntPtr.Zero) return;
        if (UsesWindowsLoader) _ = FreeLibrary(Handle); else NativeLibrary.Free(Handle);
        Handle = IntPtr.Zero;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryExW(string FileName, IntPtr File, uint Flags);

    [DllImport("kernel32", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr Module, string Name);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(IntPtr Module);
}
