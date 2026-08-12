#include <math.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#if defined(_WIN32)
#define CLAP_EXPORT __declspec(dllexport)
#define CLAP_ABI __cdecl
#else
#define CLAP_EXPORT __attribute__((visibility("default")))
#define CLAP_ABI
#endif

#define CLAP_INVALID_ID UINT32_MAX
#define CLAP_NAME_SIZE 256
#define CLAP_PATH_SIZE 1024
#define CLAP_EVENT_NOTE_ON 0
#define CLAP_EVENT_NOTE_OFF 1
#define CLAP_EVENT_NOTE_CHOKE 2
#define CLAP_EVENT_PARAM_VALUE 5
#define CLAP_PROCESS_CONTINUE 1
#define PI 3.14159265358979323846

typedef struct ClapVersion { uint32_t Major, Minor, Revision; } ClapVersion;
typedef struct ClapHost ClapHost;
typedef struct ClapPlugin ClapPlugin;

typedef struct ClapPluginDescriptor {
    ClapVersion Version;
    const char *Id, *Name, *Vendor, *Url, *ManualUrl, *SupportUrl, *PluginVersion, *Description;
    const char *const *Features;
} ClapPluginDescriptor;

typedef struct ClapEventHeader { uint32_t Size, Time; uint16_t SpaceId, Type; uint32_t Flags; } ClapEventHeader;
typedef struct ClapEventNote { ClapEventHeader Header; int32_t NoteId; int16_t PortIndex, Channel, Key; double Velocity; } ClapEventNote;
typedef struct ClapEventParamValue { ClapEventHeader Header; uint32_t ParameterId; void *Cookie; int32_t NoteId; int16_t PortIndex, Channel, Key; double Value; } ClapEventParamValue;
typedef struct ClapInputEvents { void *Context; uint32_t(CLAP_ABI *Size)(const struct ClapInputEvents *List); const ClapEventHeader *(CLAP_ABI *Get)(const struct ClapInputEvents *List, uint32_t Index); } ClapInputEvents;
typedef struct ClapOutputEvents { void *Context; bool(CLAP_ABI *TryPush)(const struct ClapOutputEvents *List, const ClapEventHeader *Event); } ClapOutputEvents;
typedef struct ClapAudioBuffer { float **Data32; double **Data64; uint32_t ChannelCount, Latency; uint64_t ConstantMask; } ClapAudioBuffer;
typedef struct ClapEventTransport {
    ClapEventHeader Header; uint32_t Flags; int64_t SongPositionBeats, SongPositionSeconds; double Tempo, TempoIncrement;
    int64_t LoopStartBeats, LoopEndBeats, LoopStartSeconds, LoopEndSeconds, BarStart; int32_t BarNumber; uint16_t TimeSignatureNumerator, TimeSignatureDenominator;
} ClapEventTransport;
typedef struct ClapProcess {
    int64_t SteadyTime; uint32_t FramesCount; const ClapEventTransport *Transport; const ClapAudioBuffer *AudioInputs; ClapAudioBuffer *AudioOutputs;
    uint32_t AudioInputsCount, AudioOutputsCount; const ClapInputEvents *InputEvents; const ClapOutputEvents *OutputEvents;
} ClapProcess;

struct ClapPlugin {
    const ClapPluginDescriptor *Descriptor; void *PluginData;
    bool(CLAP_ABI *Init)(const ClapPlugin *Plugin); void(CLAP_ABI *Destroy)(const ClapPlugin *Plugin);
    bool(CLAP_ABI *Activate)(const ClapPlugin *Plugin, double SampleRate, uint32_t MinimumFrames, uint32_t MaximumFrames);
    void(CLAP_ABI *Deactivate)(const ClapPlugin *Plugin); bool(CLAP_ABI *StartProcessing)(const ClapPlugin *Plugin);
    void(CLAP_ABI *StopProcessing)(const ClapPlugin *Plugin); void(CLAP_ABI *Reset)(const ClapPlugin *Plugin);
    int32_t(CLAP_ABI *Process)(const ClapPlugin *Plugin, const ClapProcess *Process);
    const void *(CLAP_ABI *GetExtension)(const ClapPlugin *Plugin, const char *Id); void(CLAP_ABI *OnMainThread)(const ClapPlugin *Plugin);
};

