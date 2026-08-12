#include "public.sdk/source/vst/hosting/module.h"
#include "public.sdk/source/vst/hosting/plugprovider.h"
#include "public.sdk/source/vst/hosting/hostclasses.h"
#include "public.sdk/source/vst/hosting/processdata.h"
#include "public.sdk/source/vst/hosting/eventlist.h"
#include "public.sdk/source/vst/hosting/parameterchanges.h"
#include "public.sdk/source/vst/utility/stringconvert.h"
#include "public.sdk/source/vst/vstpresetfile.h"
#include "public.sdk/source/common/memorystream.h"
#include "pluginterfaces/vst/ivstaudioprocessor.h"
#include "pluginterfaces/vst/ivstcomponent.h"
#include "pluginterfaces/vst/ivsteditcontroller.h"
#include "pluginterfaces/vst/ivstmidicontrollers.h"

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <exception>
#include <fstream>
#include <limits>
#include <memory>
#include <sstream>
#include <string>
#include <unordered_map>
#include <vector>

#if defined(_WIN32)
#define MUSICMCP_EXPORT extern "C" __declspec(dllexport)
#else
#define MUSICMCP_EXPORT extern "C" __attribute__((visibility("default")))
#endif

namespace
{
thread_local std::string Response;

std::string Escape(const std::string& Value)
{
    std::ostringstream Result;
    for (const unsigned char Character : Value)
    {
        switch (Character)
        {
            case '\\': Result << "\\\\"; break;
            case '"': Result << "\\\""; break;
            case '\b': Result << "\\b"; break;
            case '\f': Result << "\\f"; break;
            case '\n': Result << "\\n"; break;
            case '\r': Result << "\\r"; break;
            case '\t': Result << "\\t"; break;
            default:
                if (Character < 0x20)
                {
                    constexpr char Hex[] = "0123456789abcdef";
                    Result << "\\u00" << Hex[Character >> 4] << Hex[Character & 15];
                }
                else Result << static_cast<char>(Character);
        }
    }
    return Result.str();
}

std::string Quote(const std::string& Value) { return "\"" + Escape(Value) + "\""; }

const char* Failure(const std::string& Stage, const std::string& Message)
{
    Response = "{\"Success\":false,\"Stage\":" + Quote(Stage) + ",\"Message\":" + Quote(Message) + "}";
    return Response.c_str();
}

using namespace Steinberg;
using namespace Steinberg::Vst;

class ComponentHandler final : public IComponentHandler
{
public:
    tresult PLUGIN_API beginEdit(ParamID) override { return kResultOk; }
    tresult PLUGIN_API performEdit(ParamID, ParamValue) override { return kResultOk; }
    tresult PLUGIN_API endEdit(ParamID) override { return kResultOk; }
    tresult PLUGIN_API restartComponent(int32 Flags) override
    {
        RestartFlags |= Flags;
        return kResultOk;
    }
    tresult PLUGIN_API queryInterface(const TUID InterfaceId, void** Object) override
    {
        if (FUnknownPrivate::iidEqual(InterfaceId, IComponentHandler::iid) || FUnknownPrivate::iidEqual(InterfaceId, FUnknown::iid))
        {
            *Object = static_cast<IComponentHandler*>(this);
            return kResultTrue;
        }
        *Object = nullptr;
        return kNoInterface;
    }
    uint32 PLUGIN_API addRef() override { return 1000; }
    uint32 PLUGIN_API release() override { return 1000; }
    int32 RestartFlags {0};
};

struct HostSession
{
    explicit HostSession(const std::string& PackagePath, const std::string& ClassId)
    {
        std::string Error;
        Module = VST3::Hosting::Module::create(PackagePath, Error);
        if (!Module) throw std::runtime_error(Error.empty() ? "VST3 module load failed." : Error);
        const auto Factory = Module->getFactory();
        auto Classes = Factory.classInfos();
        const auto Found = std::find_if(Classes.begin(), Classes.end(), [&](const auto& Item) { return Item.ID().toString() == ClassId; });
        if (Found == Classes.end()) throw std::runtime_error("VST3 class ID was not found in the package.");
        ClassInfo = *Found;
        PluginContextFactory::instance().setPluginContext(&Host);
        Provider = std::make_unique<PlugProvider>(Factory, ClassInfo, true);
        if (!Provider->initialize()) throw std::runtime_error("VST3 component/controller initialization failed.");
        Component = owned(Provider->getComponent());
        Controller = owned(Provider->getController());
        Processor = U::cast<IAudioProcessor>(Component);
        if (!Component || !Processor) throw std::runtime_error("VST3 class does not implement IComponent and IAudioProcessor.");
        if (Controller) Controller->setComponentHandler(&Handler);
        SynchronizeController();
    }

    ~HostSession()
    {
        if (Processing) Processor->setProcessing(false);
        if (Active) Component->setActive(false);
        if (Controller) Controller->setComponentHandler(nullptr);
        Controller = nullptr;
        Processor = nullptr;
        Component = nullptr;
        Provider.reset();
        PluginContextFactory::instance().setPluginContext(nullptr);
    }

    void SynchronizeController()
    {
        if (!Controller) return;
        MemoryStream State;
        if (Component->getState(&State) == kResultOk)
        {
            State.seek(0, IBStream::kIBSeekSet, nullptr);
            Controller->setComponentState(&State);
        }
    }

    bool LoadState(const char* Path)
    {
        if (Path == nullptr || Path[0] == '\0') return true;
        IPtr<IBStream> Stream = owned(FileStream::open(Path, "rb"));
        if (!Stream) return false;
        return PresetFile::loadPreset(Stream, FUID::fromTUID(ClassInfo.ID().data()), Component, Controller);
    }

    bool SaveState(const char* Path)
    {
        if (Path == nullptr || Path[0] == '\0') return true;
        IPtr<IBStream> Stream = owned(FileStream::open(Path, "wb"));
        if (!Stream) return false;
        return PresetFile::savePreset(Stream, FUID::fromTUID(ClassInfo.ID().data()), Component, Controller);
    }

