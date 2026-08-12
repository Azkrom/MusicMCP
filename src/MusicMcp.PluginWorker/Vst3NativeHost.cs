using System.Runtime.InteropServices;
using System.Globalization;
using System.Text;
using System.Text.Json;
using MusicMcp.Audio;
using MusicMcp.IO;
using MusicMcp.PluginProtocol;

namespace MusicMcp.PluginWorker;

internal static class Vst3NativeHost
{
    private const int MaximumBridgeResponseBytes = 4 * 1024 * 1024;

    public static IReadOnlyList<PluginDescriptorSnapshot> Scan(string PackagePath)
    {
        ValidatePackagePath(PackagePath);
        using var Bridge = NativeBridge.Load();
        var ResponsePointer = Bridge.Scan(PackagePath);
        var Json = ReadBoundedUtf8(ResponsePointer);
        var Result = JsonSerializer.Deserialize<Vst3ScanResponse>(Json, PluginProtocolJson.CreateOptions())
            ?? throw new InvalidDataException("VST3 bridge returned an empty scan response.");
        if (!Result.Success) throw new InvalidDataException($"VST3 bridge {Result.Stage ?? "Scan"} failed: {Result.Message ?? "unknown error"}");
        if (Result.Classes is not { Count: > 0 }) throw new InvalidDataException("VST3 factory reported no audio-effect classes.");

        var Ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var Descriptors = new List<PluginDescriptorSnapshot>(Result.Classes.Count);
        foreach (var Class in Result.Classes)
        {
            if (string.IsNullOrWhiteSpace(Class.ClassId) || string.IsNullOrWhiteSpace(Class.Name)) throw new InvalidDataException("VST3 class is missing its ID or name.");
            if (!Ids.Add(Class.ClassId)) throw new InvalidDataException($"VST3 class ID '{Class.ClassId}' is duplicated.");
            var Features = (Class.SubCategories ?? []).Order(StringComparer.Ordinal).ToArray();
            var Seed = new
            {
                Format = "Vst3",
                PluginId = Class.ClassId,
                ClassId = Class.ClassId,
                Name = Class.Name,
                Vendor = EmptyToNull(Class.Vendor) ?? EmptyToNull(Result.FactoryVendor),
                Version = EmptyToNull(Class.Version),
                Description = (string?)null,
                Url = EmptyToNull(Result.FactoryUrl),
                ManualUrl = (string?)null,
                SupportUrl = (string?)null,
                Features,
                ApiVersion = EmptyToNull(Class.SdkVersion) ?? "VST3",
            };
            var Hash = PluginDescriptorHash.Compute(JsonSerializer.SerializeToUtf8Bytes(Seed, PluginProtocolJson.CreateOptions()));
            Descriptors.Add(new PluginDescriptorSnapshot(
                new PluginIdentity(PluginFormat.Vst3, Class.ClassId, Class.ClassId),
                Class.Name,
                Seed.Vendor,
                Seed.Version,
                null,
                Seed.Url,
                null,
                null,
                Features,
                Seed.ApiVersion,
                Hash));
        }

        return Descriptors;
    }