typedef struct ClapPluginFactory {
    uint32_t(CLAP_ABI *GetPluginCount)(const struct ClapPluginFactory *Factory);
    const ClapPluginDescriptor *(CLAP_ABI *GetPluginDescriptor)(const struct ClapPluginFactory *Factory, uint32_t Index);
    const ClapPlugin *(CLAP_ABI *CreatePlugin)(const struct ClapPluginFactory *Factory, const ClapHost *Host, const char *PluginId);
} ClapPluginFactory;
typedef struct ClapPluginEntry { ClapVersion Version; bool(CLAP_ABI *Init)(const char *PluginPath); void(CLAP_ABI *Deinit)(void); const void *(CLAP_ABI *GetFactory)(const char *FactoryId); } ClapPluginEntry;

typedef struct ClapParamInfo { uint32_t Id, Flags; void *Cookie; char Name[CLAP_NAME_SIZE]; char Module[CLAP_PATH_SIZE]; double Minimum, Maximum, DefaultValue; } ClapParamInfo;
typedef struct ClapPluginParams {
    uint32_t(CLAP_ABI *Count)(const ClapPlugin *Plugin); bool(CLAP_ABI *GetInfo)(const ClapPlugin *Plugin, uint32_t Index, ClapParamInfo *Info);
    bool(CLAP_ABI *GetValue)(const ClapPlugin *Plugin, uint32_t Id, double *Value); bool(CLAP_ABI *ValueToText)(const ClapPlugin *Plugin, uint32_t Id, double Value, char *Buffer, uint32_t Capacity);
    bool(CLAP_ABI *TextToValue)(const ClapPlugin *Plugin, uint32_t Id, const char *Text, double *Value); void(CLAP_ABI *Flush)(const ClapPlugin *Plugin, const ClapInputEvents *Input, const ClapOutputEvents *Output);
} ClapPluginParams;
typedef struct ClapAudioPortInfo { uint32_t Id; char Name[CLAP_NAME_SIZE]; uint32_t Flags, ChannelCount; const char *PortType; uint32_t InPlacePair; } ClapAudioPortInfo;
typedef struct ClapPluginAudioPorts { uint32_t(CLAP_ABI *Count)(const ClapPlugin *Plugin, bool IsInput); bool(CLAP_ABI *Get)(const ClapPlugin *Plugin, uint32_t Index, bool IsInput, ClapAudioPortInfo *Info); } ClapPluginAudioPorts;
typedef struct ClapNotePortInfo { uint32_t Id, SupportedDialects, PreferredDialect; char Name[CLAP_NAME_SIZE]; } ClapNotePortInfo;
typedef struct ClapPluginNotePorts { uint32_t(CLAP_ABI *Count)(const ClapPlugin *Plugin, bool IsInput); bool(CLAP_ABI *Get)(const ClapPlugin *Plugin, uint32_t Index, bool IsInput, ClapNotePortInfo *Info); } ClapPluginNotePorts;
typedef struct ClapInputStream { void *Context; int64_t(CLAP_ABI *Read)(const struct ClapInputStream *Stream, void *Buffer, uint64_t Size); } ClapInputStream;
typedef struct ClapOutputStream { void *Context; int64_t(CLAP_ABI *Write)(const struct ClapOutputStream *Stream, const void *Buffer, uint64_t Size); } ClapOutputStream;
typedef struct ClapPluginState { bool(CLAP_ABI *Save)(const ClapPlugin *Plugin, const ClapOutputStream *Stream); bool(CLAP_ABI *Load)(const ClapPlugin *Plugin, const ClapInputStream *Stream); } ClapPluginState;
typedef struct ClapPluginSingleUInt { uint32_t(CLAP_ABI *Get)(const ClapPlugin *Plugin); } ClapPluginSingleUInt;
typedef struct ClapPluginRender { bool(CLAP_ABI *HasHardRealtimeRequirement)(const ClapPlugin *Plugin); bool(CLAP_ABI *Set)(const ClapPlugin *Plugin, int32_t Mode); } ClapPluginRender;

typedef struct ProbePlugin {
    ClapPlugin Plugin;
    double SampleRate, Phase, Gain, Velocity;
    int32_t Key, TailRemaining;
    bool Active;
    bool IsEffect;
    float Delay[32];
    uint32_t DelayIndex;
} ProbePlugin;

static const char *const InstrumentFeatures[] = { "instrument", "synthesizer", "stereo", 0 };
static const char *const EffectFeatures[] = { "audio-effect", "utility", "stereo", 0 };
static const ClapPluginDescriptor Descriptors[] = {
    { { 1, 2, 10 }, "org.musicmcp.fixture.instrument", "MusicMCP Probe Instrument", "MusicMCP", "https://github.com/gmoddev/MusicMCP", "", "", "1.0.0", "Deterministic oscillator fixture with state, latency, and tail.", InstrumentFeatures },
    { { 1, 2, 10 }, "org.musicmcp.fixture.effect", "MusicMCP Probe Effect", "MusicMCP", "https://github.com/gmoddev/MusicMCP", "", "", "1.0.0", "Descriptor-only effect fixture.", EffectFeatures }
};