    VST3::Hosting::Module::Ptr Module;
    VST3::Hosting::ClassInfo ClassInfo;
    HostApplication Host;
    ComponentHandler Handler;
    std::unique_ptr<PlugProvider> Provider;
    IPtr<IComponent> Component {nullptr};
    IPtr<IEditController> Controller {nullptr};
    IPtr<IAudioProcessor> Processor {nullptr};
    bool Active {false};
    bool Processing {false};
};

std::unordered_map<uint32, double> ParseParameters(const char* Values)
{
    std::unordered_map<uint32, double> Result;
    if (Values == nullptr || Values[0] == '\0') return Result;
    std::stringstream Stream(Values);
    std::string Item;
    while (std::getline(Stream, Item, ';'))
    {
        const auto Separator = Item.find('=');
        if (Separator == std::string::npos) throw std::runtime_error("Malformed VST3 parameter assignment.");
        const auto Id = static_cast<uint32>(std::stoul(Item.substr(0, Separator)));
        const auto Value = std::stod(Item.substr(Separator + 1));
        if (!std::isfinite(Value) || Value < 0.0 || Value > 1.0) throw std::runtime_error("VST3 parameter values must be normalized to 0..1.");
        Result[Id] = Value;
    }
    return Result;
}

void ApplyControllerParameters(HostSession& Session, const std::unordered_map<uint32, double>& Values)
{
    if (!Session.Controller && !Values.empty()) throw std::runtime_error("VST3 plugin has no edit controller for static parameters.");
    for (const auto& [Id, Value] : Values)
    {
        if (Session.Controller->setParamNormalized(Id, Value) != kResultOk) throw std::runtime_error("VST3 controller rejected a static parameter value.");
    }
}

void SettleParameters(HostSession& Session, const std::unordered_map<uint32, double>& Values)
{
    if (Values.empty()) return;
    Session.Component->setIoMode(kOfflineProcessing);
    for (int32 Index = 0; Index < Session.Component->getBusCount(kAudio, kInput); ++Index) Session.Component->activateBus(kAudio, kInput, Index, false);
    for (int32 Index = 0; Index < Session.Component->getBusCount(kAudio, kOutput); ++Index) Session.Component->activateBus(kAudio, kOutput, Index, Index == 0);
    for (int32 Index = 0; Index < Session.Component->getBusCount(kEvent, kInput); ++Index) Session.Component->activateBus(kEvent, kInput, Index, Index == 0);
    ProcessSetup Setup {kOffline, kSample32, 512, 48000.0};
    if (Session.Processor->setupProcessing(Setup) != kResultOk || Session.Component->setActive(true) != kResultOk)
        throw std::runtime_error("VST3 parameter settlement setup failed.");
    Session.Active = true;
    HostProcessData Data;
    Data.prepare(*Session.Component, 512, kSample32);
    for (int32 Bus = 0; Bus < Data.numInputs; ++Bus)
        for (int32 Channel = 0; Channel < Data.inputs[Bus].numChannels; ++Channel)
            std::fill_n(Data.inputs[Bus].channelBuffers32[Channel], 512, 0.f);
    for (int32 Bus = 0; Bus < Data.numOutputs; ++Bus)
        for (int32 Channel = 0; Channel < Data.outputs[Bus].numChannels; ++Channel)
            std::fill_n(Data.outputs[Bus].channelBuffers32[Channel], 512, 0.f);
    ParameterChanges Parameters(static_cast<int32>(Values.size()));
    for (const auto& [Id, Value] : Values)
    {
        int32 QueueIndex = 0;
        auto* Queue = Parameters.addParameterData(Id, QueueIndex);
        int32 PointIndex = 0;
        if (!Queue || Queue->addPoint(0, Value, PointIndex) != kResultOk) throw std::runtime_error("VST3 parameter settlement queue failed.");
    }
    ProcessContext Context {};
    Context.state = ProcessContext::kTempoValid | ProcessContext::kTimeSigValid | ProcessContext::kProjectTimeMusicValid;
    Context.sampleRate = 48000.0;
    Context.tempo = 120.0;
    Context.timeSigNumerator = 4;
    Context.timeSigDenominator = 4;
    Data.processMode = kOffline;
    Data.symbolicSampleSize = kSample32;
    Data.numSamples = 512;
    Data.inputParameterChanges = &Parameters;
    Data.processContext = &Context;
    if (Session.Processor->setProcessing(true) != kResultOk) throw std::runtime_error("VST3 parameter settlement could not start processing.");
    Session.Processing = true;
    const auto ProcessResult = Session.Processor->process(Data);
    Session.Processor->setProcessing(false);
    Session.Processing = false;
    Session.Component->setActive(false);
    Session.Active = false;
    if (ProcessResult != kResultOk) throw std::runtime_error("VST3 parameter settlement block failed.");
}

std::string RestartJson(int32 Flags)
{
    struct Entry { int32 Mask; const char* Name; const char* Action; };
    const Entry Entries[] = {
        {kParamValuesChanged, "ParameterValuesChanged", "Tolerated"},
        {kParamTitlesChanged, "ParameterTitlesChanged", "RedescriptionRequired"},
        {kLatencyChanged, "LatencyChanged", "RedescriptionRequired"},
        {kIoChanged, "IoChanged", "RenderRejected"},
        {kReloadComponent, "ReloadComponent", "RenderRejected"},
        {kMidiCCAssignmentChanged, "MidiControllerAssignmentChanged", "RedescriptionRequired"},
        {kNoteExpressionChanged, "NoteExpressionChanged", "RedescriptionRequired"},
        {kIoTitlesChanged, "IoTitlesChanged", "RedescriptionRequired"},
        {kPrefetchableSupportChanged, "PrefetchSupportChanged", "Tolerated"},
        {kRoutingInfoChanged, "RoutingInfoChanged", "RenderRejected"},
        {kKeyswitchChanged, "KeyswitchChanged", "RedescriptionRequired"},
        {kParamIDMappingChanged, "ParameterIdMappingChanged", "RenderRejected"},
    };
    std::ostringstream Json;
    Json << '[';
    bool First = true;
    for (const auto& Entry : Entries)
    {
        if ((Flags & Entry.Mask) == 0) continue;
        if (!First) Json << ',';
        First = false;
        Json << "{\"Flag\":" << Quote(Entry.Name) << ",\"Action\":" << Quote(Entry.Action)
             << ",\"Detail\":\"Observed through IComponentHandler::restartComponent.\"}";
    }
    constexpr int32 KnownFlags = kReloadComponent | kIoChanged | kParamValuesChanged | kLatencyChanged | kParamTitlesChanged |
        kMidiCCAssignmentChanged | kNoteExpressionChanged | kIoTitlesChanged | kPrefetchableSupportChanged |
        kRoutingInfoChanged | kKeyswitchChanged | kParamIDMappingChanged;
    if ((Flags & ~KnownFlags) != 0)
    {
        if (!First) Json << ',';
        Json << "{\"Flag\":" << Quote("Unknown:" + std::to_string(Flags & ~KnownFlags))
             << ",\"Action\":\"RenderRejected\",\"Detail\":\"Unknown restart flags are not accepted by the headless profile.\"}";
    }
    Json << ']';
    return Json.str();
}

template<typename T>
T ReadValue(std::istream& Stream)
{
    T Value {};
    Stream.read(reinterpret_cast<char*>(&Value), sizeof(Value));
    if (!Stream) throw std::runtime_error("Plugin event stream is truncated.");
    return Value;
}

struct MusicalEvent
{
    uint64_t Frame;
    uint16_t Type;
    int32_t NoteId;
    int16_t Port;
    int16_t Channel;
    int16_t Key;
    double Velocity;
    uint32 ParameterId;
    double ParameterValue;
    uint8_t Midi[3] {};
};

std::vector<MusicalEvent> ReadEvents(const char* EventPath, int ExpectedSampleRate)
{
    std::ifstream Stream(EventPath, std::ios::binary);
    if (!Stream) throw std::runtime_error("Plugin event stream cannot be opened.");
    char Magic[8] {};
    Stream.read(Magic, sizeof(Magic));
    if (std::memcmp(Magic, "MMPEVT1\0", 8) != 0) throw std::runtime_error("Plugin event stream magic is invalid.");
    const auto Version = ReadValue<uint16_t>(Stream);
    const auto HeaderBytes = ReadValue<uint16_t>(Stream);
    const auto SampleRate = ReadValue<uint32_t>(Stream);
    const auto EventCount = ReadValue<uint32_t>(Stream);
    const auto Reserved = ReadValue<uint32_t>(Stream);
    if (Version != 2 || HeaderBytes != 24 || SampleRate != static_cast<uint32_t>(ExpectedSampleRate) || Reserved != 0 || EventCount > 1000000)
        throw std::runtime_error("Plugin event stream header is incompatible.");
    std::vector<MusicalEvent> Result;
    Result.reserve(EventCount);
    for (uint32_t Index = 0; Index < EventCount; ++Index)
    {
        const auto Frame = ReadValue<uint64_t>(Stream);
        (void)ReadValue<uint32_t>(Stream);
        const auto Type = ReadValue<uint16_t>(Stream);
        (void)ReadValue<uint16_t>(Stream);
        const auto PayloadBytes = ReadValue<uint32_t>(Stream);
        std::vector<uint8_t> Payload(PayloadBytes);
        Stream.read(reinterpret_cast<char*>(Payload.data()), PayloadBytes);
        if (!Stream) throw std::runtime_error("Plugin event payload is truncated.");
        MusicalEvent Item {};
        Item.Frame = Frame;
        Item.Type = Type;
        if (Type == 1 || Type == 20)
        {
            if (PayloadBytes != 20) throw std::runtime_error("Plugin note payload size is invalid.");
            std::memcpy(&Item.NoteId, Payload.data(), 4);
            std::memcpy(&Item.Port, Payload.data() + 4, 2);
            std::memcpy(&Item.Channel, Payload.data() + 6, 2);
            std::memcpy(&Item.Key, Payload.data() + 8, 2);
            std::memcpy(&Item.Velocity, Payload.data() + 12, 8);
            if (Item.Port < 0 || Item.Channel < 0 || Item.Channel > 15 || Item.Key < 0 || Item.Key > 127 || !std::isfinite(Item.Velocity))
                throw std::runtime_error("Plugin note payload is invalid.");
        }
        else if (Type == 10)
        {
            if (PayloadBytes != 12) throw std::runtime_error("Plugin parameter payload size is invalid.");
            std::memcpy(&Item.ParameterId, Payload.data(), 4);
            std::memcpy(&Item.ParameterValue, Payload.data() + 4, 8);
            if (!std::isfinite(Item.ParameterValue)) throw std::runtime_error("Plugin parameter payload is invalid.");
        }
        else if (Type == 30)
        {
            if (PayloadBytes != 3 || Payload[0] < 0x80 || Payload[0] >= 0xF0 || Payload[1] > 0x7F || Payload[2] > 0x7F)
                throw std::runtime_error("Plugin MIDI control payload is invalid.");
            std::copy_n(Payload.data(), 3, Item.Midi);
        }
        else continue;
        Result.push_back(Item);
    }
    if (Stream.peek() != std::char_traits<char>::eof()) throw std::runtime_error("Plugin event stream has trailing bytes.");
    return Result;
}

struct TransportPoint
{
    uint64_t Frame;
    double Beat;
    double Tempo;
    int32 Numerator;
    int32 Denominator;
    bool Playing;
};

std::vector<TransportPoint> ParseTransport(const char* Value)
{
    std::vector<TransportPoint> Result;
    if (Value == nullptr) return Result;
    std::stringstream Rows(Value);
    std::string Row;
    while (std::getline(Rows, Row, ';'))
    {
        if (Row.empty()) continue;
        std::stringstream Columns(Row);
        std::string Column;
        std::vector<std::string> Values;
        while (std::getline(Columns, Column, ',')) Values.push_back(Column);
        if (Values.size() != 6) throw std::runtime_error("Malformed VST3 transport point.");
        Result.push_back({std::stoull(Values[0]), std::stod(Values[1]), std::stod(Values[2]), std::stoi(Values[3]), std::stoi(Values[4]), Values[5] == "1"});
    }
    if (Result.empty()) Result.push_back({0, 0.0, 120.0, 4, 4, true});
    std::sort(Result.begin(), Result.end(), [](const auto& Left, const auto& Right) { return Left.Frame < Right.Frame; });
    return Result;
}

const TransportPoint& GetTransport(const std::vector<TransportPoint>& Points, uint64_t Frame)
{
    auto Found = std::upper_bound(Points.begin(), Points.end(), Frame, [](uint64_t Value, const auto& Item) { return Value < Item.Frame; });
    return Found == Points.begin() ? Points.front() : *std::prev(Found);
}
}