    public static PluginDescribePluginResponse Describe(PluginDescribePluginRequest Request)
    {
        ValidateRequest(Request.ProtocolVersion, Request.Operation, "DescribePlugin", Request.Identity, Request.Module, Request.ModulePath);
        var PackagePath = Request.PackagePath ?? Request.ModulePath;
        ValidatePackagePath(PackagePath);
        ValidatePackageHash(PackagePath, Request.Module);
        if (Request.StateOutputPath is not null && File.Exists(Request.StateOutputPath)) throw new IOException("State output already exists.");
        using var Bridge = NativeBridge.Load();
        var Json = ReadBoundedUtf8(Bridge.Describe(PackagePath, GetClassId(Request.Identity), Request.StateInputPath, Request.StateOutputPath, SerializeParameters(Request.ParameterValues)));
        var Result = JsonSerializer.Deserialize<Vst3DescribeResponse>(Json, PluginProtocolJson.CreateOptions())
            ?? throw new InvalidDataException("VST3 bridge returned an empty describe response.");
        if (!Result.Success) return new PluginDescribePluginResponse(Request.ProtocolVersion, Request.RequestId, false, [], [], [], false, null, null, null, false,
            new PluginFailure(PluginFailureKind.PluginRejected, Result.Stage ?? "DescribePlugin", Result.Message ?? "VST3 description failed."), PluginCompatibilityLevel.Failed);
        PluginStateReference? State = null;
        if (Result.CapturedState && Request.StateOutputPath is not null)
        {
            if (!File.Exists(Request.StateOutputPath)) throw new InvalidDataException("VST3 bridge reported state capture without producing a preset.");
            State = new PluginStateReference("CapturedState", FileHash.GetSha256(Request.StateOutputPath), new FileInfo(Request.StateOutputPath).Length, "Vst3PresetV1");
        }
        return new PluginDescribePluginResponse(Request.ProtocolVersion, Request.RequestId, true, Result.Parameters ?? [], Result.AudioPorts ?? [], Result.NotePorts ?? [],
            Result.SupportsState, State, Result.ReportedLatencySamples, Result.ReportedTailSamples, Result.SupportsOfflineRender, null,
            Result.Compatibility, Result.CompatibilityNotes ?? [], Result.RestartObservations ?? []);
    }

