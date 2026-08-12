using System.Buffers.Binary;
using System.Runtime.InteropServices;
using MusicMcp.Audio;
using MusicMcp.IO;
using MusicMcp.PluginProtocol;

namespace MusicMcp.PluginWorker;

internal static unsafe class ClapPluginHost
{
    private const int MaximumParameters = 65_536;
    private const int MaximumPorts = 64;
    private const int MaximumStateBytes = 16 * 1024 * 1024;
    private const float SilenceThreshold = 0.0000001f;

    public static PluginDescribePluginResponse Describe(PluginDescribePluginRequest Request)
    {
        ValidateRequest(Request.ProtocolVersion, Request.Operation, "DescribePlugin", Request.ModulePath, Request.Module.ModuleSha256);
        using var Instance = new ClapInstance(Request.ModulePath, Request.Identity.PluginId);
        var SupportsState = Instance.HasExtension("clap.state");
        if (Request.StateInputPath is not null)
        {
            var Info = new FileInfo(Request.StateInputPath);
            if (!SupportsState || !Info.Exists || Info.Length > MaximumStateBytes) throw new InvalidDataException("CLAP input state is unsupported, missing, or too large.");
            Instance.LoadState(File.ReadAllBytes(Request.StateInputPath));
        }
        var Parameters = Instance.GetParameters();
        var AudioPorts = Instance.GetAudioPorts();
        var NotePorts = Instance.GetNotePorts();
        PluginStateReference? CapturedState = null;
        if (Request.StateOutputPath is not null)
        {
            if (!SupportsState) throw new InvalidDataException("Plugin does not implement clap.state.");
            var StateBytes = Instance.SaveState();
            if (File.Exists(Request.StateOutputPath)) throw new IOException("State output already exists.");
            File.WriteAllBytes(Request.StateOutputPath, StateBytes);
            CapturedState = new PluginStateReference("CapturedState", FileHash.GetSha256(Request.StateOutputPath), StateBytes.LongLength, "ClapOpaqueV1");
        }

        var SupportsOffline = Instance.SetOfflineRenderMode();
        Instance.Activate(48_000, 512);
        var Latency = Instance.GetLatency();
        var Tail = Instance.GetTail();
        Instance.Deactivate();
        var HasOutput = AudioPorts.Any(Item => !Item.IsInput && Item.IsMain && Item.ChannelCount is >= 1 and <= 2);
        var InstrumentCompatible = HasOutput && NotePorts.Any(Item => Item.IsInput && Item.IsMain);
        var EffectCompatible = HasOutput && AudioPorts.Any(Item => Item.IsInput && Item.IsMain && Item.ChannelCount is >= 1 and <= 2);
        var CompatibilityNotes = new List<string>();
        if (InstrumentCompatible) CompatibilityNotes.Add("InstrumentProfile: a main note input and main mono/stereo output are available.");
        if (EffectCompatible) CompatibilityNotes.Add("AudioEffectProfile: a main mono/stereo input and output are available.");
        if (CompatibilityNotes.Count == 0) CompatibilityNotes.Add("Neither the instrument nor audio-effect topology profile is available.");
        return new PluginDescribePluginResponse(
            PluginProtocolVersion.Current,
            Request.RequestId,
            true,
            Parameters,
            AudioPorts,
            NotePorts,
            SupportsState,
            CapturedState,
            Latency,
            Tail,
            SupportsOffline,
            Compatibility: InstrumentCompatible || EffectCompatible ? PluginCompatibilityLevel.Compatible : PluginCompatibilityLevel.Unsupported,
            CompatibilityNotes: CompatibilityNotes);
    }