static ProbePlugin *GetProbe(const ClapPlugin *Plugin) { return (ProbePlugin *)Plugin->PluginData; }
static bool CLAP_ABI PluginInit(const ClapPlugin *Plugin) { (void)Plugin; return true; }
static void CLAP_ABI PluginDestroy(const ClapPlugin *Plugin) { free(GetProbe(Plugin)); }
static bool CLAP_ABI PluginActivate(const ClapPlugin *Plugin, double SampleRate, uint32_t MinimumFrames, uint32_t MaximumFrames) { ProbePlugin *Probe = GetProbe(Plugin); (void)MinimumFrames; (void)MaximumFrames; Probe->SampleRate = SampleRate; return SampleRate > 0; }
static void CLAP_ABI PluginDeactivate(const ClapPlugin *Plugin) { (void)Plugin; }
static bool CLAP_ABI PluginStart(const ClapPlugin *Plugin) { (void)Plugin; return true; }
static void CLAP_ABI PluginStop(const ClapPlugin *Plugin) { (void)Plugin; }
static void CLAP_ABI PluginReset(const ClapPlugin *Plugin) { ProbePlugin *Probe = GetProbe(Plugin); Probe->Phase = 0; Probe->Active = false; Probe->TailRemaining = 0; Probe->DelayIndex = 0; memset(Probe->Delay, 0, sizeof(Probe->Delay)); }

static void ApplyEvent(ProbePlugin *Probe, const ClapEventHeader *Header)
{
    if (Header->Type == CLAP_EVENT_NOTE_ON) {
        const ClapEventNote *Note = (const ClapEventNote *)Header;
        Probe->Key = Note->Key; Probe->Velocity = Note->Velocity; Probe->Active = true; Probe->TailRemaining = 128;
    } else if (Header->Type == CLAP_EVENT_NOTE_OFF || Header->Type == CLAP_EVENT_NOTE_CHOKE) {
        Probe->Active = false; Probe->TailRemaining = Header->Type == CLAP_EVENT_NOTE_CHOKE ? 0 : 128;
    } else if (Header->Type == CLAP_EVENT_PARAM_VALUE) {
        const ClapEventParamValue *Value = (const ClapEventParamValue *)Header;
        if (Value->ParameterId == 1) Probe->Gain = Value->Value;
    }
}

static int32_t CLAP_ABI PluginProcess(const ClapPlugin *Plugin, const ClapProcess *Process)
{
    ProbePlugin *Probe = GetProbe(Plugin);
    uint32_t EventIndex = 0, EventCount = Process->InputEvents ? Process->InputEvents->Size(Process->InputEvents) : 0;
    float *Left = Process->AudioOutputs[0].Data32[0];
    float *Right = Process->AudioOutputs[0].Data32[1];
    const float *InputLeft = Probe->IsEffect && Process->AudioInputsCount > 0 ? Process->AudioInputs[0].Data32[0] : 0;
    const float *InputRight = Probe->IsEffect && Process->AudioInputsCount > 0 ? Process->AudioInputs[0].Data32[1] : 0;
    for (uint32_t Frame = 0; Frame < Process->FramesCount; ++Frame) {
        while (EventIndex < EventCount) {
            const ClapEventHeader *Header = Process->InputEvents->Get(Process->InputEvents, EventIndex);
            if (!Header || Header->Time > Frame) break;
            ApplyEvent(Probe, Header); ++EventIndex;
        }
        double Envelope = Probe->Active ? 1.0 : Probe->TailRemaining > 0 ? Probe->TailRemaining / 128.0 : 0.0;
        double Frequency = 440.0 * pow(2.0, (Probe->Key - 69) / 12.0);
        float Sample = Probe->IsEffect
            ? (float)(((InputLeft ? InputLeft[Frame] : 0.0f) + (InputRight ? InputRight[Frame] : 0.0f)) * 0.5 * Probe->Gain)
            : (float)(sin(Probe->Phase) * Probe->Gain * Probe->Velocity * Envelope);
#if defined(MUSICMCP_FIXTURE_NAN)
        Sample = NAN;
#endif
        Probe->Phase += 2.0 * PI * Frequency / Probe->SampleRate;
        if (Probe->Phase >= 2.0 * PI) Probe->Phase -= 2.0 * PI;
        if (!Probe->Active && Probe->TailRemaining > 0) --Probe->TailRemaining;
        Left[Frame] = Right[Frame] = Probe->Delay[Probe->DelayIndex];
        Probe->Delay[Probe->DelayIndex] = Sample;
        Probe->DelayIndex = (Probe->DelayIndex + 1) % 32;
    }
    return CLAP_PROCESS_CONTINUE;
}