// The caller owns no returned memory. The pointer remains valid until the next call on this thread.
MUSICMCP_EXPORT const char* MmVst3Scan(const char* PackagePath)
{
    try
    {
        if (PackagePath == nullptr || PackagePath[0] == '\0') return Failure("Request", "PackagePath is required.");
        std::string Error;
        auto Module = VST3::Hosting::Module::create(PackagePath, Error);
        if (!Module) return Failure("LoadModule", Error.empty() ? "VST3 module load failed." : Error);

        const auto Factory = Module->getFactory();
        const auto FactoryInfo = Factory.info();
        std::ostringstream Json;
        Json << "{\"Success\":true,\"FactoryVendor\":" << Quote(FactoryInfo.vendor())
             << ",\"FactoryUrl\":" << Quote(FactoryInfo.url()) << ",\"Classes\":[";
        bool First = true;
        for (const auto& Class : Factory.classInfos())
        {
            if (Class.category() != kVstAudioEffectClass) continue;
            if (!First) Json << ',';
            First = false;
            Json << "{\"ClassId\":" << Quote(Class.ID().toString())
                 << ",\"Name\":" << Quote(Class.name())
                 << ",\"Vendor\":" << Quote(Class.vendor())
                 << ",\"Version\":" << Quote(Class.version())
                 << ",\"SdkVersion\":" << Quote(Class.sdkVersion())
                 << ",\"SubCategories\":[";
            bool FirstCategory = true;
            for (const auto& Category : Class.subCategories())
            {
                if (!FirstCategory) Json << ',';
                FirstCategory = false;
                Json << Quote(Category);
            }
            Json << "]}";
        }
        Json << "]}";
        Response = Json.str();
        return Response.c_str();
    }
    catch (const std::exception& Exception)
    {
        return Failure("NativeException", Exception.what());
    }
    catch (...)
    {
        return Failure("NativeException", "Unknown native exception.");
    }
}