    public static PluginRenderInstrumentResponse Render(PluginRenderInstrumentRequest Request)
    {
        ValidateRequest(Request.ProtocolVersion, Request.Operation, "RenderInstrument", Request.Identity, Request.Module, Request.ModulePath);
        var PackagePath = Request.PackagePath ?? Request.ModulePath;
        ValidatePackagePath(PackagePath);
        ValidatePackageHash(PackagePath, Request.Module);
        if (File.Exists(Request.OutputPath)) throw new IOException("Render output already exists.");
        if (Request.StatePath is not null && (!File.Exists(Request.StatePath) || Request.State is null || !string.Equals(FileHash.GetSha256(Request.StatePath), Request.State.Sha256, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("VST3 state is missing or changed.");
        var RawPath = Request.OutputPath + $".{Guid.NewGuid():N}.raw";
        try
        {
            using var Bridge = NativeBridge.Load();
            var Json = ReadBoundedUtf8(Bridge.Render(PackagePath, GetClassId(Request.Identity), Request.EventStreamPath, Request.StatePath, RawPath,
                SerializeParameters(Request.ParameterValues), SerializeTransport(Request.Transport), Request.SampleRate, Request.BlockSize, Request.MusicalLengthSamples, Request.MaximumTailSamples));
            var Result = JsonSerializer.Deserialize<Vst3RenderResponse>(Json, PluginProtocolJson.CreateOptions())
                ?? throw new InvalidDataException("VST3 bridge returned an empty render response.");
            if (!Result.Success) return new PluginRenderInstrumentResponse(Request.ProtocolVersion, Request.RequestId, false, null, 0, 0, null,
                new PluginFailure(PluginFailureKind.ProcessingFailed, Result.Stage ?? "RenderInstrument", Result.Message ?? "VST3 render failed."), PluginCompatibilityLevel.Failed, Result.RestartObservations ?? []);
            ConvertRawToWav(RawPath, Request.OutputPath, Request.SampleRate, Result.OutputFrames, unchecked((int)Request.Seed));
            var Tail = new PluginTailReport(Result.ReportedTailSamples, Result.ObservedTailSamples, Result.RenderedTailSamples, Result.TerminationReason ?? "Unknown");
            var Provenance = new PluginRenderProvenance(Request.Identity, Request.Module, Request.State?.Sha256, Result.ReportedLatencySamples, Tail, "BestEffort", PluginProtocolVersion.Current);
            return new PluginRenderInstrumentResponse(Request.ProtocolVersion, Request.RequestId, true, FileHash.GetSha256(Request.OutputPath), Result.OutputFrames,
                Result.Peak, Provenance, null, Result.Compatibility, Result.RestartObservations ?? []);
        }
        finally
        {
            if (File.Exists(RawPath)) File.Delete(RawPath);
        }
    }

    public static PluginRenderEffectResponse RenderEffect(PluginRenderEffectRequest Request)
    {
        ValidateRequest(Request.ProtocolVersion, Request.Operation, "RenderEffect", Request.Identity, Request.Module, Request.ModulePath);
        var PackagePath = Request.PackagePath ?? Request.ModulePath;
        ValidatePackagePath(PackagePath);
        ValidatePackageHash(PackagePath, Request.Module);
        if (!File.Exists(Request.InputPath) || !string.Equals(FileHash.GetSha256(Request.InputPath), Request.InputSha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("VST3 effect input is missing or changed.");
        if (File.Exists(Request.OutputPath)) throw new IOException("Effect output already exists.");
        if (Request.StatePath is not null && (!File.Exists(Request.StatePath) || Request.State is null || !string.Equals(FileHash.GetSha256(Request.StatePath), Request.State.Sha256, StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException("VST3 effect state is missing or changed.");
        var RawInput = Request.OutputPath + $".{Guid.NewGuid():N}.input.raw";
        var RawOutput = Request.OutputPath + $".{Guid.NewGuid():N}.output.raw";
        try
        {
            ConvertWavToRaw(Request.InputPath, RawInput, Request.SampleRate, Request.InputFrames);
            using var Bridge = NativeBridge.Load();
            using (var EventFile = new FileStream(Request.ParameterEventStreamPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan))
            {
                var Events = PluginEventCodec.Read(EventFile);
                if (Events.SampleRate != Request.SampleRate) throw new InvalidDataException("Effect parameter event sample rate does not match the render request.");
            }
            var Json = ReadBoundedUtf8(Bridge.RenderEffect(PackagePath, GetClassId(Request.Identity), RawInput, Request.ParameterEventStreamPath, Request.StatePath, RawOutput,
                SerializeParameters(Request.ParameterValues), SerializeTransport(Request.Transport), Request.SampleRate, Request.BlockSize, Request.InputFrames, Request.MaximumOutputFrames));
            var Result = JsonSerializer.Deserialize<Vst3RenderResponse>(Json, PluginProtocolJson.CreateOptions()) ?? throw new InvalidDataException("VST3 bridge returned an empty effect response.");
            if (!Result.Success) return new PluginRenderEffectResponse(Request.ProtocolVersion, Request.RequestId, false, null, 0, 0, null,
                new PluginFailure(PluginFailureKind.ProcessingFailed, Result.Stage ?? "RenderEffect", Result.Message ?? "VST3 effect render failed."), PluginCompatibilityLevel.Failed, Result.RestartObservations ?? []);
            ConvertRawToWav(RawOutput, Request.OutputPath, Request.SampleRate, Result.OutputFrames, unchecked((int)Request.Seed));
            var Tail = new PluginTailReport(Result.ReportedTailSamples, Result.ObservedTailSamples, Result.RenderedTailSamples, Result.TerminationReason ?? "Unknown");
            var Provenance = new PluginRenderProvenance(Request.Identity, Request.Module, Request.State?.Sha256, Result.ReportedLatencySamples, Tail, "BestEffort", PluginProtocolVersion.Current);
            return new PluginRenderEffectResponse(Request.ProtocolVersion, Request.RequestId, true, FileHash.GetSha256(Request.OutputPath), Result.OutputFrames, Result.Peak,
                Provenance, null, Result.Compatibility, Result.RestartObservations ?? []);
        }
        finally
        {
            if (File.Exists(RawInput)) File.Delete(RawInput);
            if (File.Exists(RawOutput)) File.Delete(RawOutput);
        }
    }

    private static void ValidatePackagePath(string PackagePath)
    {
        if (string.IsNullOrWhiteSpace(PackagePath) || !Path.IsPathFullyQualified(PackagePath)) throw new InvalidDataException("VST3 PackagePath must be fully qualified.");
        if (!Path.GetExtension(PackagePath).Equals(".vst3", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("VST3 package must use the .vst3 extension.");
        if (!File.Exists(PackagePath) && !Directory.Exists(PackagePath)) throw new FileNotFoundException("VST3 package does not exist.", PackagePath);
    }

    private static string ReadBoundedUtf8(IntPtr Pointer)
    {
        if (Pointer == IntPtr.Zero) throw new InvalidDataException("VST3 bridge returned a null response.");
        var Length = 0;
        while (Length < MaximumBridgeResponseBytes && Marshal.ReadByte(Pointer, Length) != 0) Length++;
        if (Length == MaximumBridgeResponseBytes) throw new InvalidDataException("VST3 bridge response exceeded 4 MiB.");
        return Marshal.PtrToStringUTF8(Pointer, Length) ?? throw new InvalidDataException("VST3 bridge response is not UTF-8.");
    }

    private static string? EmptyToNull(string? Value) => string.IsNullOrWhiteSpace(Value) ? null : Value;

    private static void ValidateRequest(int Version, string Operation, string ExpectedOperation, PluginIdentity Identity, PluginModuleIdentity Module, string ModulePath)
    {
        if (Version != PluginProtocolVersion.Current || Operation != ExpectedOperation) throw new InvalidDataException($"Operation must be {ExpectedOperation} with protocol {PluginProtocolVersion.Current}.");
        if (Identity.Format != PluginFormat.Vst3) throw new InvalidDataException("VST3 host received a non-VST3 identity.");
        if (!File.Exists(ModulePath) || !string.Equals(FileHash.GetSha256(ModulePath), Module.ModuleSha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("VST3 module is missing or changed.");
    }

    private static string GetClassId(PluginIdentity Identity) => Identity.ClassId ?? Identity.PluginId;

    private static void ValidatePackageHash(string PackagePath, PluginModuleIdentity Module)
    {
        if (string.IsNullOrWhiteSpace(Module.PackageSha256) || Module.PackageManifestFormat != PluginProtocolVersion.PackageManifestFormat ||
            !string.Equals(PluginPackageFingerprint.Compute(PackagePath).Sha256, Module.PackageSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("VST3 package is missing, changed, or uses an unsupported manifest format.");
    }

    private static string SerializeParameters(IReadOnlyDictionary<string, double>? Values)
    {
        if (Values is null) return string.Empty;
        return string.Join(';', Values.OrderBy(Item => uint.Parse(Item.Key, CultureInfo.InvariantCulture)).Select(Item =>
        {
            if (!uint.TryParse(Item.Key, NumberStyles.None, CultureInfo.InvariantCulture, out _) || !double.IsFinite(Item.Value) || Item.Value is < 0 or > 1)
                throw new InvalidDataException("VST3 parameters must use uint IDs and normalized values in 0..1.");
            return $"{Item.Key}={Item.Value.ToString("R", CultureInfo.InvariantCulture)}";
        }));
    }

    private static string SerializeTransport(IReadOnlyList<PluginTransportPoint> Points) => string.Join(';', Points.OrderBy(Item => Item.Frame).Select(Item =>
        string.Join(',', Item.Frame.ToString(CultureInfo.InvariantCulture), Item.SongPositionBeats.ToString("R", CultureInfo.InvariantCulture),
            Item.Tempo.ToString("R", CultureInfo.InvariantCulture), Item.TimeSignatureNumerator.ToString(CultureInfo.InvariantCulture),
            Item.TimeSignatureDenominator.ToString(CultureInfo.InvariantCulture), Item.IsPlaying ? "1" : "0")));

    private static void ConvertRawToWav(string RawPath, string OutputPath, int SampleRate, long Frames, int Seed)
    {
        var ExpectedBytes = checked(Frames * 2 * sizeof(float));
        if (!File.Exists(RawPath) || new FileInfo(RawPath).Length != ExpectedBytes) throw new InvalidDataException("VST3 raw output length does not match the bridge response.");
        using var Input = new BinaryReader(new FileStream(RawPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan));
        using var Writer = new StreamingWavWriter(OutputPath, SampleRate, 32, Seed);
        var Left = new float[4096];
        var Right = new float[4096];
        long ReadFrames = 0;
        while (ReadFrames < Frames)
        {
            var Count = (int)Math.Min(Left.Length, Frames - ReadFrames);
            for (var Index = 0; Index < Count; Index++)
            {
                Left[Index] = Input.ReadSingle();
                Right[Index] = Input.ReadSingle();
            }
            Writer.Write(Left.AsSpan(0, Count), Right.AsSpan(0, Count));
            ReadFrames += Count;
        }
    }

    private static void ConvertWavToRaw(string InputPath, string RawPath, int SampleRate, long Frames)
    {
        using var Source = new WavBlockSource(InputPath);
        if (Source.SampleRate != SampleRate || Source.Length != Frames) throw new InvalidDataException("VST3 effect input WAV dimensions do not match the request.");
        using var Output = new BinaryWriter(new FileStream(RawPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan));
        var Left = new float[4096];
        var Right = new float[4096];
        for (long Start = 0; Start < Frames; Start += Left.Length)
        {
            var Count = (int)Math.Min(Left.Length, Frames - Start);
            Source.ReadBlock(Start, Left.AsSpan(0, Count), Right.AsSpan(0, Count));
            for (var Index = 0; Index < Count; Index++) { Output.Write(Left[Index]); Output.Write(Right[Index]); }
        }
    }

    private sealed record Vst3ScanResponse(bool Success, string? FactoryVendor, string? FactoryUrl, IReadOnlyList<Vst3Class>? Classes, string? Stage, string? Message);
    private sealed record Vst3Class(string ClassId, string Name, string? Vendor, string? Version, string? SdkVersion, IReadOnlyList<string>? SubCategories);
    private sealed record Vst3DescribeResponse(bool Success, IReadOnlyList<PluginParameterDescriptor>? Parameters, IReadOnlyList<PluginPortDescriptor>? AudioPorts,
        IReadOnlyList<PluginPortDescriptor>? NotePorts, bool SupportsState, bool CapturedState, uint? ReportedLatencySamples, ulong? ReportedTailSamples,
        bool SupportsOfflineRender, PluginCompatibilityLevel Compatibility, IReadOnlyList<string>? CompatibilityNotes,
        IReadOnlyList<PluginRestartObservation>? RestartObservations, string? Stage, string? Message);
    private sealed record Vst3RenderResponse(bool Success, long OutputFrames, float Peak, uint ReportedLatencySamples, ulong? ReportedTailSamples,
        ulong ObservedTailSamples, ulong RenderedTailSamples, string? TerminationReason, PluginCompatibilityLevel Compatibility,
        IReadOnlyList<PluginRestartObservation>? RestartObservations, string? Stage, string? Message);

    private sealed class NativeBridge : IDisposable
    {
        private readonly IntPtr Handle;
        private readonly ScanDelegate ScanFunction;
        private readonly DescribeDelegate DescribeFunction;
        private readonly RenderDelegate RenderFunction;

        private readonly RenderEffectDelegate RenderEffectFunction;

        private NativeBridge(IntPtr HandleValue, ScanDelegate ScanValue, DescribeDelegate DescribeValue, RenderDelegate RenderValue, RenderEffectDelegate RenderEffectValue)
        {
            Handle = HandleValue;
            ScanFunction = ScanValue;
            DescribeFunction = DescribeValue;
            RenderFunction = RenderValue;
            RenderEffectFunction = RenderEffectValue;
        }

        public static NativeBridge Load()
        {
            var Configured = Environment.GetEnvironmentVariable("MUSICMCP_VST3_BRIDGE");
            var PathValue = string.IsNullOrWhiteSpace(Configured)
                ? Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "MusicMcp.Vst3Bridge.dll" : OperatingSystem.IsMacOS() ? "libMusicMcp.Vst3Bridge.dylib" : "libMusicMcp.Vst3Bridge.so")
                : Path.GetFullPath(Configured);
            if (!File.Exists(PathValue)) throw new DllNotFoundException($"VST3 bridge was not found at '{PathValue}'. Build native/MusicMcp.Vst3Bridge and set MUSICMCP_VST3_BRIDGE.");
            var Handle = NativeLibrary.Load(PathValue);
            try
            {
                var Entry = NativeLibrary.GetExport(Handle, "MmVst3Scan");
                var DescribeEntry = NativeLibrary.GetExport(Handle, "MmVst3Describe");
                var RenderEntry = NativeLibrary.GetExport(Handle, "MmVst3Render");
                var RenderEffectEntry = NativeLibrary.GetExport(Handle, "MmVst3RenderEffect");
                return new NativeBridge(Handle, Marshal.GetDelegateForFunctionPointer<ScanDelegate>(Entry),
                    Marshal.GetDelegateForFunctionPointer<DescribeDelegate>(DescribeEntry), Marshal.GetDelegateForFunctionPointer<RenderDelegate>(RenderEntry),
                    Marshal.GetDelegateForFunctionPointer<RenderEffectDelegate>(RenderEffectEntry));
            }
            catch
            {
                NativeLibrary.Free(Handle);
                throw;
            }
        }

        public IntPtr Scan(string PackagePath) => ScanFunction(PackagePath);
        public IntPtr Describe(string PackagePath, string ClassId, string? StateInputPath, string? StateOutputPath, string ParameterValues) =>
            DescribeFunction(PackagePath, ClassId, StateInputPath, StateOutputPath, ParameterValues);
        public IntPtr Render(string PackagePath, string ClassId, string EventPath, string? StatePath, string RawOutputPath, string ParameterValues, string Transport,
            int SampleRate, int BlockSize, long MusicalLengthSamples, long MaximumTailSamples) =>
            RenderFunction(PackagePath, ClassId, EventPath, StatePath, RawOutputPath, ParameterValues, Transport, SampleRate, BlockSize, MusicalLengthSamples, MaximumTailSamples);
        public IntPtr RenderEffect(string PackagePath, string ClassId, string RawInputPath, string EventPath, string? StatePath, string RawOutputPath, string ParameterValues, string Transport,
            int SampleRate, int BlockSize, long InputFrames, long MaximumOutputFrames) =>
            RenderEffectFunction(PackagePath, ClassId, RawInputPath, EventPath, StatePath, RawOutputPath, ParameterValues, Transport, SampleRate, BlockSize, InputFrames, MaximumOutputFrames);
        public void Dispose() => NativeLibrary.Free(Handle);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr ScanDelegate([MarshalAs(UnmanagedType.LPUTF8Str)] string PackagePath);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr DescribeDelegate([MarshalAs(UnmanagedType.LPUTF8Str)] string PackagePath, [MarshalAs(UnmanagedType.LPUTF8Str)] string ClassId,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string? StateInputPath, [MarshalAs(UnmanagedType.LPUTF8Str)] string? StateOutputPath,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string ParameterValues);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr RenderDelegate([MarshalAs(UnmanagedType.LPUTF8Str)] string PackagePath, [MarshalAs(UnmanagedType.LPUTF8Str)] string ClassId,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string EventPath, [MarshalAs(UnmanagedType.LPUTF8Str)] string? StatePath,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string RawOutputPath, [MarshalAs(UnmanagedType.LPUTF8Str)] string ParameterValues,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string Transport, int SampleRate, int BlockSize, long MusicalLengthSamples, long MaximumTailSamples);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr RenderEffectDelegate([MarshalAs(UnmanagedType.LPUTF8Str)] string PackagePath, [MarshalAs(UnmanagedType.LPUTF8Str)] string ClassId,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string RawInputPath, [MarshalAs(UnmanagedType.LPUTF8Str)] string EventPath, [MarshalAs(UnmanagedType.LPUTF8Str)] string? StatePath,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string RawOutputPath, [MarshalAs(UnmanagedType.LPUTF8Str)] string ParameterValues,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string Transport, int SampleRate, int BlockSize, long InputFrames, long MaximumOutputFrames);
    }
}