static uint32_t CLAP_ABI ParamsCount(const ClapPlugin *Plugin) { (void)Plugin; return 1; }
static bool CLAP_ABI ParamsGetInfo(const ClapPlugin *Plugin, uint32_t Index, ClapParamInfo *Info) { (void)Plugin; if (Index != 0) return false; memset(Info, 0, sizeof(*Info)); Info->Id = 1; Info->Flags = 1u << 5; strcpy_s(Info->Name, CLAP_NAME_SIZE, "Gain"); strcpy_s(Info->Module, CLAP_PATH_SIZE, "Output"); Info->Minimum = 0; Info->Maximum = 1; Info->DefaultValue = 0.2; return true; }
static bool CLAP_ABI ParamsGetValue(const ClapPlugin *Plugin, uint32_t Id, double *Value) { if (Id != 1) return false; *Value = GetProbe(Plugin)->Gain; return true; }
static bool CLAP_ABI ParamsValueToText(const ClapPlugin *Plugin, uint32_t Id, double Value, char *Buffer, uint32_t Capacity) { (void)Plugin; if (Id != 1 || Capacity == 0) return false; return snprintf(Buffer, Capacity, "%.3f", Value) > 0; }
static bool CLAP_ABI ParamsTextToValue(const ClapPlugin *Plugin, uint32_t Id, const char *Text, double *Value) { (void)Plugin; if (Id != 1) return false; *Value = atof(Text); return true; }
static void CLAP_ABI ParamsFlush(const ClapPlugin *Plugin, const ClapInputEvents *Input, const ClapOutputEvents *Output) { (void)Output; if (!Input) return; for (uint32_t Index = 0; Index < Input->Size(Input); ++Index) ApplyEvent(GetProbe(Plugin), Input->Get(Input, Index)); }
static const ClapPluginParams ParamsExtension = { ParamsCount, ParamsGetInfo, ParamsGetValue, ParamsValueToText, ParamsTextToValue, ParamsFlush };

static uint32_t CLAP_ABI AudioPortsCount(const ClapPlugin *Plugin, bool IsInput) { return IsInput ? (GetProbe(Plugin)->IsEffect ? 1 : 0) : 1; }
static bool CLAP_ABI AudioPortsGet(const ClapPlugin *Plugin, uint32_t Index, bool IsInput, ClapAudioPortInfo *Info) { if (Index != 0 || (IsInput && !GetProbe(Plugin)->IsEffect)) return false; memset(Info, 0, sizeof(*Info)); Info->Id = 0; strcpy_s(Info->Name, CLAP_NAME_SIZE, IsInput ? "Stereo Input" : "Stereo Output"); Info->Flags = 1; Info->ChannelCount = 2; Info->PortType = "stereo"; Info->InPlacePair = CLAP_INVALID_ID; return true; }
static const ClapPluginAudioPorts AudioPortsExtension = { AudioPortsCount, AudioPortsGet };
static uint32_t CLAP_ABI NotePortsCount(const ClapPlugin *Plugin, bool IsInput) { return IsInput && !GetProbe(Plugin)->IsEffect ? 1 : 0; }
static bool CLAP_ABI NotePortsGet(const ClapPlugin *Plugin, uint32_t Index, bool IsInput, ClapNotePortInfo *Info) { if (!IsInput || Index != 0 || GetProbe(Plugin)->IsEffect) return false; memset(Info, 0, sizeof(*Info)); Info->Id = 0; Info->SupportedDialects = 1; Info->PreferredDialect = 1; strcpy_s(Info->Name, CLAP_NAME_SIZE, "Notes"); return true; }
static const ClapPluginNotePorts NotePortsExtension = { NotePortsCount, NotePortsGet };