MUSICMCP_EXPORT const char* MmVst3Describe(const char* PackagePath, const char* ClassId,
                                           const char* StateInputPath, const char* StateOutputPath,
                                           const char* ParameterValues)
{
    try
    {
        if (PackagePath == nullptr || ClassId == nullptr) return Failure("Request", "PackagePath and ClassId are required.");
        HostSession Session(PackagePath, ClassId);
        if (!Session.LoadState(StateInputPath)) return Failure("RestoreState", "VST3 preset restore failed.");
        const auto Values = ParseParameters(ParameterValues);
        ApplyControllerParameters(Session, Values);
        SettleParameters(Session, Values);

        std::ostringstream Parameters;
        Parameters << '[';
        if (Session.Controller)
        {
            const auto Count = Session.Controller->getParameterCount();
            if (Count < 0 || Count > 65536) return Failure("Describe", "VST3 parameter count is invalid.");
            bool FirstParameter = true;
            for (int32 Index = 0; Index < Count; ++Index)
            {
                ParameterInfo Info {};
                if (Session.Controller->getParameterInfo(Index, Info) != kResultOk) continue;
                if (!FirstParameter) Parameters << ',';
                FirstParameter = false;
                String128 Display {};
                const auto Current = Session.Controller->getParamNormalized(Info.id);
                const bool HasDisplay = Session.Controller->getParamStringByValue(Info.id, Current, Display) == kResultOk;
                Parameters << "{\"ParameterId\":" << Quote(std::to_string(Info.id))
                           << ",\"Name\":" << Quote(StringConvert::convert(Info.title, 128))
                           << ",\"Module\":" << Quote(StringConvert::convert(Info.units, 128))
                           << ",\"Minimum\":0.0,\"Maximum\":1.0,\"DefaultValue\":" << Info.defaultNormalizedValue
                           << ",\"CurrentValue\":" << Current << ",\"DisplayValue\":"
                           << (HasDisplay ? Quote(StringConvert::convert(Display, 128)) : "null")
                           << ",\"Flags\":" << static_cast<uint64_t>(Info.flags) << ",\"ValueEncoding\":\"Normalized\"}";
            }
        }
        Parameters << ']';

        auto WritePorts = [&](MediaType Type)
        {
            std::ostringstream Ports;
            Ports << '[';
            bool First = true;
            uint32 Id = 0;
            for (const auto Direction : {kInput, kOutput})
            {
                const auto Count = Session.Component->getBusCount(Type, Direction);
                if (Count < 0 || Count > 256) throw std::runtime_error("VST3 bus count is invalid.");
                for (int32 Index = 0; Index < Count; ++Index)
                {
                    BusInfo Info {};
                    if (Session.Component->getBusInfo(Type, Direction, Index, Info) != kResultOk) continue;
                    if (!First) Ports << ',';
                    First = false;
                    Ports << "{\"Id\":" << Id++ << ",\"Name\":" << Quote(StringConvert::convert(Info.name, 128))
                          << ",\"ChannelCount\":" << Info.channelCount << ",\"IsInput\":" << (Direction == kInput ? "true" : "false")
                          << ",\"IsMain\":" << (Info.busType == kMain ? "true" : "false") << ",\"Dialects\":"
                          << (Type == kEvent ? "[\"Vst3Events\"]" : "[]") << '}';
                }
            }
            Ports << ']';
            return Ports.str();
        };

        const auto EventInputs = Session.Component->getBusCount(kEvent, kInput);
        bool HasSupportedInput = false;
        const auto AudioInputs = Session.Component->getBusCount(kAudio, kInput);
        for (int32 Index = 0; Index < AudioInputs; ++Index)
        {
            BusInfo Info {};
            if (Session.Component->getBusInfo(kAudio, kInput, Index, Info) == kResultOk && Info.busType == kMain && Info.channelCount >= 1 && Info.channelCount <= 2)
                HasSupportedInput = true;
        }
        bool HasSupportedOutput = false;
        const auto AudioOutputs = Session.Component->getBusCount(kAudio, kOutput);
        for (int32 Index = 0; Index < AudioOutputs; ++Index)
        {
            BusInfo Info {};
            if (Session.Component->getBusInfo(kAudio, kOutput, Index, Info) == kResultOk && Info.busType == kMain && Info.channelCount >= 1 && Info.channelCount <= 2)
                HasSupportedOutput = true;
        }
        const bool InstrumentCompatible = EventInputs > 0 && HasSupportedOutput;
        const bool EffectCompatible = HasSupportedInput && HasSupportedOutput;
        const bool Compatible = InstrumentCompatible || EffectCompatible;
        const auto Latency = Session.Processor->getLatencySamples();
        const auto Tail = Session.Processor->getTailSamples();
        const bool Offline = Session.Processor->canProcessSampleSize(kSample32) == kResultTrue;
        bool Captured = false;
        if (StateOutputPath != nullptr && StateOutputPath[0] != '\0')
        {
            Captured = Session.SaveState(StateOutputPath);
            if (!Captured) return Failure("CaptureState", "VST3 preset capture failed.");
        }

        std::ostringstream Json;
        Json << "{\"Success\":true,\"Parameters\":" << Parameters.str()
             << ",\"AudioPorts\":" << WritePorts(kAudio) << ",\"NotePorts\":" << WritePorts(kEvent)
             << ",\"SupportsState\":true,\"CapturedState\":" << (Captured ? "true" : "false")
             << ",\"ReportedLatencySamples\":" << Latency << ",\"ReportedTailSamples\":";
        if (Tail == kInfiniteTail) Json << "null"; else Json << Tail;
        Json << ",\"SupportsOfflineRender\":" << (Offline ? "true" : "false")
             << ",\"Compatibility\":" << Quote(Compatible ? "Compatible" : "Unsupported")
             << ",\"CompatibilityNotes\":[";
        if (Compatible)
        {
            if (InstrumentCompatible) Json << "\"InstrumentProfile: one main event input and a main mono/stereo output are available\"";
            if (InstrumentCompatible && EffectCompatible) Json << ',';
            if (EffectCompatible) Json << "\"AudioEffectProfile: one main mono/stereo input and output are available\"";
        }
        else
            Json << "\"Neither the instrument nor audio-effect topology profile can be activated.\"";
        Json << "],\"RestartObservations\":" << RestartJson(Session.Handler.RestartFlags) << '}';
        Response = Json.str();
        return Response.c_str();
    }
    catch (const std::exception& Exception) { return Failure("Describe", Exception.what()); }
    catch (...) { return Failure("Describe", "Unknown native exception."); }
}