    public static PluginRenderInstrumentResponse Render(PluginRenderInstrumentRequest Request)
    {
        ValidateRequest(Request.ProtocolVersion, Request.Operation, "RenderInstrument", Request.ModulePath, Request.Module.ModuleSha256);
        if (Request.SampleRate is < 8_000 or > 384_000) throw new InvalidDataException("SampleRate must be 8000..384000.");
        if (Request.BlockSize is < 16 or > 8192) throw new InvalidDataException("BlockSize must be 16..8192.");
        if (Request.MusicalLengthSamples < 0 || Request.MaximumTailSamples < 0) throw new InvalidDataException("Render lengths cannot be negative.");
        if (File.Exists(Request.OutputPath)) throw new IOException("Render output already exists.");
        using var EventFile = new FileStream(Request.EventStreamPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        var EventStream = PluginEventCodec.Read(EventFile);
        if (EventStream.SampleRate != Request.SampleRate) throw new InvalidDataException("Plugin event stream sample rate does not match the render request.");
        if (Request.State is not null)
        {
            if (Request.StatePath is null) throw new InvalidDataException("StatePath is required when State is supplied.");
            var Info = new FileInfo(Request.StatePath);
            if (!Info.Exists || Info.Length != Request.State.ByteSize || Info.Length > MaximumStateBytes) throw new InvalidDataException("Plugin state file is missing or has an unexpected size.");
            if (!string.Equals(FileHash.GetSha256(Request.StatePath), Request.State.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Plugin state hash mismatch.");
        }

        using var Instance = new ClapInstance(Request.ModulePath, Request.Identity.PluginId);
        var AudioPorts = Instance.GetAudioPorts();
        var OutputPorts = AudioPorts.Where(Item => !Item.IsInput && Item.IsMain && Item.ChannelCount is >= 1 and <= 2).ToArray();
        if (OutputPorts.Length == 0) throw new NotSupportedException("The instrument profile requires a main mono or stereo output port.");
        var NoteInputs = Instance.GetNotePorts().Where(Item => Item.IsInput).ToArray();
        if (NoteInputs.Length > 0 && !NoteInputs[0].Dialects.Contains("Clap", StringComparer.Ordinal)) throw new NotSupportedException("The first note input port does not accept CLAP note events.");
        if (EventStream.Events.Any(Item => Item.Type == PluginEventType.Midi) && (NoteInputs.Length == 0 || !NoteInputs[0].Dialects.Contains("Midi", StringComparer.Ordinal)))
            throw new NotSupportedException("MUSIC_PLUGIN_CONTROL_UNSUPPORTED: the CLAP note input does not accept MIDI performance controls.");

        _ = Instance.SetOfflineRenderMode();
        if (Request.State is not null) Instance.LoadState(File.ReadAllBytes(Request.StatePath!));
        Instance.Activate(Request.SampleRate, Request.BlockSize);
        var Latency = Instance.GetLatency() ?? 0;
        var ReportedTail = Instance.GetTail();
        var InfiniteTail = ReportedTail is >= int.MaxValue;
        var TailSamples = InfiniteTail || ReportedTail is null
            ? Request.MaximumTailSamples
            : Math.Min((long)ReportedTail.Value, Request.MaximumTailSamples);
        var OutputFrames = checked(Request.MusicalLengthSamples + TailSamples);
        var ProcessFrames = checked(OutputFrames + Latency);
        Instance.StartProcessing();
        float Peak = 0;
        long LastObservedTailSample = -1;
        long Processed = 0;
        long Written = 0;
        try
        {
            using var Writer = new StreamingWavWriter(Request.OutputPath, Request.SampleRate, 32, unchecked((int)Request.Seed));
            while (Processed < ProcessFrames)
            {
                var Frames = (int)Math.Min(Request.BlockSize, ProcessFrames - Processed);
                var Events = EventStream.Events.Where(Item => Item.Frame >= (ulong)Processed && Item.Frame < (ulong)(Processed + Frames)).ToArray();
                IReadOnlyDictionary<string, double>? Parameters = Processed == 0 ? Request.ParameterValues : null;
                if (Parameters is { Count: > 0 })
                {
                    var AutomatedAtStart = EventStream.Events.Where(Item => Item.Frame == 0 && Item.Type == PluginEventType.ParameterValue)
                        .Select(Item => PluginEventPayloadCodec.ReadParameter(Item.Payload).ParameterId.ToString(System.Globalization.CultureInfo.InvariantCulture))
                        .ToHashSet(StringComparer.Ordinal);
                    Parameters = Parameters.Where(Item => !AutomatedAtStart.Contains(Item.Key)).ToDictionary(Item => Item.Key, Item => Item.Value, StringComparer.Ordinal);
                }
                var Transport = GetTransport(Request.Transport, (ulong)Processed, Request.SampleRate);
                var Block = Instance.ProcessBlock(Processed, Frames, Events, Parameters, Transport, OutputPorts[0].ChannelCount, Request.SampleRate);
                var Skip = (int)Math.Clamp((long)Latency - Processed, 0, Frames);
                var Available = Frames - Skip;
                var Required = (int)Math.Min(Available, OutputFrames - Written);
                if (Required > 0)
                {
                    var Left = Block.Left.AsSpan(Skip, Required);
                    var Right = Block.Right.AsSpan(Skip, Required);
                    for (var Index = 0; Index < Required; Index++)
                    {
                        if (!float.IsFinite(Left[Index]) || !float.IsFinite(Right[Index])) throw new InvalidDataException("Plugin produced NaN or infinite audio.");
                        Peak = Math.Max(Peak, Math.Max(Math.Abs(Left[Index]), Math.Abs(Right[Index])));
                        var OutputFrame = Written + Index;
                        if (OutputFrame >= Request.MusicalLengthSamples && (Math.Abs(Left[Index]) > SilenceThreshold || Math.Abs(Right[Index]) > SilenceThreshold))
                        {
                            LastObservedTailSample = OutputFrame - Request.MusicalLengthSamples;
                        }
                    }

                    Writer.Write(Left, Right);
                    Written += Required;
                }

                Processed += Frames;
            }
        }
        finally
        {
            Instance.StopProcessing();
            Instance.Deactivate();
        }

        var Reason = TailSamples == Request.MaximumTailSamples && (InfiniteTail || ReportedTail is null || ReportedTail > Request.MaximumTailSamples)
            ? "MaximumTailReached"
            : "ReportedTailReached";
        var Tail = new PluginTailReport(ReportedTail, LastObservedTailSample < 0 ? 0UL : (ulong)(LastObservedTailSample + 1), (ulong)TailSamples, Reason);
        var Provenance = new PluginRenderProvenance(Request.Identity, Request.Module, Request.State?.Sha256, Latency, Tail, "BestEffort", PluginProtocolVersion.Current);
        return new PluginRenderInstrumentResponse(
            PluginProtocolVersion.Current,
            Request.RequestId,
            true,
            FileHash.GetSha256(Request.OutputPath),
            Written,
            Peak,
            Provenance);
    }

    public static PluginRenderEffectResponse RenderEffect(PluginRenderEffectRequest Request)
    {
        ValidateRequest(Request.ProtocolVersion, Request.Operation, "RenderEffect", Request.ModulePath, Request.Module.ModuleSha256);
        if (Request.SampleRate is < 8_000 or > 384_000 || Request.BlockSize is < 16 or > 8192) throw new InvalidDataException("Effect render sample rate or block size is invalid.");
        if (Request.InputFrames < 0 || Request.MaximumOutputFrames < Request.InputFrames) throw new InvalidDataException("Effect render frame bounds are invalid.");
        if (!File.Exists(Request.InputPath) || !string.Equals(FileHash.GetSha256(Request.InputPath), Request.InputSha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Effect input WAV is missing or changed.");
        if (File.Exists(Request.OutputPath)) throw new IOException("Effect output already exists.");
        using var EventFile = new FileStream(Request.ParameterEventStreamPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        var EventStream = PluginEventCodec.Read(EventFile);
        if (EventStream.SampleRate != Request.SampleRate) throw new InvalidDataException("Effect parameter event sample rate does not match the render request.");
        using var Input = new WavBlockSource(Request.InputPath);
        if (Input.SampleRate != Request.SampleRate || Input.Length != Request.InputFrames) throw new InvalidDataException("Effect input WAV does not match request dimensions.");
        if (Request.State is not null)
        {
            if (Request.StatePath is null || !File.Exists(Request.StatePath) || !string.Equals(FileHash.GetSha256(Request.StatePath), Request.State.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Plugin effect state is missing or changed.");
        }

        using var Instance = new ClapInstance(Request.ModulePath, Request.Identity.PluginId);
        var AudioPorts = Instance.GetAudioPorts();
        var Inputs = AudioPorts.Where(Item => Item.IsInput && Item.IsMain && Item.ChannelCount is >= 1 and <= 2).ToArray();
        var Outputs = AudioPorts.Where(Item => !Item.IsInput && Item.IsMain && Item.ChannelCount is >= 1 and <= 2).ToArray();
        if (Inputs.Length == 0 || Outputs.Length == 0) throw new NotSupportedException("MUSIC_PLUGIN_EFFECT_TOPOLOGY_UNSUPPORTED: a main mono/stereo input and output are required.");
        _ = Instance.SetOfflineRenderMode();
        if (Request.State is not null) Instance.LoadState(File.ReadAllBytes(Request.StatePath!));
        Instance.Activate(Request.SampleRate, Request.BlockSize);
        var Latency = Instance.GetLatency() ?? 0;
        var ReportedTail = Instance.GetTail();
        var TailLimit = Request.MaximumOutputFrames - Request.InputFrames;
        var TailSamples = ReportedTail is null or >= int.MaxValue ? TailLimit : Math.Min((long)ReportedTail.Value, TailLimit);
        var OutputFrames = checked(Request.InputFrames + TailSamples);
        var ProcessFrames = checked(OutputFrames + Latency);
        Instance.StartProcessing();
        var InputLeft = new float[Request.BlockSize];
        var InputRight = new float[Request.BlockSize];
        float Peak = 0;
        long Processed = 0;
        long Written = 0;
        long LastObservedTail = -1;
        try
        {
            using var Writer = new StreamingWavWriter(Request.OutputPath, Request.SampleRate, 32, unchecked((int)Request.Seed));
            while (Processed < ProcessFrames)
            {
                var Count = (int)Math.Min(Request.BlockSize, ProcessFrames - Processed);
                var InputStart = Processed;
                if (InputStart < Input.Length) Input.ReadBlock(InputStart, InputLeft.AsSpan(0, Count), InputRight.AsSpan(0, Count));
                else { InputLeft.AsSpan(0, Count).Clear(); InputRight.AsSpan(0, Count).Clear(); }
                var Events = EventStream.Events.Where(Item => Item.Frame >= (ulong)Processed && Item.Frame < (ulong)(Processed + Count)).ToArray();
                IReadOnlyDictionary<string, double>? Parameters = Processed == 0 ? Request.ParameterValues : null;
                if (Parameters is { Count: > 0 })
                {
                    var AutomatedAtStart = EventStream.Events.Where(Item => Item.Frame == 0 && Item.Type == PluginEventType.ParameterValue)
                        .Select(Item => PluginEventPayloadCodec.ReadParameter(Item.Payload).ParameterId.ToString(System.Globalization.CultureInfo.InvariantCulture))
                        .ToHashSet(StringComparer.Ordinal);
                    Parameters = Parameters.Where(Item => !AutomatedAtStart.Contains(Item.Key)).ToDictionary(Item => Item.Key, Item => Item.Value, StringComparer.Ordinal);
                }
                var Transport = GetTransport(Request.Transport, (ulong)Processed, Request.SampleRate);
                var Block = Instance.ProcessBlock(Processed, Count, Events, Parameters, Transport, Outputs[0].ChannelCount, Request.SampleRate,
                    InputLeft.AsSpan(0, Count), InputRight.AsSpan(0, Count), Inputs[0].ChannelCount);
                var Skip = (int)Math.Clamp((long)Latency - Processed, 0, Count);
                var Required = (int)Math.Min(Count - Skip, OutputFrames - Written);
                if (Required > 0)
                {
                    var Left = Block.Left.AsSpan(Skip, Required);
                    var Right = Block.Right.AsSpan(Skip, Required);
                    for (var Index = 0; Index < Required; Index++)
                    {
                        if (!float.IsFinite(Left[Index]) || !float.IsFinite(Right[Index])) throw new InvalidDataException("Plugin effect produced non-finite audio.");
                        Peak = Math.Max(Peak, Math.Max(Math.Abs(Left[Index]), Math.Abs(Right[Index])));
                        if (Written + Index >= Request.InputFrames && (Math.Abs(Left[Index]) > SilenceThreshold || Math.Abs(Right[Index]) > SilenceThreshold)) LastObservedTail = Written + Index - Request.InputFrames;
                    }
                    Writer.Write(Left, Right);
                    Written += Required;
                }
                Processed += Count;
            }
        }
        finally
        {
            Instance.StopProcessing();
            Instance.Deactivate();
        }
        var RenderedTail = Math.Max(0, Written - Request.InputFrames);
        var Tail = new PluginTailReport(ReportedTail, LastObservedTail < 0 ? 0UL : (ulong)(LastObservedTail + 1), (ulong)RenderedTail,
            TailSamples == TailLimit && (ReportedTail is null or >= int.MaxValue || ReportedTail > TailLimit) ? "MaximumTailReached" : "ReportedTailReached");
        var Provenance = new PluginRenderProvenance(Request.Identity, Request.Module, Request.State?.Sha256, Latency, Tail, "BestEffort", PluginProtocolVersion.Current);
        return new PluginRenderEffectResponse(PluginProtocolVersion.Current, Request.RequestId, true, FileHash.GetSha256(Request.OutputPath), Written, Peak, Provenance);
    }

    private static void ValidateRequest(int Version, string Operation, string ExpectedOperation, string ModulePath, string ExpectedSha256)
    {
        if (Version != PluginProtocolVersion.Current || Operation != ExpectedOperation) throw new InvalidDataException($"Operation must be {ExpectedOperation} with protocol {PluginProtocolVersion.Current}.");
        if (!File.Exists(ModulePath) || !string.Equals(FileHash.GetSha256(ModulePath), ExpectedSha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Plugin module is missing or changed.");
    }

    private static PluginTransportPoint? GetTransport(IReadOnlyList<PluginTransportPoint> Points, ulong Frame, int SampleRate)
    {
        var Point = Points.LastOrDefault(Item => Item.Frame <= Frame);
        if (Point is null) return null;
        var Delta = Frame - Point.Frame;
        return Point with { Frame = Frame, SongPositionBeats = Point.SongPositionBeats + Delta * Point.Tempo / (60d * SampleRate) };
    }

    private sealed class ClapInstance : IDisposable
    {
        private readonly NativePluginModule Module;
        private readonly ClapDeinit EntryDeinit;
        private readonly HostContext Host;
        private readonly IntPtr PluginPointer;
        private readonly ClapPlugin Plugin;
        private bool IsActive;
        private bool IsProcessing;
        private bool IsDisposed;

        public ClapInstance(string ModulePath, string PluginId)
        {
            Module = NativePluginModule.Load(ModulePath);
            try
            {
                var Entry = Marshal.PtrToStructure<ClapPluginEntry>(Module.GetExport("clap_entry"));
                if (Entry.Version.Major < 1) throw new InvalidDataException("CLAP ABI is incompatible.");
                var Init = Marshal.GetDelegateForFunctionPointer<ClapEntryInit>(Entry.Init);
                EntryDeinit = Marshal.GetDelegateForFunctionPointer<ClapDeinit>(Entry.Deinit);
                using var ModulePathUtf8 = new Utf8Allocation(ModulePath);
                if (Init(ModulePathUtf8.Pointer) == 0) throw new InvalidDataException("CLAP entry init rejected the module.");
                var EntryInitialized = true;
                try
                {
                    var GetFactory = Marshal.GetDelegateForFunctionPointer<ClapGetFactory>(Entry.GetFactory);
                    using var FactoryName = new Utf8Allocation("clap.plugin-factory");
                    var FactoryPointer = GetFactory(FactoryName.Pointer);
                    if (FactoryPointer == IntPtr.Zero) throw new InvalidDataException("CLAP plugin factory is missing.");
                    var Factory = Marshal.PtrToStructure<ClapPluginFactory>(FactoryPointer);
                    var Create = Marshal.GetDelegateForFunctionPointer<ClapCreatePlugin>(Factory.CreatePlugin);
                    Host = new HostContext();
                    using var PluginIdUtf8 = new Utf8Allocation(PluginId);
                    PluginPointer = Create(FactoryPointer, Host.Pointer, PluginIdUtf8.Pointer);
                    if (PluginPointer == IntPtr.Zero) throw new InvalidDataException($"CLAP factory could not create plugin '{PluginId}'.");
                    Plugin = Marshal.PtrToStructure<ClapPlugin>(PluginPointer);
                    var PluginInit = Marshal.GetDelegateForFunctionPointer<ClapPluginInit>(Plugin.Init);
                    if (PluginInit(PluginPointer) == 0) throw new InvalidDataException("CLAP plugin init failed.");
                    EntryInitialized = false;
                }
                finally
                {
                    if (EntryInitialized) EntryDeinit();
                }
            }
            catch
            {
                Module.Dispose();
                throw;
            }
        }

        public IReadOnlyList<PluginParameterDescriptor> GetParameters()
        {
            var Extension = GetExtension("clap.params");
            if (Extension == IntPtr.Zero) return [];
            var Params = Marshal.PtrToStructure<ClapPluginParams>(Extension);
            var Count = Marshal.GetDelegateForFunctionPointer<ClapParamsCount>(Params.Count)(PluginPointer);
            if (Count > MaximumParameters) throw new InvalidDataException($"Plugin exceeds {MaximumParameters} parameters.");
            var GetInfo = Marshal.GetDelegateForFunctionPointer<ClapParamsGetInfo>(Params.GetInfo);
            var GetValue = Marshal.GetDelegateForFunctionPointer<ClapParamsGetValue>(Params.GetValue);
            var ValueToText = Marshal.GetDelegateForFunctionPointer<ClapParamsValueToText>(Params.ValueToText);
            var Results = new List<PluginParameterDescriptor>((int)Count);
            var Ids = new HashSet<uint>();
            var Text = stackalloc byte[256];
            for (uint Index = 0; Index < Count; Index++)
            {
                ClapParamInfo Info = default;
                if (GetInfo(PluginPointer, Index, &Info) == 0) throw new InvalidDataException($"Plugin parameter {Index} could not be described.");
                if (!Ids.Add(Info.Id) || !double.IsFinite(Info.Minimum) || !double.IsFinite(Info.Maximum) || !double.IsFinite(Info.DefaultValue) || Info.Minimum > Info.Maximum || Info.DefaultValue < Info.Minimum || Info.DefaultValue > Info.Maximum)
                {
                    throw new InvalidDataException($"Plugin parameter {Index} has a duplicate ID or invalid range.");
                }
                double Current = 0;
                double? CurrentValue = GetValue(PluginPointer, Info.Id, &Current) != 0 && double.IsFinite(Current) ? Current : null;
                string? Display = null;
                if (CurrentValue is not null)
                {
                    new Span<byte>(Text, 256).Clear();
                    if (ValueToText(PluginPointer, Info.Id, Current, Text, 256) != 0) Display = ReadFixed(Text, 256);
                }

                Results.Add(new PluginParameterDescriptor(Info.Id.ToString(), ReadFixed(Info.Name, 256), ReadNullableFixed(Info.Module, 1024),
                    Info.Minimum, Info.Maximum, Info.DefaultValue, CurrentValue, Display, Info.Flags, PluginValueEncoding.Plain));
            }

            return Results;
        }

        public IReadOnlyList<PluginPortDescriptor> GetAudioPorts()
        {
            var Extension = GetExtension("clap.audio-ports");
            if (Extension == IntPtr.Zero) return [];
            var Ports = Marshal.PtrToStructure<ClapPluginAudioPorts>(Extension);
            var Count = Marshal.GetDelegateForFunctionPointer<ClapAudioPortsCount>(Ports.Count);
            var Get = Marshal.GetDelegateForFunctionPointer<ClapAudioPortsGet>(Ports.Get);
            var Results = new List<PluginPortDescriptor>();
            foreach (var IsInput in new[] { true, false })
            {
                var PortCount = Count(PluginPointer, IsInput ? (byte)1 : (byte)0);
                if (PortCount > MaximumPorts) throw new InvalidDataException($"Plugin exceeds {MaximumPorts} audio ports.");
                for (uint Index = 0; Index < PortCount; Index++)
                {
                    ClapAudioPortInfo Info = default;
                    if (Get(PluginPointer, Index, IsInput ? (byte)1 : (byte)0, &Info) == 0) throw new InvalidDataException("Plugin audio port could not be described.");
                    Results.Add(new PluginPortDescriptor(Info.Id, ReadFixed(Info.Name, 256), Info.ChannelCount, IsInput, (Info.Flags & 1) != 0, []));
                }
            }

            return Results;
        }

        public IReadOnlyList<PluginPortDescriptor> GetNotePorts()
        {
            var Extension = GetExtension("clap.note-ports");
            if (Extension == IntPtr.Zero) return [];
            var Ports = Marshal.PtrToStructure<ClapPluginNotePorts>(Extension);
            var Count = Marshal.GetDelegateForFunctionPointer<ClapNotePortsCount>(Ports.Count);
            var Get = Marshal.GetDelegateForFunctionPointer<ClapNotePortsGet>(Ports.Get);
            var Results = new List<PluginPortDescriptor>();
            foreach (var IsInput in new[] { true, false })
            {
                var PortCount = Count(PluginPointer, IsInput ? (byte)1 : (byte)0);
                if (PortCount > MaximumPorts) throw new InvalidDataException($"Plugin exceeds {MaximumPorts} note ports.");
                for (uint Index = 0; Index < PortCount; Index++)
                {
                    ClapNotePortInfo Info = default;
                    if (Get(PluginPointer, Index, IsInput ? (byte)1 : (byte)0, &Info) == 0) throw new InvalidDataException("Plugin note port could not be described.");
                    var Dialects = new List<string>();
                    if ((Info.SupportedDialects & 1) != 0) Dialects.Add("Clap");
                    if ((Info.SupportedDialects & 2) != 0) Dialects.Add("Midi");
                    if ((Info.SupportedDialects & 4) != 0) Dialects.Add("MidiMpe");
                    if ((Info.SupportedDialects & 8) != 0) Dialects.Add("Midi2");
                    Results.Add(new PluginPortDescriptor(Info.Id, ReadFixed(Info.Name, 256), 0, IsInput, Index == 0, Dialects));
                }
            }

            return Results;
        }

        public bool HasExtension(string Id) => GetExtension(Id) != IntPtr.Zero;

        public byte[] SaveState()
        {
            var Extension = GetExtension("clap.state");
            if (Extension == IntPtr.Zero) throw new NotSupportedException("Plugin does not implement clap.state.");
            var State = Marshal.PtrToStructure<ClapPluginState>(Extension);
            using var Stream = new StateOutputStream(MaximumStateBytes);
            if (Marshal.GetDelegateForFunctionPointer<ClapStateSave>(State.Save)(PluginPointer, Stream.Pointer) == 0) throw new InvalidDataException("Plugin state save failed.");
            return Stream.ToArray();
        }

        public void LoadState(byte[] Bytes)
        {
            var Extension = GetExtension("clap.state");
            if (Extension == IntPtr.Zero) throw new NotSupportedException("Plugin does not implement clap.state.");
            var State = Marshal.PtrToStructure<ClapPluginState>(Extension);
            using var Stream = new StateInputStream(Bytes);
            if (Marshal.GetDelegateForFunctionPointer<ClapStateLoad>(State.Load)(PluginPointer, Stream.Pointer) == 0) throw new InvalidDataException("Plugin state load failed.");
        }

        public bool SetOfflineRenderMode()
        {
            var Extension = GetExtension("clap.render");
            if (Extension == IntPtr.Zero) return false;
            var Render = Marshal.PtrToStructure<ClapPluginRender>(Extension);
            return Marshal.GetDelegateForFunctionPointer<ClapRenderSet>(Render.Set)(PluginPointer, 1) != 0;
        }

        public void Activate(int SampleRate, int BlockSize)
        {
            if (Marshal.GetDelegateForFunctionPointer<ClapActivate>(Plugin.Activate)(PluginPointer, SampleRate, 1, (uint)BlockSize) == 0) throw new InvalidDataException("Plugin activation failed.");
            IsActive = true;
        }

        public void Deactivate()
        {
            if (!IsActive) return;
            Marshal.GetDelegateForFunctionPointer<ClapDeactivate>(Plugin.Deactivate)(PluginPointer);
            IsActive = false;
        }

        public void StartProcessing()
        {
            Host.IsAudioThread = true;
            if (Marshal.GetDelegateForFunctionPointer<ClapStartProcessing>(Plugin.StartProcessing)(PluginPointer) == 0)
            {
                Host.IsAudioThread = false;
                throw new InvalidDataException("Plugin start_processing failed.");
            }
            IsProcessing = true;
        }

        public void StopProcessing()
        {
            if (!IsProcessing) return;
            Marshal.GetDelegateForFunctionPointer<ClapStopProcessing>(Plugin.StopProcessing)(PluginPointer);
            Host.IsAudioThread = false;
            IsProcessing = false;
        }

        public uint? GetLatency() => GetUIntExtension("clap.latency");

        public uint? GetTail() => GetUIntExtension("clap.tail");

        public RenderedBlock ProcessBlock(long StartFrame, int Frames, IReadOnlyList<PluginEvent> Events, IReadOnlyDictionary<string, double>? Parameters, PluginTransportPoint? Transport, uint ChannelCount, int SampleRate,
            ReadOnlySpan<float> InputLeft = default, ReadOnlySpan<float> InputRight = default, uint InputChannelCount = 0)
        {
            var Left = new float[Frames];
            var Right = ChannelCount == 1 ? Left : new float[Frames];
            fixed (float* LeftPointer = Left)
            fixed (float* RightPointer = Right)
            fixed (float* InputLeftPointer = InputLeft)
            fixed (float* InputRightPointer = InputRight)
            {
                var Channels = stackalloc float*[2];
                Channels[0] = LeftPointer;
                Channels[1] = RightPointer;
                var Audio = new ClapAudioBuffer { Data32 = Channels, ChannelCount = ChannelCount };
                var InputChannels = stackalloc float*[2];
                InputChannels[0] = InputLeftPointer;
                InputChannels[1] = InputChannelCount == 1 ? InputLeftPointer : InputRightPointer;
                var InputAudio = new ClapAudioBuffer { Data32 = InputChannels, ChannelCount = InputChannelCount };
                using var InputEvents = new InputEventList(Events, Parameters, (ulong)StartFrame);
                using var OutputEvents = new OutputEventList();
                ClapEventTransport NativeTransport = default;
                var TransportPointer = (ClapEventTransport*)null;
                if (Transport is not null)
                {
                    NativeTransport.Header = new ClapEventHeader { Size = (uint)sizeof(ClapEventTransport), Type = 9 };
                    NativeTransport.Flags = 1u | 8u | (Transport.IsPlaying ? 16u : 0u);
                    NativeTransport.SongPositionBeats = ToFixedPoint(Transport.SongPositionBeats);
                    NativeTransport.SongPositionSeconds = ToFixedPoint(StartFrame / (double)SampleRate);
                    NativeTransport.Tempo = Transport.Tempo;
                    NativeTransport.TimeSignatureNumerator = checked((ushort)Transport.TimeSignatureNumerator);
                    NativeTransport.TimeSignatureDenominator = checked((ushort)Transport.TimeSignatureDenominator);
                    TransportPointer = &NativeTransport;
                }

                var Process = new ClapProcess
                {
                    SteadyTime = StartFrame,
                    FramesCount = (uint)Frames,
                    Transport = TransportPointer,
                    AudioOutputs = &Audio,
                    AudioOutputsCount = 1,
                    AudioInputs = InputChannelCount == 0 ? null : &InputAudio,
                    AudioInputsCount = InputChannelCount == 0 ? 0u : 1u,
                    InputEvents = (ClapInputEvents*)InputEvents.Pointer,
                    OutputEvents = (ClapOutputEvents*)OutputEvents.Pointer,
                };
                var Status = Marshal.GetDelegateForFunctionPointer<ClapProcessDelegate>(Plugin.Process)(PluginPointer, &Process);
                if (Status == 0) throw new InvalidDataException("Plugin process returned CLAP_PROCESS_ERROR.");
            }

            if (ChannelCount == 1) Right = (float[])Left.Clone();
            return new RenderedBlock(Left, Right);
        }

        public void Dispose()
        {
            if (IsDisposed) return;
            StopProcessing();
            Deactivate();
            Marshal.GetDelegateForFunctionPointer<ClapDestroy>(Plugin.Destroy)(PluginPointer);
            Host.Dispose();
            EntryDeinit();
            Module.Dispose();
            IsDisposed = true;
        }

        private IntPtr GetExtension(string Id)
        {
            using var IdUtf8 = new Utf8Allocation(Id);
            return Marshal.GetDelegateForFunctionPointer<ClapPluginGetExtension>(Plugin.GetExtension)(PluginPointer, IdUtf8.Pointer);
        }

        private uint? GetUIntExtension(string Id)
        {
            var Extension = GetExtension(Id);
            if (Extension == IntPtr.Zero) return null;
            var Get = Marshal.ReadIntPtr(Extension);
            return Marshal.GetDelegateForFunctionPointer<ClapUIntGet>(Get)(PluginPointer);
        }
    }

    private sealed record RenderedBlock(float[] Left, float[] Right);

    private sealed class InputEventList : IDisposable
    {
        private static readonly ClapEventsSize SizeCallback = GetSize;
        private static readonly ClapEventsGet GetCallback = Get;
        private readonly List<IntPtr> Events = [];
        private readonly GCHandle Handle;
        public IntPtr Pointer { get; }

        public InputEventList(IReadOnlyList<PluginEvent> Source, IReadOnlyDictionary<string, double>? Parameters, ulong BlockStart)
        {
            foreach (var Event in Source)
            {
                if (Event.Type == PluginEventType.ParameterValue)
                {
                    var Parameter = PluginEventPayloadCodec.ReadParameter(Event.Payload);
                    Add(new ClapEventParamValue
                    {
                        Header = new ClapEventHeader { Size = (uint)sizeof(ClapEventParamValue), Time = checked((uint)(Event.Frame - BlockStart)), Type = 5 },
                        ParameterId = Parameter.ParameterId,
                        NoteId = -1,
                        PortIndex = -1,
                        Channel = -1,
                        Key = -1,
                        Value = Parameter.Value,
                    });
                    continue;
                }
                if (Event.Type == PluginEventType.Midi)
                {
                    var Midi = PluginEventPayloadCodec.ReadMidi(Event.Payload);
                    Add(new ClapEventMidi
                    {
                        Header = new ClapEventHeader { Size = (uint)sizeof(ClapEventMidi), Time = checked((uint)(Event.Frame - BlockStart)), Type = 10 },
                        PortIndex = 0,
                        Data0 = Midi.Status,
                        Data1 = Midi.Data1,
                        Data2 = Midi.Data2,
                    });
                    continue;
                }
                if (Event.Type is not (PluginEventType.NoteOn or PluginEventType.NoteOff or PluginEventType.NoteChoke)) continue;
                var Note = PluginEventPayloadCodec.ReadNote(Event.Payload);
                var Native = new ClapEventNote
                {
                    Header = new ClapEventHeader { Size = (uint)sizeof(ClapEventNote), Time = checked((uint)(Event.Frame - BlockStart)), Type = Event.Type switch { PluginEventType.NoteOn => 0, PluginEventType.NoteOff => 1, _ => 2 } },
                    NoteId = Note.NoteId,
                    PortIndex = Note.PortIndex,
                    Channel = Note.Channel,
                    Key = Note.Key,
                    Velocity = Note.Velocity,
                };
                Add(Native);
            }

            if (Parameters is not null)
            {
                foreach (var Parameter in Parameters.OrderBy(Item => uint.Parse(Item.Key)))
                {
                    if (!uint.TryParse(Parameter.Key, out var Id) || !double.IsFinite(Parameter.Value)) throw new InvalidDataException("CLAP parameter keys must be uint IDs with finite plain values.");
                    var Native = new ClapEventParamValue
                    {
                        Header = new ClapEventHeader { Size = (uint)sizeof(ClapEventParamValue), Time = 0, Type = 5 },
                        ParameterId = Id,
                        NoteId = -1,
                        PortIndex = -1,
                        Channel = -1,
                        Key = -1,
                        Value = Parameter.Value,
                    };
                    Add(Native);
                }
            }

            Events.Sort((Left, Right) =>
            {
                var LeftHeader = (ClapEventHeader*)Left;
                var RightHeader = (ClapEventHeader*)Right;
                var TimeOrder = LeftHeader->Time.CompareTo(RightHeader->Time);
                return TimeOrder != 0 ? TimeOrder : GetEventPrecedence(LeftHeader->Type).CompareTo(GetEventPrecedence(RightHeader->Type));
            });
            Handle = GCHandle.Alloc(this);
            var NativeList = new ClapInputEvents { Context = GCHandle.ToIntPtr(Handle), Size = Marshal.GetFunctionPointerForDelegate(SizeCallback), Get = Marshal.GetFunctionPointerForDelegate(GetCallback) };
            Pointer = Marshal.AllocHGlobal(sizeof(ClapInputEvents));
            Marshal.StructureToPtr(NativeList, Pointer, false);
        }

        public void Dispose()
        {
            foreach (var Event in Events) Marshal.FreeHGlobal(Event);
            Marshal.FreeHGlobal(Pointer);
            Handle.Free();
        }

        private void Add<T>(T Event) where T : struct
        {
            var PointerValue = Marshal.AllocHGlobal(Marshal.SizeOf<T>());
            Marshal.StructureToPtr(Event, PointerValue, false);
            Events.Add(PointerValue);
        }

        private static uint GetSize(IntPtr ListPointer) => (uint)GetList(ListPointer).Events.Count;
        private static IntPtr Get(IntPtr ListPointer, uint Index)
        {
            var List = GetList(ListPointer);
            return Index < List.Events.Count ? List.Events[(int)Index] : IntPtr.Zero;
        }
        private static InputEventList GetList(IntPtr ListPointer)
        {
            var List = Marshal.PtrToStructure<ClapInputEvents>(ListPointer);
            return (InputEventList)GCHandle.FromIntPtr(List.Context).Target!;
        }
        private static int GetEventPrecedence(ushort Type) => Type switch { 1 or 2 => 0, 5 or 6 => 1, 0 or 4 => 2, _ => 3 };
    }

    private sealed class OutputEventList : IDisposable
    {
        private static readonly ClapEventsPush PushCallback = Push;
        public IntPtr Pointer { get; }
        public OutputEventList()
        {
            var Native = new ClapOutputEvents { TryPush = Marshal.GetFunctionPointerForDelegate(PushCallback) };
            Pointer = Marshal.AllocHGlobal(sizeof(ClapOutputEvents));
            Marshal.StructureToPtr(Native, Pointer, false);
        }
        public void Dispose() => Marshal.FreeHGlobal(Pointer);
        private static byte Push(IntPtr List, IntPtr Event) => 1;
    }

    private sealed class StateOutputStream : IDisposable
    {
        private static readonly ClapStreamWrite WriteCallback = Write;
        private readonly MemoryStream Stream = new();
        private readonly GCHandle Handle;
        public IntPtr Pointer { get; }
        private readonly int MaximumBytes;
        public StateOutputStream(int MaximumBytesValue)
        {
            MaximumBytes = MaximumBytesValue;
            Handle = GCHandle.Alloc(this);
            var Native = new ClapOutputStream { Context = GCHandle.ToIntPtr(Handle), Write = Marshal.GetFunctionPointerForDelegate(WriteCallback) };
            Pointer = Marshal.AllocHGlobal(sizeof(ClapOutputStream));
            Marshal.StructureToPtr(Native, Pointer, false);
        }
        public byte[] ToArray() => Stream.ToArray();
        public void Dispose() { Marshal.FreeHGlobal(Pointer); Handle.Free(); Stream.Dispose(); }
        private static long Write(IntPtr StreamPointer, IntPtr Buffer, ulong Size)
        {
            var Native = Marshal.PtrToStructure<ClapOutputStream>(StreamPointer);
            var Target = (StateOutputStream)GCHandle.FromIntPtr(Native.Context).Target!;
            if (Size > int.MaxValue || Target.Stream.Length + (long)Size > Target.MaximumBytes) return -1;
            var Bytes = new byte[(int)Size];
            Marshal.Copy(Buffer, Bytes, 0, Bytes.Length);
            Target.Stream.Write(Bytes);
            return Bytes.Length;
        }
    }

    private sealed class StateInputStream : IDisposable
    {
        private static readonly ClapStreamRead ReadCallback = Read;
        private readonly MemoryStream Stream;
        private readonly GCHandle Handle;
        public IntPtr Pointer { get; }
        public StateInputStream(byte[] Bytes)
        {
            Stream = new MemoryStream(Bytes, false);
            Handle = GCHandle.Alloc(this);
            var Native = new ClapInputStream { Context = GCHandle.ToIntPtr(Handle), Read = Marshal.GetFunctionPointerForDelegate(ReadCallback) };
            Pointer = Marshal.AllocHGlobal(sizeof(ClapInputStream));
            Marshal.StructureToPtr(Native, Pointer, false);
        }
        public void Dispose() { Marshal.FreeHGlobal(Pointer); Handle.Free(); Stream.Dispose(); }
        private static long Read(IntPtr StreamPointer, IntPtr Buffer, ulong Size)
        {
            var Native = Marshal.PtrToStructure<ClapInputStream>(StreamPointer);
            var Target = (StateInputStream)GCHandle.FromIntPtr(Native.Context).Target!;
            var Count = (int)Math.Min(Size, (ulong)Math.Min(int.MaxValue, Target.Stream.Length - Target.Stream.Position));
            var Bytes = new byte[Count];
            var Read = Target.Stream.Read(Bytes);
            if (Read > 0) Marshal.Copy(Bytes, 0, Buffer, Read);
            return Read;
        }
    }

    private sealed class HostContext : IDisposable
    {
        private static readonly ClapHostGetExtension GetExtensionCallback = GetExtension;
        private static readonly ClapHostRequest RequestCallback = Request;
        private static readonly ClapThreadCheck CheckMainCallback = CheckMain;
        private static readonly ClapThreadCheck CheckAudioCallback = CheckAudio;
        private readonly GCHandle Handle;
        private readonly Utf8Allocation Name = new("MusicMCP");
        private readonly Utf8Allocation Vendor = new("MusicMCP");
        private readonly Utf8Allocation Url = new("https://github.com/gmoddev/MusicMCP");
        private readonly Utf8Allocation Version = new("14C");
        private readonly Utf8Allocation ThreadCheckName = new("clap.thread-check");
        private readonly IntPtr ThreadCheckPointer;
        public IntPtr Pointer { get; }
        public bool IsAudioThread { get; set; }
        private readonly int MainThreadId = Environment.CurrentManagedThreadId;

        public HostContext()
        {
            Handle = GCHandle.Alloc(this);
            var ThreadCheck = new ClapHostThreadCheck { IsMainThread = Marshal.GetFunctionPointerForDelegate(CheckMainCallback), IsAudioThread = Marshal.GetFunctionPointerForDelegate(CheckAudioCallback) };
            ThreadCheckPointer = Marshal.AllocHGlobal(sizeof(ClapHostThreadCheck));
            Marshal.StructureToPtr(ThreadCheck, ThreadCheckPointer, false);
            var Host = new ClapHost
            {
                Version = new ClapVersion { Major = 1, Minor = 2, Revision = 10 },
                HostData = GCHandle.ToIntPtr(Handle),
                Name = Name.Pointer,
                Vendor = Vendor.Pointer,
                Url = Url.Pointer,
                VersionString = Version.Pointer,
                GetExtension = Marshal.GetFunctionPointerForDelegate(GetExtensionCallback),
                RequestRestart = Marshal.GetFunctionPointerForDelegate(RequestCallback),
                RequestProcess = Marshal.GetFunctionPointerForDelegate(RequestCallback),
                RequestCallback = Marshal.GetFunctionPointerForDelegate(RequestCallback),
            };
            Pointer = Marshal.AllocHGlobal(sizeof(ClapHost));
            Marshal.StructureToPtr(Host, Pointer, false);
        }

        public void Dispose()
        {
            Marshal.FreeHGlobal(Pointer);
            Marshal.FreeHGlobal(ThreadCheckPointer);
            Handle.Free();
            Name.Dispose(); Vendor.Dispose(); Url.Dispose(); Version.Dispose(); ThreadCheckName.Dispose();
        }

        private static IntPtr GetExtension(IntPtr HostPointer, IntPtr Id)
        {
            var Context = GetContext(HostPointer);
            return string.Equals(Marshal.PtrToStringUTF8(Id), "clap.thread-check", StringComparison.Ordinal) ? Context.ThreadCheckPointer : IntPtr.Zero;
        }
        private static void Request(IntPtr HostPointer) { }
        private static byte CheckMain(IntPtr HostPointer) => GetContext(HostPointer).MainThreadId == Environment.CurrentManagedThreadId ? (byte)1 : (byte)0;
        private static byte CheckAudio(IntPtr HostPointer) => GetContext(HostPointer).IsAudioThread ? (byte)1 : (byte)0;
        private static HostContext GetContext(IntPtr HostPointer)
        {
            var Host = Marshal.PtrToStructure<ClapHost>(HostPointer);
            return (HostContext)GCHandle.FromIntPtr(Host.HostData).Target!;
        }
    }

    private sealed class Utf8Allocation : IDisposable
    {
        public IntPtr Pointer { get; }
        public Utf8Allocation(string Value) => Pointer = Marshal.StringToCoTaskMemUTF8(Value);
        public void Dispose() => Marshal.FreeCoTaskMem(Pointer);
    }

    private static string ReadFixed(byte* Pointer, int Capacity)
    {
        var Length = 0;
        while (Length < Capacity && Pointer[Length] != 0) Length++;
        return Marshal.PtrToStringUTF8((IntPtr)Pointer, Length) ?? string.Empty;
    }
    private static string? ReadNullableFixed(byte* Pointer, int Capacity) { var Value = ReadFixed(Pointer, Capacity); return Value.Length == 0 ? null : Value; }
    private static long ToFixedPoint(double Value) => checked((long)Math.Round(Value * (1L << 31), MidpointRounding.ToEven));

    [StructLayout(LayoutKind.Sequential)] private struct ClapVersion { public uint Major, Minor, Revision; }
    [StructLayout(LayoutKind.Sequential)] private struct ClapPluginEntry { public ClapVersion Version; public IntPtr Init, Deinit, GetFactory; }
    [StructLayout(LayoutKind.Sequential)] private struct ClapPluginFactory { public IntPtr GetPluginCount, GetPluginDescriptor, CreatePlugin; }
    [StructLayout(LayoutKind.Sequential)] private struct ClapPlugin { public IntPtr Descriptor, PluginData, Init, Destroy, Activate, Deactivate, StartProcessing, StopProcessing, Reset, Process, GetExtension, OnMainThread; }
    [StructLayout(LayoutKind.Sequential)] private struct ClapHost { public ClapVersion Version; public IntPtr HostData, Name, Vendor, Url, VersionString, GetExtension, RequestRestart, RequestProcess, RequestCallback; }
    [StructLayout(LayoutKind.Sequential)] private struct ClapHostThreadCheck { public IntPtr IsMainThread, IsAudioThread; }
    [StructLayout(LayoutKind.Sequential)] private struct ClapPluginParams { public IntPtr Count, GetInfo, GetValue, ValueToText, TextToValue, Flush; }
    [StructLayout(LayoutKind.Sequential)] private struct ClapParamInfo { public uint Id, Flags; public IntPtr Cookie; public fixed byte Name[256]; public fixed byte Module[1024]; public double Minimum, Maximum, DefaultValue; }
    [StructLayout(LayoutKind.Sequential)] private struct ClapPluginAudioPorts { public IntPtr Count, Get; }
    [StructLayout(LayoutKind.Sequential)] private struct ClapAudioPortInfo { public uint Id; public fixed byte Name[256]; public uint Flags, ChannelCount; public IntPtr PortType; public uint InPlacePair; }
    [StructLayout(LayoutKind.Sequential)] private struct ClapPluginNotePorts { public IntPtr Count, Get; }
    [StructLayout(LayoutKind.Sequential)] private struct ClapNotePortInfo { public uint Id, SupportedDialects, PreferredDialect; public fixed byte Name[256]; }
    [StructLayout(LayoutKind.Sequential)] private struct ClapPluginState { public IntPtr Save, Load; }
    [StructLayout(LayoutKind.Sequential)] private struct ClapPluginRender { public IntPtr HasHardRealtimeRequirement, Set; }
    [StructLayout(LayoutKind.Sequential)] private struct ClapInputStream { public IntPtr Context, Read; }
    [StructLayout(LayoutKind.Sequential)] private struct ClapOutputStream { public IntPtr Context, Write; }
    [StructLayout(LayoutKind.Sequential)] private struct ClapEventHeader { public uint Size, Time; public ushort SpaceId, Type; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)] private struct ClapEventNote { public ClapEventHeader Header; public int NoteId; public short PortIndex, Channel, Key; public double Velocity; }
    [StructLayout(LayoutKind.Sequential)] private struct ClapEventMidi { public ClapEventHeader Header; public ushort PortIndex; public byte Data0, Data1, Data2; }
    [StructLayout(LayoutKind.Sequential)] private struct ClapEventParamValue { public ClapEventHeader Header; public uint ParameterId; public IntPtr Cookie; public int NoteId; public short PortIndex, Channel, Key; public double Value; }
    [StructLayout(LayoutKind.Sequential)] private struct ClapInputEvents { public IntPtr Context, Size, Get; }
    [StructLayout(LayoutKind.Sequential)] private struct ClapOutputEvents { public IntPtr Context, TryPush; }
    [StructLayout(LayoutKind.Sequential)] private struct ClapAudioBuffer { public float** Data32; public double** Data64; public uint ChannelCount, Latency; public ulong ConstantMask; }
    [StructLayout(LayoutKind.Sequential)] private struct ClapProcess { public long SteadyTime; public uint FramesCount; public ClapEventTransport* Transport; public ClapAudioBuffer* AudioInputs, AudioOutputs; public uint AudioInputsCount, AudioOutputsCount; public ClapInputEvents* InputEvents; public ClapOutputEvents* OutputEvents; }
    [StructLayout(LayoutKind.Sequential)] private struct ClapEventTransport { public ClapEventHeader Header; public uint Flags; public long SongPositionBeats, SongPositionSeconds; public double Tempo, TempoIncrement; public long LoopStartBeats, LoopEndBeats, LoopStartSeconds, LoopEndSeconds, BarStart; public int BarNumber; public ushort TimeSignatureNumerator, TimeSignatureDenominator; }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte ClapEntryInit(IntPtr Path);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ClapDeinit();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr ClapGetFactory(IntPtr Id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr ClapCreatePlugin(IntPtr Factory, IntPtr Host, IntPtr Id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte ClapPluginInit(IntPtr Plugin);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ClapDestroy(IntPtr Plugin);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte ClapActivate(IntPtr Plugin, double SampleRate, uint MinimumFrames, uint MaximumFrames);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ClapDeactivate(IntPtr Plugin);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte ClapStartProcessing(IntPtr Plugin);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ClapStopProcessing(IntPtr Plugin);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr ClapPluginGetExtension(IntPtr Plugin, IntPtr Id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ClapProcessDelegate(IntPtr Plugin, ClapProcess* Process);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint ClapUIntGet(IntPtr Plugin);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint ClapParamsCount(IntPtr Plugin);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte ClapParamsGetInfo(IntPtr Plugin, uint Index, ClapParamInfo* Info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte ClapParamsGetValue(IntPtr Plugin, uint Id, double* Value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte ClapParamsValueToText(IntPtr Plugin, uint Id, double Value, byte* Buffer, uint Capacity);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint ClapAudioPortsCount(IntPtr Plugin, byte IsInput);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte ClapAudioPortsGet(IntPtr Plugin, uint Index, byte IsInput, ClapAudioPortInfo* Info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint ClapNotePortsCount(IntPtr Plugin, byte IsInput);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte ClapNotePortsGet(IntPtr Plugin, uint Index, byte IsInput, ClapNotePortInfo* Info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte ClapStateSave(IntPtr Plugin, IntPtr Stream);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte ClapStateLoad(IntPtr Plugin, IntPtr Stream);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte ClapRenderSet(IntPtr Plugin, int Mode);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint ClapEventsSize(IntPtr List);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr ClapEventsGet(IntPtr List, uint Index);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte ClapEventsPush(IntPtr List, IntPtr Event);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate long ClapStreamWrite(IntPtr Stream, IntPtr Buffer, ulong Size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate long ClapStreamRead(IntPtr Stream, IntPtr Buffer, ulong Size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr ClapHostGetExtension(IntPtr Host, IntPtr Id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ClapHostRequest(IntPtr Host);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte ClapThreadCheck(IntPtr Host);
}