static bool CLAP_ABI StateSave(const ClapPlugin *Plugin, const ClapOutputStream *Stream) { double Gain = GetProbe(Plugin)->Gain; const uint8_t *Bytes = (const uint8_t *)&Gain; uint64_t Offset = 0; while (Offset < sizeof(Gain)) { int64_t Written = Stream->Write(Stream, Bytes + Offset, sizeof(Gain) - Offset); if (Written <= 0) return false; Offset += (uint64_t)Written; } return true; }
static bool CLAP_ABI StateLoad(const ClapPlugin *Plugin, const ClapInputStream *Stream) { double Gain = 0; uint8_t *Bytes = (uint8_t *)&Gain; uint64_t Offset = 0; while (Offset < sizeof(Gain)) { int64_t Read = Stream->Read(Stream, Bytes + Offset, sizeof(Gain) - Offset); if (Read <= 0) return false; Offset += (uint64_t)Read; } if (!isfinite(Gain) || Gain < 0 || Gain > 1) return false; GetProbe(Plugin)->Gain = Gain; return true; }
static const ClapPluginState StateExtension = { StateSave, StateLoad };
static uint32_t CLAP_ABI LatencyGet(const ClapPlugin *Plugin) { (void)Plugin; return 32; }
static uint32_t CLAP_ABI TailGet(const ClapPlugin *Plugin) { (void)Plugin; return 128; }
static const ClapPluginSingleUInt LatencyExtension = { LatencyGet };
static const ClapPluginSingleUInt TailExtension = { TailGet };
static bool CLAP_ABI RenderHardRequirement(const ClapPlugin *Plugin) { (void)Plugin; return false; }
static bool CLAP_ABI RenderSet(const ClapPlugin *Plugin, int32_t Mode) { (void)Plugin; return Mode == 0 || Mode == 1; }
static const ClapPluginRender RenderExtension = { RenderHardRequirement, RenderSet };

static const void *CLAP_ABI PluginGetExtension(const ClapPlugin *Plugin, const char *Id) { (void)Plugin; if (!strcmp(Id, "clap.params")) return &ParamsExtension; if (!strcmp(Id, "clap.audio-ports")) return &AudioPortsExtension; if (!strcmp(Id, "clap.note-ports")) return &NotePortsExtension; if (!strcmp(Id, "clap.state")) return &StateExtension; if (!strcmp(Id, "clap.latency")) return &LatencyExtension; if (!strcmp(Id, "clap.tail")) return &TailExtension; if (!strcmp(Id, "clap.render")) return &RenderExtension; return 0; }
static void CLAP_ABI PluginOnMainThread(const ClapPlugin *Plugin) { (void)Plugin; }

static bool CLAP_ABI EntryInit(const char *PluginPath) {
#if defined(MUSICMCP_FIXTURE_HANG)
    static volatile int KeepHanging = 1; while (KeepHanging) { }
#elif defined(MUSICMCP_FIXTURE_CRASH)
    *(volatile int *)0 = 1;
#endif
    return PluginPath != 0 && PluginPath[0] != 0;
}
static void CLAP_ABI EntryDeinit(void) { }
static uint32_t CLAP_ABI GetPluginCount(const ClapPluginFactory *Factory) { (void)Factory; return 2; }
static const ClapPluginDescriptor *CLAP_ABI GetPluginDescriptor(const ClapPluginFactory *Factory, uint32_t Index) { (void)Factory; return Index < 2 ? &Descriptors[Index] : 0; }
static const ClapPlugin *CLAP_ABI CreatePlugin(const ClapPluginFactory *Factory, const ClapHost *Host, const char *PluginId) {
    (void)Factory; (void)Host; uint32_t DescriptorIndex = !strcmp(PluginId, Descriptors[0].Id) ? 0 : !strcmp(PluginId, Descriptors[1].Id) ? 1 : UINT32_MAX; if (DescriptorIndex == UINT32_MAX) return 0;
    ProbePlugin *Probe = (ProbePlugin *)calloc(1, sizeof(ProbePlugin)); if (!Probe) return 0;
    Probe->Gain = 0.2; Probe->Velocity = 1; Probe->Key = 69; Probe->IsEffect = DescriptorIndex == 1; Probe->Plugin.Descriptor = &Descriptors[DescriptorIndex]; Probe->Plugin.PluginData = Probe;
    Probe->Plugin.Init = PluginInit; Probe->Plugin.Destroy = PluginDestroy; Probe->Plugin.Activate = PluginActivate; Probe->Plugin.Deactivate = PluginDeactivate;
    Probe->Plugin.StartProcessing = PluginStart; Probe->Plugin.StopProcessing = PluginStop; Probe->Plugin.Reset = PluginReset; Probe->Plugin.Process = PluginProcess;
    Probe->Plugin.GetExtension = PluginGetExtension; Probe->Plugin.OnMainThread = PluginOnMainThread; return &Probe->Plugin;
}
static const ClapPluginFactory Factory = { GetPluginCount, GetPluginDescriptor, CreatePlugin };
static const void *CLAP_ABI GetFactory(const char *FactoryId) { return FactoryId && !strcmp(FactoryId, "clap.plugin-factory") ? &Factory : 0; }
CLAP_EXPORT const ClapPluginEntry clap_entry = { { 1, 2, 10 }, EntryInit, EntryDeinit, GetFactory };