MUSICMCP_EXPORT const char* MmVst3Render(const char* PackagePath, const char* ClassId,
                                         const char* EventPath, const char* StatePath,
                                         const char* RawOutputPath, const char* ParameterValues,
                                         const char* TransportValues, int SampleRate, int BlockSize,
                                         int64_t MusicalLengthSamples, int64_t MaximumTailSamples)
{
    try
    {
        if (SampleRate < 8000 || SampleRate > 384000 || BlockSize < 16 || BlockSize > 8192 ||
            MusicalLengthSamples <= 0 || MaximumTailSamples < 0)
            return Failure("Request", "VST3 render dimensions are invalid.");
        const auto Events = ReadEvents(EventPath, SampleRate);
        const auto Transport = ParseTransport(TransportValues);
        const auto Values = ParseParameters(ParameterValues);
        HostSession Session(PackagePath, ClassId);
        if (!Session.LoadState(StatePath)) return Failure("RestoreState", "VST3 preset restore failed.");
        ApplyControllerParameters(Session, Values);
        const auto MidiMapping = Session.Controller ? U::cast<IMidiMapping>(Session.Controller) : IPtr<IMidiMapping> {nullptr};
        Session.Component->setIoMode(kOfflineProcessing);

        const auto EventInputCount = Session.Component->getBusCount(kEvent, kInput);
        if (EventInputCount < 1) return Failure("Topology", "Instrument profile requires an event input bus.");
        for (int32 Index = 0; Index < EventInputCount; ++Index) Session.Component->activateBus(kEvent, kInput, Index, Index == 0);
        for (int32 Index = 0; Index < Session.Component->getBusCount(kEvent, kOutput); ++Index) Session.Component->activateBus(kEvent, kOutput, Index, false);
        for (int32 Index = 0; Index < Session.Component->getBusCount(kAudio, kInput); ++Index) Session.Component->activateBus(kAudio, kInput, Index, false);

        int32 MainOutput = -1;
        int32 MainChannels = 0;
        const auto AudioOutputCount = Session.Component->getBusCount(kAudio, kOutput);
        for (int32 Index = 0; Index < AudioOutputCount; ++Index)
        {
            BusInfo Info {};
            if (Session.Component->getBusInfo(kAudio, kOutput, Index, Info) != kResultOk) continue;
            const bool SupportedMain = MainOutput < 0 && Info.busType == kMain && Info.channelCount >= 1 && Info.channelCount <= 2;
            Session.Component->activateBus(kAudio, kOutput, Index, SupportedMain);
            if (SupportedMain) { MainOutput = Index; MainChannels = Info.channelCount; }
        }
        if (MainOutput < 0) return Failure("Topology", "Instrument profile requires one main mono/stereo audio output.");

        ProcessSetup Setup {kOffline, kSample32, BlockSize, static_cast<Steinberg::Vst::SampleRate>(SampleRate)};
        if (Session.Processor->setupProcessing(Setup) != kResultOk) return Failure("SetupProcessing", "VST3 processor rejected offline float32 setup.");
        if (Session.Component->setActive(true) != kResultOk) return Failure("Activate", "VST3 component activation failed.");
        Session.Active = true;
        constexpr int32 PreRenderRejected = kIoChanged | kReloadComponent | kRoutingInfoChanged | kParamIDMappingChanged;
        if ((Session.Handler.RestartFlags & PreRenderRejected) != 0) return Failure("Restart", "VST3 requested an unsupported pre-render topology, routing, reload, or parameter-ID change.");
        const auto PreRenderRestartFlags = Session.Handler.RestartFlags;
        Session.Handler.RestartFlags = 0;

        HostProcessData Data;
        if (!Data.prepare(*Session.Component, BlockSize, kSample32)) return Failure("Buffers", "VST3 process buffer allocation failed.");
        EventList InputEvents(4096);
        ParameterChanges InputParameters(static_cast<int32>(std::max<size_t>(Values.size() + 16, 32)));
        ProcessContext Context {};
        Data.processMode = kOffline;
        Data.symbolicSampleSize = kSample32;
        Data.inputEvents = &InputEvents;
        Data.inputParameterChanges = &InputParameters;
        Data.processContext = &Context;
        if (Session.Processor->setProcessing(true) != kResultOk) return Failure("StartProcessing", "VST3 processor refused processing state.");
        Session.Processing = true;

        const auto Latency = Session.Processor->getLatencySamples();
        const auto ReportedTail = Session.Processor->getTailSamples();
        const bool InfiniteTail = ReportedTail == kInfiniteTail;
        const int64_t TailSamples = InfiniteTail ? MaximumTailSamples : std::min<int64_t>(ReportedTail, MaximumTailSamples);
        const int64_t OutputFrames = MusicalLengthSamples + TailSamples;
        const int64_t ProcessFrames = OutputFrames + Latency;
        std::ofstream Output(RawOutputPath, std::ios::binary | std::ios::trunc);
        if (!Output) return Failure("Output", "Raw VST3 output cannot be created.");

        constexpr float SilenceThreshold = 1e-6f;
        float Peak = 0.f;
        int64_t LastObservedTail = -1;
        int64_t Processed = 0;
        int64_t Written = 0;
        size_t EventIndex = 0;
        bool ParametersSent = false;
        std::vector<float> Interleaved(static_cast<size_t>(BlockSize) * 2);
        while (Processed < ProcessFrames)
        {
            const auto Frames = static_cast<int32>(std::min<int64_t>(BlockSize, ProcessFrames - Processed));
            Data.numSamples = Frames;
            for (int32 Bus = 0; Bus < Data.numInputs; ++Bus)
                for (int32 Channel = 0; Channel < Data.inputs[Bus].numChannels; ++Channel)
                    std::fill_n(Data.inputs[Bus].channelBuffers32[Channel], Frames, 0.f);
            for (int32 Bus = 0; Bus < Data.numOutputs; ++Bus)
                for (int32 Channel = 0; Channel < Data.outputs[Bus].numChannels; ++Channel)
                    std::fill_n(Data.outputs[Bus].channelBuffers32[Channel], Frames, 0.f);

            InputEvents.clear();
            std::vector<const MusicalEvent*> MidiEvents;
            std::vector<const MusicalEvent*> ParameterEvents;
            while (EventIndex < Events.size() && Events[EventIndex].Frame < static_cast<uint64_t>(Processed + Frames))
            {
                const auto& Source = Events[EventIndex++];
                if (Source.Frame < static_cast<uint64_t>(Processed)) continue;
                if (Source.Type == 30)
                {
                    MidiEvents.push_back(&Source);
                    continue;
                }
                if (Source.Type == 10)
                {
                    ParameterEvents.push_back(&Source);
                    continue;
                }
                Event EventValue {};
                EventValue.busIndex = Source.Port;
                EventValue.sampleOffset = static_cast<int32>(Source.Frame - Processed);
                EventValue.ppqPosition = 0;
                if (Source.Type == 20)
                {
                    EventValue.type = Event::kNoteOnEvent;
                    EventValue.noteOn = {Source.Channel, Source.Key, 0.f, static_cast<float>(Source.Velocity), 0, Source.NoteId};
                }
                else
                {
                    EventValue.type = Event::kNoteOffEvent;
                    EventValue.noteOff = {Source.Channel, Source.Key, static_cast<float>(Source.Velocity), Source.NoteId, 0.f};
                }
                if (InputEvents.addEvent(EventValue) != kResultOk) return Failure("Events", "VST3 input event list overflowed.");
            }

            InputParameters.clearQueue();
            if (!ParametersSent)
            {
                for (const auto& [Id, Value] : Values)
                {
                    int32 QueueIndex = 0;
                    auto* Queue = InputParameters.addParameterData(Id, QueueIndex);
                    int32 PointIndex = 0;
                    if (!Queue || Queue->addPoint(0, Value, PointIndex) != kResultOk) return Failure("Parameters", "VST3 parameter queue rejected a value.");
                }
                ParametersSent = true;
            }
            for (const auto* Source : ParameterEvents)
            {
                if (Source->ParameterValue < 0.0 || Source->ParameterValue > 1.0) return Failure("Parameters", "VST3 automation values must be normalized to 0..1.");
                int32 QueueIndex = 0;
                auto* Queue = InputParameters.addParameterData(Source->ParameterId, QueueIndex);
                int32 PointIndex = 0;
                if (!Queue || Queue->addPoint(static_cast<int32>(Source->Frame - Processed), Source->ParameterValue, PointIndex) != kResultOk)
                    return Failure("Parameters", "VST3 automation parameter queue rejected a value.");
            }
            for (const auto* Source : MidiEvents)
            {
                if (!MidiMapping) return Failure("MUSIC_PLUGIN_CONTROL_UNSUPPORTED", "VST3 controller does not implement IMidiMapping.");
                const auto Status = Source->Midi[0];
                const auto Kind = Status & 0xF0;
                const auto Channel = static_cast<int16>(Status & 0x0F);
                CtrlNumber Controller = kCtrlModWheel;
                ParamValue Value = 0;
                if (Kind == 0xB0)
                {
                    Controller = static_cast<CtrlNumber>(Source->Midi[1]);
                    Value = Source->Midi[2] / 127.0;
                }
                else if (Kind == 0xD0)
                {
                    Controller = kAfterTouch;
                    Value = Source->Midi[1] / 127.0;
                }
                else if (Kind == 0xE0)
                {
                    Controller = kPitchBend;
                    Value = (Source->Midi[1] | (Source->Midi[2] << 7)) / 16383.0;
                }
                else return Failure("MUSIC_PLUGIN_CONTROL_UNSUPPORTED", "The semantic performance lane produced an unsupported MIDI message.");
                ParamID ParameterId = kNoParamId;
                if (MidiMapping->getMidiControllerAssignment(0, Channel, Controller, ParameterId) != kResultTrue || ParameterId == kNoParamId)
                    return Failure("MUSIC_PLUGIN_CONTROL_UNSUPPORTED", "VST3 instrument does not map a requested semantic performance control.");
                int32 QueueIndex = 0;
                auto* Queue = InputParameters.addParameterData(ParameterId, QueueIndex);
                int32 PointIndex = 0;
                const auto Offset = static_cast<int32>(Source->Frame - Processed);
                if (!Queue || Queue->addPoint(Offset, Value, PointIndex) != kResultOk)
                    return Failure("Parameters", "VST3 performance-control parameter queue rejected a value.");
            }

            const auto& Point = GetTransport(Transport, static_cast<uint64_t>(Processed));
            const auto Delta = static_cast<double>(Processed - static_cast<int64_t>(Point.Frame));
            Context = {};
            Context.state = ProcessContext::kProjectTimeMusicValid | ProcessContext::kTempoValid | ProcessContext::kTimeSigValid | ProcessContext::kContTimeValid;
            if (Point.Playing) Context.state |= ProcessContext::kPlaying;
            Context.sampleRate = SampleRate;
            Context.projectTimeSamples = Processed;
            Context.continousTimeSamples = Processed;
            Context.projectTimeMusic = Point.Beat + Delta * Point.Tempo / (60.0 * SampleRate);
            Context.tempo = Point.Tempo;
            Context.timeSigNumerator = Point.Numerator;
            Context.timeSigDenominator = Point.Denominator;
            if (Session.Processor->process(Data) != kResultOk) return Failure("Process", "VST3 processor returned an error.");
            constexpr int32 RenderRejected = kIoChanged | kReloadComponent | kLatencyChanged | kRoutingInfoChanged | kParamIDMappingChanged | kMidiCCAssignmentChanged;
            constexpr int32 KnownRestartFlags = kReloadComponent | kIoChanged | kParamValuesChanged | kLatencyChanged | kParamTitlesChanged |
                kMidiCCAssignmentChanged | kNoteExpressionChanged | kIoTitlesChanged | kPrefetchableSupportChanged |
                kRoutingInfoChanged | kKeyswitchChanged | kParamIDMappingChanged;
            if ((Session.Handler.RestartFlags & RenderRejected) != 0 || (Session.Handler.RestartFlags & ~KnownRestartFlags) != 0)
                return Failure("Restart", "VST3 requested a render-invalidating restart while processing.");

            const auto Skip = static_cast<int32>(std::clamp<int64_t>(static_cast<int64_t>(Latency) - Processed, 0, Frames));
            const auto Available = Frames - Skip;
            const auto Required = static_cast<int32>(std::min<int64_t>(Available, OutputFrames - Written));
            if (Required > 0)
            {
                const auto* Left = Data.outputs[MainOutput].channelBuffers32[0] + Skip;
                const auto* Right = MainChannels == 1 ? Left : Data.outputs[MainOutput].channelBuffers32[1] + Skip;
                for (int32 Index = 0; Index < Required; ++Index)
                {
                    if (!std::isfinite(Left[Index]) || !std::isfinite(Right[Index])) return Failure("Audio", "VST3 plugin produced non-finite audio.");
                    Interleaved[Index * 2] = Left[Index];
                    Interleaved[Index * 2 + 1] = Right[Index];
                    Peak = std::max(Peak, std::max(std::abs(Left[Index]), std::abs(Right[Index])));
                    const auto OutputFrame = Written + Index;
                    if (OutputFrame >= MusicalLengthSamples && (std::abs(Left[Index]) > SilenceThreshold || std::abs(Right[Index]) > SilenceThreshold))
                        LastObservedTail = OutputFrame - MusicalLengthSamples;
                }
                Output.write(reinterpret_cast<const char*>(Interleaved.data()), static_cast<std::streamsize>(Required) * 2 * sizeof(float));
                if (!Output) return Failure("Output", "Raw VST3 output write failed.");
                Written += Required;
            }
            Processed += Frames;
        }
        Output.close();
        Session.Processor->setProcessing(false);
        Session.Processing = false;
        Session.Component->setActive(false);
        Session.Active = false;

        std::ostringstream Json;
        Json << "{\"Success\":true,\"OutputFrames\":" << Written << ",\"Peak\":" << Peak
             << ",\"ReportedLatencySamples\":" << Latency << ",\"ReportedTailSamples\":";
        if (InfiniteTail) Json << "null"; else Json << ReportedTail;
        Json << ",\"ObservedTailSamples\":" << (LastObservedTail < 0 ? 0 : LastObservedTail + 1)
             << ",\"RenderedTailSamples\":" << TailSamples << ",\"TerminationReason\":"
             << Quote((InfiniteTail || static_cast<int64_t>(ReportedTail) > MaximumTailSamples) ? "MaximumTailReached" : "ReportedTailReached")
             << ",\"Compatibility\":\"Compatible\",\"RestartObservations\":" << RestartJson(PreRenderRestartFlags | Session.Handler.RestartFlags) << '}';
        Response = Json.str();
        return Response.c_str();
    }
    catch (const std::exception& Exception) { return Failure("Render", Exception.what()); }
    catch (...) { return Failure("Render", "Unknown native exception."); }
}

MUSICMCP_EXPORT const char* MmVst3RenderEffect(const char* PackagePath, const char* ClassId,
                                               const char* RawInputPath, const char* EventPath, const char* StatePath,
                                               const char* RawOutputPath, const char* ParameterValues,
                                               const char* TransportValues, int SampleRate, int BlockSize,
                                               int64_t InputFrames, int64_t MaximumOutputFrames)
{
    try
    {
        if (SampleRate < 8000 || SampleRate > 384000 || BlockSize < 16 || BlockSize > 8192 ||
            InputFrames < 0 || MaximumOutputFrames < InputFrames)
            return Failure("Request", "VST3 effect render dimensions are invalid.");
        const auto Transport = ParseTransport(TransportValues);
        auto Values = ParseParameters(ParameterValues);
        const auto Events = ReadEvents(EventPath, SampleRate);
        for (const auto& Event : Events) if (Event.Type == 10 && Event.Frame == 0) Values.erase(Event.ParameterId);
        HostSession Session(PackagePath, ClassId);
        if (!Session.LoadState(StatePath)) return Failure("RestoreState", "VST3 effect preset restore failed.");
        ApplyControllerParameters(Session, Values);
        Session.Component->setIoMode(kOfflineProcessing);

        int32 MainInput = -1;
        int32 MainInputChannels = 0;
        for (int32 Index = 0; Index < Session.Component->getBusCount(kAudio, kInput); ++Index)
        {
            BusInfo Info {};
            if (Session.Component->getBusInfo(kAudio, kInput, Index, Info) != kResultOk) continue;
            const bool Supported = MainInput < 0 && Info.busType == kMain && Info.channelCount >= 1 && Info.channelCount <= 2;
            Session.Component->activateBus(kAudio, kInput, Index, Supported);
            if (Supported) { MainInput = Index; MainInputChannels = Info.channelCount; }
        }
        int32 MainOutput = -1;
        int32 MainOutputChannels = 0;
        for (int32 Index = 0; Index < Session.Component->getBusCount(kAudio, kOutput); ++Index)
        {
            BusInfo Info {};
            if (Session.Component->getBusInfo(kAudio, kOutput, Index, Info) != kResultOk) continue;
            const bool Supported = MainOutput < 0 && Info.busType == kMain && Info.channelCount >= 1 && Info.channelCount <= 2;
            Session.Component->activateBus(kAudio, kOutput, Index, Supported);
            if (Supported) { MainOutput = Index; MainOutputChannels = Info.channelCount; }
        }
        for (int32 Index = 0; Index < Session.Component->getBusCount(kEvent, kInput); ++Index) Session.Component->activateBus(kEvent, kInput, Index, false);
        for (int32 Index = 0; Index < Session.Component->getBusCount(kEvent, kOutput); ++Index) Session.Component->activateBus(kEvent, kOutput, Index, false);
        if (MainInput < 0 || MainOutput < 0) return Failure("MUSIC_PLUGIN_EFFECT_TOPOLOGY_UNSUPPORTED", "VST3 effect profile requires a main mono/stereo input and output.");

        ProcessSetup Setup {kOffline, kSample32, BlockSize, static_cast<Steinberg::Vst::SampleRate>(SampleRate)};
        if (Session.Processor->setupProcessing(Setup) != kResultOk) return Failure("SetupProcessing", "VST3 effect rejected offline float32 setup.");
        if (Session.Component->setActive(true) != kResultOk) return Failure("Activate", "VST3 effect activation failed.");
        Session.Active = true;
        constexpr int32 PreRenderRejected = kIoChanged | kReloadComponent | kRoutingInfoChanged | kParamIDMappingChanged;
        if ((Session.Handler.RestartFlags & PreRenderRejected) != 0) return Failure("Restart", "VST3 effect requested an unsupported pre-render change.");
        const auto PreRenderRestartFlags = Session.Handler.RestartFlags;
        Session.Handler.RestartFlags = 0;

        HostProcessData Data;
        if (!Data.prepare(*Session.Component, BlockSize, kSample32)) return Failure("Buffers", "VST3 effect buffer allocation failed.");
        ParameterChanges InputParameters(static_cast<int32>(std::max<size_t>(Values.size() + 256, 256)));
        ProcessContext Context {};
        Data.processMode = kOffline;
        Data.symbolicSampleSize = kSample32;
        Data.inputParameterChanges = &InputParameters;
        Data.processContext = &Context;
        if (Session.Processor->setProcessing(true) != kResultOk) return Failure("StartProcessing", "VST3 effect refused processing state.");
        Session.Processing = true;

        const auto Latency = Session.Processor->getLatencySamples();
        const auto ReportedTail = Session.Processor->getTailSamples();
        const bool InfiniteTail = ReportedTail == kInfiniteTail;
        const auto TailLimit = MaximumOutputFrames - InputFrames;
        const int64_t TailSamples = InfiniteTail ? TailLimit : std::min<int64_t>(ReportedTail, TailLimit);
        const int64_t OutputFrames = InputFrames + TailSamples;
        const int64_t ProcessFrames = OutputFrames + Latency;
        std::ifstream Input(RawInputPath, std::ios::binary);
        if (!Input) return Failure("Input", "Raw VST3 effect input cannot be opened.");
        Input.seekg(0, std::ios::end);
        if (Input.tellg() != static_cast<std::streamoff>(InputFrames * 2 * sizeof(float))) return Failure("Input", "Raw VST3 effect input length is invalid.");
        Input.seekg(0, std::ios::beg);
        std::ofstream Output(RawOutputPath, std::ios::binary | std::ios::trunc);
        if (!Output) return Failure("Output", "Raw VST3 effect output cannot be created.");

        std::vector<float> InterleavedInput(static_cast<size_t>(BlockSize) * 2);
        std::vector<float> InterleavedOutput(static_cast<size_t>(BlockSize) * 2);
        float Peak = 0.f;
        int64_t LastObservedTail = -1;
        int64_t Processed = 0;
        int64_t Written = 0;
        size_t EventIndex = 0;
        bool ParametersSent = false;
        constexpr float SilenceThreshold = 1e-6f;
        while (Processed < ProcessFrames)
        {
            const auto Frames = static_cast<int32>(std::min<int64_t>(BlockSize, ProcessFrames - Processed));
            Data.numSamples = Frames;
            for (int32 Bus = 0; Bus < Data.numInputs; ++Bus)
                for (int32 Channel = 0; Channel < Data.inputs[Bus].numChannels; ++Channel)
                    std::fill_n(Data.inputs[Bus].channelBuffers32[Channel], Frames, 0.f);
            for (int32 Bus = 0; Bus < Data.numOutputs; ++Bus)
                for (int32 Channel = 0; Channel < Data.outputs[Bus].numChannels; ++Channel)
                    std::fill_n(Data.outputs[Bus].channelBuffers32[Channel], Frames, 0.f);

            const auto InputCount = static_cast<int32>(std::min<int64_t>(Frames, std::max<int64_t>(0, InputFrames - Processed)));
            if (InputCount > 0)
            {
                Input.read(reinterpret_cast<char*>(InterleavedInput.data()), static_cast<std::streamsize>(InputCount) * 2 * sizeof(float));
                if (!Input) return Failure("Input", "Raw VST3 effect input is truncated.");
                for (int32 Index = 0; Index < InputCount; ++Index)
                {
                    const auto Left = InterleavedInput[Index * 2];
                    const auto Right = InterleavedInput[Index * 2 + 1];
                    if (!std::isfinite(Left) || !std::isfinite(Right)) return Failure("Input", "VST3 effect input contains non-finite audio.");
                    Data.inputs[MainInput].channelBuffers32[0][Index] = MainInputChannels == 1 ? (Left + Right) * 0.5f : Left;
                    if (MainInputChannels == 2) Data.inputs[MainInput].channelBuffers32[1][Index] = Right;
                }
            }

            InputParameters.clearQueue();
            if (!ParametersSent)
            {
                for (const auto& [Id, Value] : Values)
                {
                    int32 QueueIndex = 0;
                    auto* Queue = InputParameters.addParameterData(Id, QueueIndex);
                    int32 PointIndex = 0;
                    if (!Queue || Queue->addPoint(0, Value, PointIndex) != kResultOk) return Failure("Parameters", "VST3 effect parameter queue rejected a value.");
                }
                ParametersSent = true;
            }
            while (EventIndex < Events.size() && Events[EventIndex].Frame < static_cast<uint64_t>(Processed + Frames))
            {
                const auto& Event = Events[EventIndex++];
                if (Event.Frame < static_cast<uint64_t>(Processed)) continue;
                if (Event.Type != 10 || Event.Frame < static_cast<uint64_t>(Processed) || Event.Frame >= static_cast<uint64_t>(Processed + Frames)) continue;
                if (Event.ParameterValue < 0.0 || Event.ParameterValue > 1.0) return Failure("Parameters", "VST3 automation values must be normalized to 0..1.");
                int32 QueueIndex = 0;
                auto* Queue = InputParameters.addParameterData(Event.ParameterId, QueueIndex);
                int32 PointIndex = 0;
                if (!Queue || Queue->addPoint(static_cast<int32>(Event.Frame - Processed), Event.ParameterValue, PointIndex) != kResultOk)
                    return Failure("Parameters", "VST3 effect automation queue rejected a value.");
            }
            const auto& Point = GetTransport(Transport, static_cast<uint64_t>(Processed));
            const auto Delta = static_cast<double>(Processed - static_cast<int64_t>(Point.Frame));
            Context = {};
            Context.state = ProcessContext::kProjectTimeMusicValid | ProcessContext::kTempoValid | ProcessContext::kTimeSigValid | ProcessContext::kContTimeValid;
            if (Point.Playing) Context.state |= ProcessContext::kPlaying;
            Context.sampleRate = SampleRate;
            Context.projectTimeSamples = Processed;
            Context.continousTimeSamples = Processed;
            Context.projectTimeMusic = Point.Beat + Delta * Point.Tempo / (60.0 * SampleRate);
            Context.tempo = Point.Tempo;
            Context.timeSigNumerator = Point.Numerator;
            Context.timeSigDenominator = Point.Denominator;
            if (Session.Processor->process(Data) != kResultOk) return Failure("Process", "VST3 effect processor returned an error.");
            constexpr int32 RenderRejected = kIoChanged | kReloadComponent | kLatencyChanged | kRoutingInfoChanged | kParamIDMappingChanged | kMidiCCAssignmentChanged;
            constexpr int32 KnownRestartFlags = kReloadComponent | kIoChanged | kParamValuesChanged | kLatencyChanged | kParamTitlesChanged |
                kMidiCCAssignmentChanged | kNoteExpressionChanged | kIoTitlesChanged | kPrefetchableSupportChanged | kRoutingInfoChanged | kKeyswitchChanged | kParamIDMappingChanged;
            if ((Session.Handler.RestartFlags & RenderRejected) != 0 || (Session.Handler.RestartFlags & ~KnownRestartFlags) != 0)
                return Failure("Restart", "VST3 effect requested a render-invalidating or unknown restart.");

            const auto Skip = static_cast<int32>(std::clamp<int64_t>(static_cast<int64_t>(Latency) - Processed, 0, Frames));
            const auto Required = static_cast<int32>(std::min<int64_t>(Frames - Skip, OutputFrames - Written));
            if (Required > 0)
            {
                const auto* Left = Data.outputs[MainOutput].channelBuffers32[0] + Skip;
                const auto* Right = MainOutputChannels == 1 ? Left : Data.outputs[MainOutput].channelBuffers32[1] + Skip;
                for (int32 Index = 0; Index < Required; ++Index)
                {
                    if (!std::isfinite(Left[Index]) || !std::isfinite(Right[Index])) return Failure("Audio", "VST3 effect produced non-finite audio.");
                    InterleavedOutput[Index * 2] = Left[Index];
                    InterleavedOutput[Index * 2 + 1] = Right[Index];
                    Peak = std::max(Peak, std::max(std::abs(Left[Index]), std::abs(Right[Index])));
                    if (Written + Index >= InputFrames && (std::abs(Left[Index]) > SilenceThreshold || std::abs(Right[Index]) > SilenceThreshold)) LastObservedTail = Written + Index - InputFrames;
                }
                Output.write(reinterpret_cast<const char*>(InterleavedOutput.data()), static_cast<std::streamsize>(Required) * 2 * sizeof(float));
                if (!Output) return Failure("Output", "Raw VST3 effect output write failed.");
                Written += Required;
            }
            Processed += Frames;
        }
        Output.close();
        Session.Processor->setProcessing(false);
        Session.Processing = false;
        Session.Component->setActive(false);
        Session.Active = false;
        std::ostringstream Json;
        Json << "{\"Success\":true,\"OutputFrames\":" << Written << ",\"Peak\":" << Peak
             << ",\"ReportedLatencySamples\":" << Latency << ",\"ReportedTailSamples\":";
        if (InfiniteTail) Json << "null"; else Json << ReportedTail;
        Json << ",\"ObservedTailSamples\":" << (LastObservedTail < 0 ? 0 : LastObservedTail + 1)
             << ",\"RenderedTailSamples\":" << TailSamples << ",\"TerminationReason\":"
             << Quote((InfiniteTail || static_cast<int64_t>(ReportedTail) > TailLimit) ? "MaximumTailReached" : "ReportedTailReached")
             << ",\"Compatibility\":\"Compatible\",\"RestartObservations\":" << RestartJson(PreRenderRestartFlags | Session.Handler.RestartFlags) << '}';
        Response = Json.str();
        return Response.c_str();
    }
    catch (const std::exception& Exception) { return Failure("RenderEffect", Exception.what()); }
    catch (...) { return Failure("RenderEffect", "Unknown native exception."); }
}
