using MusicMcp.Domain;
using MusicMcp.IO;

namespace MusicMcp.Validation;

public sealed class ProjectValidator
{
    public ValidationResult Validate(ProjectDocument Project, string? ProjectPath = null, bool RenderReady = false, string? ProfileId = null)
    {
        var Diagnostics = new List<Diagnostic>();
        if (Project.SchemaVersion is not ("0.1.0" or "0.2.0" or "0.3.0" or "0.4.0" or "0.5.0" or "0.6.0"))
        {
            AddError(Diagnostics, "MUSIC_SCHEMA_VERSION", "/SchemaVersion", $"Unsupported schema version '{Project.SchemaVersion}'.", "Use schema version 0.1.0 through 0.6.0.");
        }
        if (Project.SchemaVersion == "0.6.0" && Project.Schema != "https://musicmcp.local/schema/project-0.6.json")
        {
            AddError(Diagnostics, "MUSIC_SCHEMA_URI", "/$Schema", "Schema version 0.6.0 requires the canonical project-0.6 schema URI.");
        }

        if (string.IsNullOrWhiteSpace(Project.ProjectId))
        {
            AddError(Diagnostics, "MUSIC_ID_REQUIRED", "/ProjectId", "ProjectId is required.");
        }

        if (Project.TimeBase.PulsesPerQuarter is < 24 or > 32_767)
        {
            AddError(Diagnostics, "MUSIC_PPQ_RANGE", "/TimeBase/PulsesPerQuarter", "PulsesPerQuarter must be between 24 and 32767.");
        }

        ValidateTempoMap(Project, Diagnostics);
        ValidateMeterMap(Project, Diagnostics);
        ValidateIds(Project, Diagnostics);
        ValidatePatterns(Project, Diagnostics);
        ValidateTracks(Project, Diagnostics);
        ValidateProfiles(Project, Diagnostics);
        ValidateMixerGraph(Project, Diagnostics);
        ValidateAutomation(Project, ProfileId, Diagnostics);
        ValidateArrangement(Project, Diagnostics);

        if (RenderReady)
        {
            ValidateAssets(Project, ProjectPath, ProfileId, Diagnostics);
        }

        return new ValidationResult(Diagnostics.OrderBy(Item => Item.Pointer, StringComparer.Ordinal).ThenBy(Item => Item.Code, StringComparer.Ordinal).ToArray());
    }

    private static void ValidateTempoMap(ProjectDocument Project, List<Diagnostic> Diagnostics)
    {
        if (Project.TempoMap.Count == 0 || !IsBeginning(Project.TempoMap[0].At))
        {
            AddError(Diagnostics, "MUSIC_TEMPO_INITIAL", "/TempoMap", "TempoMap must start at bar 1, beat 1, tick 0.");
        }

        for (var Index = 0; Index < Project.TempoMap.Count; Index++)
        {
            var Item = Project.TempoMap[Index];
            if (Index > 0 && ComparePositions(Project.TempoMap[Index - 1].At, Item.At) >= 0)
            {
                AddError(Diagnostics, "MUSIC_TEMPO_ORDER", $"/TempoMap/{Index}/At", "Tempo changes must be in strictly increasing musical-position order.");
            }

            if (!double.IsFinite(Item.Bpm) || Item.Bpm is < 20 or > 400)
            {
                AddError(Diagnostics, "MUSIC_TEMPO_RANGE", $"/TempoMap/{Index}/Bpm", "Bpm must be finite and between 20 and 400.");
            }

            if (!string.Equals(Item.Curve, "Step", StringComparison.Ordinal))
            {
                AddError(Diagnostics, "MUSIC_TEMPO_CURVE_UNSUPPORTED", $"/TempoMap/{Index}/Curve", "Phase one supports only Step tempo changes.");
            }
        }
    }

    private static void ValidateMeterMap(ProjectDocument Project, List<Diagnostic> Diagnostics)
    {
        if (Project.MeterMap.Count == 0 || !IsBeginning(Project.MeterMap[0].At))
        {
            AddError(Diagnostics, "MUSIC_METER_INITIAL", "/MeterMap", "MeterMap must start at bar 1, beat 1, tick 0.");
        }

        for (var Index = 0; Index < Project.MeterMap.Count; Index++)
        {
            var Item = Project.MeterMap[Index];
            if (Index > 0 && ComparePositions(Project.MeterMap[Index - 1].At, Item.At) >= 0)
            {
                AddError(Diagnostics, "MUSIC_METER_ORDER", $"/MeterMap/{Index}/At", "Meter changes must be in strictly increasing musical-position order.");
            }

            if (Item.Numerator is < 1 or > 32 || Item.Denominator is < 1 or > 32 || (Item.Denominator & (Item.Denominator - 1)) != 0)
            {
                AddError(Diagnostics, "MUSIC_METER_RANGE", $"/MeterMap/{Index}", "Meter must have numerator 1..32 and a power-of-two denominator up to 32.");
            }

            if (Item.At.Beat != 1 || Item.At.Tick != 0)
            {
                AddError(Diagnostics, "MUSIC_METER_BOUNDARY", $"/MeterMap/{Index}/At", "Phase-one meter changes must occur at a bar boundary.");
            }
        }
    }

    private static void ValidateIds(ProjectDocument Project, List<Diagnostic> Diagnostics)
    {
        var Seen = new Dictionary<string, string>(StringComparer.Ordinal);
        AddIds(Project.Patterns.Select((Item, Index) => (Item.Id, $"/Patterns/{Index}/Id")), Seen, Diagnostics);
        AddIds(Project.Tracks.Select((Item, Index) => (Item.Id, $"/Tracks/{Index}/Id")), Seen, Diagnostics);
        AddIds(Project.Palette.Select((Item, Index) => (Item.Id, $"/Palette/{Index}/Id")), Seen, Diagnostics);
        AddIds(Project.RenderProfiles.Select((Item, Index) => (Item.Id, $"/RenderProfiles/{Index}/Id")), Seen, Diagnostics);
        AddIds(Project.Assets.Select((Item, Index) => (Item.Id, $"/Assets/{Index}/Id")), Seen, Diagnostics);
        AddIds(Project.Buses.Select((Item, Index) => (Item.Id, $"/Buses/{Index}/Id")), Seen, Diagnostics);
        AddIds(Project.Automation.Select((Item, Index) => (Item.Id, $"/Automation/{Index}/Id")), Seen, Diagnostics);
        AddIds(Project.Arrangement.Sections.Select((Item, Index) => (Item.Id, $"/Arrangement/Sections/{Index}/Id")), Seen, Diagnostics);
        AddIds(Project.Arrangement.Markers.Select((Item, Index) => (Item.Id, $"/Arrangement/Markers/{Index}/Id")), Seen, Diagnostics);
    }

    private static void AddIds(IEnumerable<(string Id, string Pointer)> Items, Dictionary<string, string> Seen, List<Diagnostic> Diagnostics)
    {
        foreach (var (Id, Pointer) in Items)
        {
            if (string.IsNullOrWhiteSpace(Id))
            {
                AddError(Diagnostics, "MUSIC_ID_REQUIRED", Pointer, "A stable ID is required.");
            }
            else if (!Seen.TryAdd(Id, Pointer))
            {
                AddError(Diagnostics, "MUSIC_ID_DUPLICATE", Pointer, $"ID '{Id}' is already used at {Seen[Id]}.");
            }
        }
    }

    private static void ValidatePatterns(ProjectDocument Project, List<Diagnostic> Diagnostics)
    {
        for (var PatternIndex = 0; PatternIndex < Project.Patterns.Count; PatternIndex++)
        {
            var Pattern = Project.Patterns[PatternIndex];
            if (!Rational.TryParse(Pattern.LengthQ, out var Length) || Length <= Rational.Zero)
            {
                AddError(Diagnostics, "MUSIC_RATIONAL_INVALID", $"/Patterns/{PatternIndex}/LengthQ", "LengthQ must be a positive rational quarter-note value.");
                continue;
            }

            var NoteIds = new HashSet<string>(StringComparer.Ordinal);
            for (var NoteIndex = 0; NoteIndex < Pattern.NoteEvents.Count; NoteIndex++)
            {
                var Note = Pattern.NoteEvents[NoteIndex];
                var Pointer = $"/Patterns/{PatternIndex}/NoteEvents/{NoteIndex}";
                if (!NoteIds.Add(Note.Id))
                {
                    AddError(Diagnostics, "MUSIC_NOTE_ID_DUPLICATE", $"{Pointer}/Id", $"Note ID '{Note.Id}' is duplicated within the pattern.");
                }

                if (!Pitch.TryParseMidiNote(Note.Pitch, out _))
                {
                    AddError(Diagnostics, "MUSIC_PITCH_INVALID", $"{Pointer}/Pitch", $"Pitch '{Note.Pitch}' is invalid.");
                }

                if (Note.Velocity is < 1 or > 127)
                {
                    AddError(Diagnostics, "MUSIC_VELOCITY_RANGE", $"{Pointer}/Velocity", "Velocity must be between 1 and 127.");
                }

                ValidateArticulation(Note.Articulation ?? "Default", $"{Pointer}/Articulation", Diagnostics);

                if (!Rational.TryParse(Note.OffsetQ, out var Offset) || Offset < Rational.Zero ||
                    !Rational.TryParse(Note.DurationQ, out var Duration) || Duration <= Rational.Zero)
                {
                    AddError(Diagnostics, "MUSIC_RATIONAL_INVALID", Pointer, "OffsetQ must be non-negative and DurationQ must be positive.");
                    continue;
                }

                if (Offset + Duration > Length)
                {
                    AddError(Diagnostics, "MUSIC_TIME_OUT_OF_RANGE", Pointer, $"Note '{Note.Id}' ends after pattern '{Pattern.Id}'.");
                }
            }

            for (var HitIndex = 0; HitIndex < Pattern.DrumHits.Count; HitIndex++)
            {
                var Hit = Pattern.DrumHits[HitIndex];
                var Pointer = $"/Patterns/{PatternIndex}/DrumHits/{HitIndex}";
                if (!NoteIds.Add(Hit.Id))
                {
                    AddError(Diagnostics, "MUSIC_NOTE_ID_DUPLICATE", $"{Pointer}/Id", $"Event ID '{Hit.Id}' is duplicated within the pattern.");
                }

                if (string.IsNullOrWhiteSpace(Hit.Sound))
                {
                    AddError(Diagnostics, "MUSIC_DRUM_SOUND_REQUIRED", $"{Pointer}/Sound", "Drum Sound is required.");
                }

                if (Hit.Velocity is < 1 or > 127)
                {
                    AddError(Diagnostics, "MUSIC_VELOCITY_RANGE", $"{Pointer}/Velocity", "Velocity must be between 1 and 127.");
                }

                ValidateArticulation(Hit.Articulation ?? "Default", $"{Pointer}/Articulation", Diagnostics);

                if (!double.IsFinite(Hit.GainDb) || Hit.GainDb is < -60 or > 24 ||
                    !double.IsFinite(Hit.Pan) || Hit.Pan is < -1 or > 1 ||
                    !double.IsFinite(Hit.TuneCents) || Hit.TuneCents is < -2_400 or > 2_400 ||
                    Hit.SampleStartOffsetSamples is < 0 or > 10_000_000 ||
                    Hit.DecayMs is double Decay && (!double.IsFinite(Decay) || Decay is < 0 or > 30_000))
                {
                    AddError(Diagnostics, "MUSIC_HIT_EXPRESSION_RANGE", Pointer, "Drum-hit gain, pan, tuning, sample-start offset, or decay is outside its supported range.");
                }

                if (Project.SchemaVersion is not ("0.4.0" or "0.5.0" or "0.6.0") && HasExpression(Hit))
                {
                    AddError(Diagnostics, "MUSIC_SCHEMA_VERSION", Pointer, "Non-default drum-hit expression requires schema version 0.4.0.");
                }

                if (!Rational.TryParse(Hit.OffsetQ, out var Offset) || Offset < Rational.Zero ||
                    !Rational.TryParse(Hit.DurationQ, out var Duration) || Duration <= Rational.Zero || Offset + Duration > Length)
                {
                    AddError(Diagnostics, "MUSIC_TIME_OUT_OF_RANGE", Pointer, "Drum hit timing must be positive and remain within the pattern.");
                }
            }
        }
    }

    private static void ValidateTracks(ProjectDocument Project, List<Diagnostic> Diagnostics)
    {
        var PatternIds = Project.Patterns.Select(Item => Item.Id).ToHashSet(StringComparer.Ordinal);
        var PaletteIds = Project.Palette.Select(Item => Item.Id).ToHashSet(StringComparer.Ordinal);
        var AssetIds = Project.Assets.Select(Item => Item.Id).ToHashSet(StringComparer.Ordinal);
        for (var TrackIndex = 0; TrackIndex < Project.Tracks.Count; TrackIndex++)
        {
            var Track = Project.Tracks[TrackIndex];
            if (Track.Kind is not ("Instrument" or "Drums" or "Audio"))
            {
                AddError(Diagnostics, "MUSIC_TRACK_KIND", $"/Tracks/{TrackIndex}/Kind", "Kind must be Instrument, Drums, or Audio.");
            }

            if (Track.Kind is "Instrument" or "Drums" && (Track.InstrumentRef is null || !PaletteIds.Contains(Track.InstrumentRef)))
            {
                AddError(Diagnostics, "MUSIC_REFERENCE_MISSING", $"/Tracks/{TrackIndex}/InstrumentRef", $"Palette entry '{Track.InstrumentRef}' does not exist.");
            }

            if (Track.Kind == "Audio" && Track.InstrumentRef is not null)
            {
                AddError(Diagnostics, "MUSIC_AUDIO_INSTRUMENT", $"/Tracks/{TrackIndex}/InstrumentRef", "Audio tracks cannot declare InstrumentRef.");
            }

            if (!double.IsFinite(Track.Mixer.VolumeDb) || Track.Mixer.VolumeDb is < -120 or > 24)
            {
                AddError(Diagnostics, "MUSIC_VOLUME_RANGE", $"/Tracks/{TrackIndex}/Mixer/VolumeDb", "VolumeDb must be finite and between -120 and 24.");
            }

            if (!double.IsFinite(Track.Mixer.Pan) || Track.Mixer.Pan is < -1 or > 1)
            {
                AddError(Diagnostics, "MUSIC_PAN_RANGE", $"/Tracks/{TrackIndex}/Mixer/Pan", "Pan must be finite and between -1 and 1.");
            }

            for (var ClipIndex = 0; ClipIndex < Track.Clips.Count; ClipIndex++)
            {
                var Clip = Track.Clips[ClipIndex];
                if (!PatternIds.Contains(Clip.PatternRef))
                {
                    AddError(Diagnostics, "MUSIC_REFERENCE_MISSING", $"/Tracks/{TrackIndex}/Clips/{ClipIndex}/PatternRef", $"Pattern '{Clip.PatternRef}' does not exist.");
                }

                if (Clip.Repetitions is < 1 or > 10_000)
                {
                    AddError(Diagnostics, "MUSIC_REPETITION_RANGE", $"/Tracks/{TrackIndex}/Clips/{ClipIndex}/Repetitions", "Repetitions must be between 1 and 10000.");
                }
            }

            for (var ClipIndex = 0; ClipIndex < Track.AudioClips.Count; ClipIndex++)
            {
                var Clip = Track.AudioClips[ClipIndex];
                var Pointer = $"/Tracks/{TrackIndex}/AudioClips/{ClipIndex}";
                if (!AssetIds.Contains(Clip.AssetRef))
                {
                    AddError(Diagnostics, "MUSIC_REFERENCE_MISSING", $"{Pointer}/AssetRef", $"Audio asset '{Clip.AssetRef}' does not exist.");
                }

                if (Clip.SourceOffsetSamples < 0 || Clip.DurationSamples is <= 0 || Clip.FadeInSamples < 0 || Clip.FadeOutSamples < 0)
                {
                    AddError(Diagnostics, "MUSIC_AUDIO_CLIP_RANGE", Pointer, "Audio clip offsets/fades must be non-negative and DurationSamples, when set, must be positive.");
                }

                if (!double.IsFinite(Clip.GainDb) || Clip.GainDb is < -120 or > 24)
                {
                    AddError(Diagnostics, "MUSIC_VOLUME_RANGE", $"{Pointer}/GainDb", "GainDb must be finite and between -120 and 24.");
                }
            }
        }
    }

    private static void ValidateProfiles(ProjectDocument Project, List<Diagnostic> Diagnostics)
    {
        var PaletteIds = Project.Palette.Select(Item => Item.Id).ToHashSet(StringComparer.Ordinal);
        var Assets = Project.Assets.GroupBy(Item => Item.Id, StringComparer.Ordinal).ToDictionary(Item => Item.Key, Item => Item.First(), StringComparer.Ordinal);
        var AssetIds = Assets.Keys.ToHashSet(StringComparer.Ordinal);
        for (var ProfileIndex = 0; ProfileIndex < Project.RenderProfiles.Count; ProfileIndex++)
        {
            var Profile = Project.RenderProfiles[ProfileIndex];
            if (Profile.SampleRate is < 8_000 or > 384_000)
            {
                AddError(Diagnostics, "MUSIC_SAMPLE_RATE_RANGE", $"/RenderProfiles/{ProfileIndex}/SampleRate", "SampleRate must be between 8000 and 384000.");
            }

            if (!double.IsFinite(Profile.MaximumTailSeconds) || Profile.MaximumTailSeconds is < 0 or > 30)
            {
                AddError(Diagnostics, "MUSIC_TAIL_RANGE", $"/RenderProfiles/{ProfileIndex}/MaximumTailSeconds", "MaximumTailSeconds must be finite and between 0 and 30.");
            }

            for (var BindingIndex = 0; BindingIndex < Profile.Bindings.Count; BindingIndex++)
            {
                var Binding = Profile.Bindings[BindingIndex];
                var Pointer = $"/RenderProfiles/{ProfileIndex}/Bindings/{BindingIndex}";
                if (!PaletteIds.Contains(Binding.PaletteRef))
                {
                    AddError(Diagnostics, "MUSIC_REFERENCE_MISSING", $"{Pointer}/PaletteRef", "Render binding references a missing palette entry.");
                }

                if (!string.Equals(Binding.Backend, "Plugin", StringComparison.Ordinal) && Binding.Plugin is not null)
                {
                    AddError(Diagnostics, "MUSIC_PLUGIN_BINDING_UNEXPECTED", $"{Pointer}/Plugin", "Plugin is only valid when Backend is Plugin.");
                }

                if (string.Equals(Binding.Backend, "FluidSynth", StringComparison.Ordinal))
                {
                    if (string.IsNullOrWhiteSpace(Binding.AssetRef) || !AssetIds.Contains(Binding.AssetRef))
                    {
                        AddError(Diagnostics, "MUSIC_REFERENCE_MISSING", $"{Pointer}/AssetRef", "FluidSynth binding references a missing SoundFont asset.");
                    }

                    if (Binding.Sampler is not null)
                    {
                        AddError(Diagnostics, "MUSIC_SAMPLER_UNEXPECTED", $"{Pointer}/Sampler", "FluidSynth bindings cannot declare a Sampler map.");
                    }
                }
                else if (string.Equals(Binding.Backend, BuiltinSynthDefinition.Backend, StringComparison.Ordinal))
                {
                    if (Project.SchemaVersion == "0.1.0")
                    {
                        AddError(Diagnostics, "MUSIC_SCHEMA_VERSION", $"{Pointer}/Backend", "BuiltinSynth bindings require schema version 0.2.0 or newer.");
                    }

                    if (!string.IsNullOrWhiteSpace(Binding.AssetRef))
                    {
                        AddError(Diagnostics, "MUSIC_BINDING_ASSET_UNEXPECTED", $"{Pointer}/AssetRef", "BuiltinSynth is asset-free and must not declare AssetRef.");
                    }

                    if (Binding.Sampler is not null)
                    {
                        AddError(Diagnostics, "MUSIC_SAMPLER_UNEXPECTED", $"{Pointer}/Sampler", "BuiltinSynth bindings cannot declare a Sampler map.");
                    }

                    var Preset = Binding.Preset ?? "Init";
                    if (!BuiltinSynthDefinition.Presets.Contains(Preset))
                    {
                        AddError(Diagnostics, "MUSIC_SYNTH_PRESET_UNSUPPORTED", $"{Pointer}/Preset", $"BuiltinSynth preset '{Preset}' is unsupported.");
                    }

                    foreach (var Parameter in Binding.Parameters ?? new Dictionary<string, double>())
                    {
                        if (!BuiltinSynthDefinition.ParameterRanges.TryGetValue(Parameter.Key, out var Range))
                        {
                            AddError(Diagnostics, "MUSIC_SYNTH_PARAMETER_UNSUPPORTED", $"{Pointer}/Parameters/{Parameter.Key}", $"BuiltinSynth parameter '{Parameter.Key}' is unsupported.");
                        }
                        else if (!double.IsFinite(Parameter.Value) || Parameter.Value < Range.Minimum || Parameter.Value > Range.Maximum || Parameter.Key == "VoiceLimit" && Parameter.Value != Math.Truncate(Parameter.Value))
                        {
                            AddError(Diagnostics, "MUSIC_SYNTH_PARAMETER_RANGE", $"{Pointer}/Parameters/{Parameter.Key}", $"BuiltinSynth parameter '{Parameter.Key}' must be within {Range.Minimum}..{Range.Maximum}.");
                        }
                    }
                }
                else if (string.Equals(Binding.Backend, WavetableSynthDefinition.Backend, StringComparison.Ordinal))
                {
                    if (Project.SchemaVersion == "0.1.0")
                    {
                        AddError(Diagnostics, "MUSIC_SCHEMA_VERSION", $"{Pointer}/Backend", "WavetableSynth bindings require schema version 0.2.0 or newer.");
                    }
                    if (!string.IsNullOrWhiteSpace(Binding.AssetRef))
                    {
                        AddError(Diagnostics, "MUSIC_BINDING_ASSET_UNEXPECTED", $"{Pointer}/AssetRef", "WavetableSynth is asset-free and must not declare AssetRef.");
                    }
                    if (Binding.Sampler is not null)
                    {
                        AddError(Diagnostics, "MUSIC_SAMPLER_UNEXPECTED", $"{Pointer}/Sampler", "WavetableSynth bindings cannot declare a Sampler map.");
                    }
                    var Preset = Binding.Preset ?? "AnalogMorph";
                    if (!WavetableSynthDefinition.Presets.Contains(Preset))
                    {
                        AddError(Diagnostics, "MUSIC_SYNTH_PRESET_UNSUPPORTED", $"{Pointer}/Preset", $"WavetableSynth preset '{Preset}' is unsupported.");
                    }
                    foreach (var Parameter in Binding.Parameters ?? new Dictionary<string, double>())
                    {
                        if (!WavetableSynthDefinition.ParameterRanges.TryGetValue(Parameter.Key, out var Range))
                        {
                            AddError(Diagnostics, "MUSIC_SYNTH_PARAMETER_UNSUPPORTED", $"{Pointer}/Parameters/{Parameter.Key}", $"WavetableSynth parameter '{Parameter.Key}' is unsupported.");
                        }
                        else if (!double.IsFinite(Parameter.Value) || Parameter.Value < Range.Minimum || Parameter.Value > Range.Maximum || Parameter.Key == "VoiceLimit" && Parameter.Value != Math.Truncate(Parameter.Value))
                        {
                            AddError(Diagnostics, "MUSIC_SYNTH_PARAMETER_RANGE", $"{Pointer}/Parameters/{Parameter.Key}", $"WavetableSynth parameter '{Parameter.Key}' must be within {Range.Minimum}..{Range.Maximum}.");
                        }
                    }
                }
                else if (string.Equals(Binding.Backend, LayeredSamplerDefinition.Backend, StringComparison.Ordinal))
                {
                    ValidateSamplerBinding(Project, Binding, Pointer, Assets, Diagnostics);
                }
                else if (string.Equals(Binding.Backend, "Plugin", StringComparison.Ordinal))
                {
                    ValidatePluginBinding(Project, Binding, Pointer, Assets, Diagnostics);
                }
                else
                {
                    AddError(Diagnostics, "MUSIC_BACKEND_UNSUPPORTED", $"{Pointer}/Backend", $"Renderer backend '{Binding.Backend}' is unsupported.");
                }

                if (!string.Equals(Binding.Backend, LayeredSamplerDefinition.Backend, StringComparison.Ordinal) && BindingUsesExpressiveDrums(Project, Binding))
                {
                    AddError(Diagnostics, "MUSIC_HIT_EXPRESSION_UNSUPPORTED", $"{Pointer}/Backend", $"Renderer backend '{Binding.Backend}' does not support non-default drum-hit expression; use LayeredSampler or remove the expression values.");
                }

                if (Binding.Bank is < 0 or > 16_383 || Binding.Program is < 0 or > 127)
                {
                    AddError(Diagnostics, "MUSIC_MIDI_PROGRAM_RANGE", Pointer, "Bank must be 0..16383 and Program must be 0..127.");
                }

                if (Binding.DrumMap.Any(Item => Item.Value is < 0 or > 127))
                {
                    AddError(Diagnostics, "MUSIC_DRUM_MAP_RANGE", $"{Pointer}/DrumMap", "Drum map MIDI notes must be between 0 and 127.");
                }
            }
        }
    }

    private static void ValidateMixerGraph(ProjectDocument Project, List<Diagnostic> Diagnostics)
    {
        var BusIds = Project.Buses.Select(Item => Item.Id).ToHashSet(StringComparer.Ordinal);
        if (Project.Buses.Count > 0 && !BusIds.Contains("Bus.Master"))
        {
            AddError(Diagnostics, "MUSIC_MASTER_BUS_MISSING", "/Buses", "A project with explicit buses must define Bus.Master.");
        }

        for (var Index = 0; Index < Project.Tracks.Count; Index++)
        {
            ValidateMixer(Project, Project.Tracks[Index].Mixer, $"/Tracks/{Index}/Mixer", BusIds, Project.Buses.Count == 0, Diagnostics);
        }

        for (var Index = 0; Index < Project.Buses.Count; Index++)
        {
            ValidateMixer(Project, Project.Buses[Index].Mixer, $"/Buses/{Index}/Mixer", BusIds, false, Diagnostics);
        }

        var Edges = Project.Buses.ToDictionary(Item => Item.Id, _ => new List<string>(), StringComparer.Ordinal);
        foreach (var Bus in Project.Buses)
        {
            if (Bus.Mixer.OutputBusRef != Bus.Id && BusIds.Contains(Bus.Mixer.OutputBusRef))
            {
                Edges[Bus.Id].Add(Bus.Mixer.OutputBusRef);
            }

            Edges[Bus.Id].AddRange(Bus.Mixer.Sends.Where(Item => BusIds.Contains(Item.BusRef)).Select(Item => Item.BusRef));
        }

        var State = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var BusId in BusIds)
        {
            if (HasCycle(BusId, Edges, State))
            {
                AddError(Diagnostics, "MUSIC_MIXER_CYCLE", "/Buses", "The bus output/send graph contains a cycle.");
                break;
            }
        }
    }

    private static void ValidateMixer(ProjectDocument Project, MixerChannel Mixer, string Pointer, HashSet<string> BusIds, bool AllowImplicitMaster, List<Diagnostic> Diagnostics)
    {
        if (!(AllowImplicitMaster && Mixer.OutputBusRef == "Bus.Master") && !BusIds.Contains(Mixer.OutputBusRef))
        {
            AddError(Diagnostics, "MUSIC_REFERENCE_MISSING", $"{Pointer}/OutputBusRef", $"Output bus '{Mixer.OutputBusRef}' does not exist.");
        }

        for (var Index = 0; Index < Mixer.Sends.Count; Index++)
        {
            var Send = Mixer.Sends[Index];
            if (!BusIds.Contains(Send.BusRef))
            {
                AddError(Diagnostics, "MUSIC_REFERENCE_MISSING", $"{Pointer}/Sends/{Index}/BusRef", $"Send bus '{Send.BusRef}' does not exist.");
            }

            if (Send.Position is not ("PreFader" or "PostFader") || !double.IsFinite(Send.LevelDb) || Send.LevelDb is < -120 or > 24)
            {
                AddError(Diagnostics, "MUSIC_SEND_INVALID", $"{Pointer}/Sends/{Index}", "A send needs PreFader/PostFader position and a finite level from -120 to 24 dB.");
            }
        }

        var EffectIds = new HashSet<string>(StringComparer.Ordinal);
        for (var Index = 0; Index < Mixer.Inserts.Count; Index++)
        {
            var Effect = Mixer.Inserts[Index];
            if (!EffectIds.Add(Effect.Id))
            {
                AddError(Diagnostics, "MUSIC_EFFECT_ID_DUPLICATE", $"{Pointer}/Inserts/{Index}/Id", $"Effect ID '{Effect.Id}' is duplicated in its chain.");
            }

            if (!SupportedEffects.Contains(Effect.Type))
            {
                AddError(Diagnostics, "MUSIC_EFFECT_UNSUPPORTED", $"{Pointer}/Inserts/{Index}/Type", $"Effect '{Effect.Type}' is not supported in phase two.");
            }

            if (Effect.Parameters.Any(Item => !double.IsFinite(Item.Value)))
            {
                AddError(Diagnostics, "MUSIC_EFFECT_PARAMETER", $"{Pointer}/Inserts/{Index}/Parameters", "Effect parameters must be finite numbers.");
            }

            if (Effect.Mix is { } Mix && (!double.IsFinite(Mix) || Mix is < 0 or > 1))
            {
                AddError(Diagnostics, "MUSIC_EFFECT_MIX", $"{Pointer}/Inserts/{Index}/Mix", "Effect Mix must be finite and within 0..1.");
            }

            if (Effect.Type == "Plugin")
            {
                if (Project.SchemaVersion != "0.6.0") AddError(Diagnostics, "MUSIC_SCHEMA_VERSION", $"{Pointer}/Inserts/{Index}/Type", "Plugin effects require schema version 0.6.0.");
                if (Effect.Parameters.Count > 0) AddError(Diagnostics, "MUSIC_PLUGIN_EFFECT_CONFLICT", $"{Pointer}/Inserts/{Index}/Parameters", "Plugin effects store static values in Plugin.Parameters, not Effect.Parameters.");
                ValidatePluginObject(Effect.Plugin, $"{Pointer}/Inserts/{Index}/Plugin", Project.Assets.GroupBy(Item => Item.Id, StringComparer.Ordinal).ToDictionary(Item => Item.Key, Item => Item.First(), StringComparer.Ordinal), Diagnostics);
            }
            else if (Effect.Plugin is not null)
            {
                AddError(Diagnostics, "MUSIC_PLUGIN_EFFECT_UNEXPECTED", $"{Pointer}/Inserts/{Index}/Plugin", "Plugin is only valid when effect Type is Plugin.");
            }
        }
    }

    private static bool HasCycle(string BusId, IReadOnlyDictionary<string, List<string>> Edges, Dictionary<string, int> State)
    {
        if (State.TryGetValue(BusId, out var Existing))
        {
            return Existing == 1;
        }

        State[BusId] = 1;
        foreach (var Target in Edges[BusId])
        {
            if (Target == BusId || HasCycle(Target, Edges, State))
            {
                return true;
            }
        }

        State[BusId] = 2;
        return false;
    }

    private static void ValidateAutomation(ProjectDocument Project, string? ProfileId, List<Diagnostic> Diagnostics)
    {
        var PerformanceControls = new HashSet<string>(["Sustain", "Sostenuto", "SoftPedal", "Modulation", "Expression", "PitchBend", "ChannelPressure"], StringComparer.Ordinal);
        var Targets = Project.Tracks.Select(Item => $"{Item.Id}/Mixer/VolumeDb")
            .Concat(Project.Tracks.Select(Item => $"{Item.Id}/Mixer/Pan"))
            .Concat(Project.Buses.Select(Item => $"{Item.Id}/Mixer/VolumeDb"))
            .Concat(Project.Buses.Select(Item => $"{Item.Id}/Mixer/Pan"))
            .ToHashSet(StringComparer.Ordinal);
        for (var Index = 0; Index < Project.Automation.Count; Index++)
        {
            var Lane = Project.Automation[Index];
            var Performance = TryGetPerformanceTarget(Project, Lane.Target, PerformanceControls);
            var PluginParameter = TryGetPluginParameterTarget(Project, Lane.Target);
            if (!Targets.Contains(Lane.Target) && Performance is null && PluginParameter is null)
            {
                AddError(Diagnostics, "MUSIC_AUTOMATION_TARGET", $"/Automation/{Index}/Target", $"Automation target '{Lane.Target}' is not supported.");
            }
            else if (Performance is not null && !Project.RenderProfiles.Where(Item => ProfileId is null || Item.Id == ProfileId).SelectMany(Item => Item.Bindings)
                         .Any(Item => Item.PaletteRef == Performance.Value.Track.InstrumentRef && Item.Backend == "Plugin"))
            {
                AddError(Diagnostics, "MUSIC_PLUGIN_CONTROL_BACKEND", $"/Automation/{Index}/Target", $"Performance control '{Performance.Value.Control}' currently requires the Plugin backend.");
            }
            else if (PluginParameter is not null && Project.SchemaVersion != "0.6.0")
            {
                AddError(Diagnostics, "MUSIC_SCHEMA_VERSION", $"/Automation/{Index}/Target", "Plugin parameter automation requires schema version 0.6.0.");
            }
            else if (PluginParameter is not null && PluginParameter.Value.Effect.Bypass)
            {
                AddError(Diagnostics, "MUSIC_PLUGIN_AUTOMATION_BYPASSED", $"/Automation/{Index}/Target", "Plugin parameter automation cannot target a bypassed effect.");
            }

            if (Lane.Interpolation is not ("Step" or "Linear"))
            {
                AddError(Diagnostics, "MUSIC_AUTOMATION_INTERPOLATION", $"/Automation/{Index}/Interpolation", "Interpolation must be Step or Linear.");
            }

            if (Lane.Points.Count == 0)
            {
                AddError(Diagnostics, "MUSIC_AUTOMATION_EMPTY", $"/Automation/{Index}/Points", "Automation lanes require at least one point.");
            }

            for (var PointIndex = 1; PointIndex < Lane.Points.Count; PointIndex++)
            {
                if (ComparePositions(Lane.Points[PointIndex - 1].At, Lane.Points[PointIndex].At) >= 0)
                {
                    AddError(Diagnostics, "MUSIC_AUTOMATION_ORDER", $"/Automation/{Index}/Points/{PointIndex}/At", "Automation points must be in strictly increasing order.");
                }
            }

            if (Performance is not null)
            {
                var Minimum = Performance.Value.Control == "PitchBend" ? -1d : 0d;
                foreach (var (Point, PointIndex) in Lane.Points.Select((Item, PointIndex) => (Item, PointIndex)))
                {
                    if (!double.IsFinite(Point.Value) || Point.Value < Minimum || Point.Value > 1)
                    {
                        AddError(Diagnostics, "MUSIC_PLUGIN_CONTROL_RANGE", $"/Automation/{Index}/Points/{PointIndex}/Value",
                            $"Performance control '{Performance.Value.Control}' must be in {Minimum}..1.");
                    }
                }
            }
            else if (PluginParameter is not null)
            {
                var IsVst3 = PluginParameter.Value.Binding.Format == "Vst3";
                foreach (var (Point, PointIndex) in Lane.Points.Select((Item, PointIndex) => (Item, PointIndex)))
                {
                    if (!double.IsFinite(Point.Value) || IsVst3 && Point.Value is < 0 or > 1)
                    {
                        AddError(Diagnostics, "MUSIC_PLUGIN_PARAMETER_RANGE", $"/Automation/{Index}/Points/{PointIndex}/Value",
                            IsVst3 ? "VST3 plugin parameter automation must be normalized to 0..1." : "CLAP plugin parameter automation must be finite.");
                    }
                }
            }
        }
    }

    private static (Track Track, string Control)? TryGetPerformanceTarget(ProjectDocument Project, string Target, IReadOnlySet<string> Controls)
    {
        const string Marker = "/Performance/";
        var MarkerIndex = Target.LastIndexOf(Marker, StringComparison.Ordinal);
        if (MarkerIndex <= 0) return null;
        var TrackId = Target[..MarkerIndex];
        var Control = Target[(MarkerIndex + Marker.Length)..];
        var Track = Project.Tracks.FirstOrDefault(Item => Item.Id == TrackId);
        return Track is not null && Controls.Contains(Control) ? (Track, Control) : null;
    }

    private static (EffectDefinition Effect, PluginRenderBinding Binding, uint ParameterId)? TryGetPluginParameterTarget(ProjectDocument Project, string Target)
    {
        const string InsertMarker = "/Mixer/Inserts/";
        const string ParameterMarker = "/PluginParameter/";
        var InsertIndex = Target.IndexOf(InsertMarker, StringComparison.Ordinal);
        if (InsertIndex <= 0) return null;
        var ParameterIndex = Target.IndexOf(ParameterMarker, InsertIndex + InsertMarker.Length, StringComparison.Ordinal);
        if (ParameterIndex <= InsertIndex + InsertMarker.Length || !uint.TryParse(Target[(ParameterIndex + ParameterMarker.Length)..], out var ParameterId)) return null;
        var ChannelId = Target[..InsertIndex];
        var EffectId = Target[(InsertIndex + InsertMarker.Length)..ParameterIndex];
        var Mixer = Project.Tracks.FirstOrDefault(Item => Item.Id == ChannelId)?.Mixer
            ?? Project.Buses.FirstOrDefault(Item => Item.Id == ChannelId)?.Mixer;
        var Effect = Mixer?.Inserts.FirstOrDefault(Item => Item.Id == EffectId);
        return Effect?.Type == "Plugin" && Effect.Plugin is not null ? (Effect, Effect.Plugin, ParameterId) : null;
    }

    private static void ValidateArrangement(ProjectDocument Project, List<Diagnostic> Diagnostics)
    {
        for (var Index = 0; Index < Project.Arrangement.Sections.Count; Index++)
        {
            if (Project.Arrangement.Sections[Index].LengthBars <= 0)
            {
                AddError(Diagnostics, "MUSIC_SECTION_LENGTH", $"/Arrangement/Sections/{Index}/LengthBars", "Section length must be positive.");
            }
        }
    }

    private static void ValidateAssets(ProjectDocument Project, string? ProjectPath, string? ProfileId, List<Diagnostic> Diagnostics)
    {
        if (ProjectPath is null)
        {
            AddError(Diagnostics, "MUSIC_PROJECT_PATH_REQUIRED", string.Empty, "Render-ready validation requires the project file path.");
            return;
        }

        var Profile = ProfileId is null
            ? Project.RenderProfiles.FirstOrDefault()
            : Project.RenderProfiles.FirstOrDefault(Item => Item.Id == ProfileId);
        if (Profile is null)
        {
            AddError(Diagnostics, "MUSIC_PROFILE_MISSING", "/RenderProfiles", $"Render profile '{ProfileId ?? "<default>"}' does not exist.");
            return;
        }

        var RequiredAssets = Profile.Bindings.Where(Item => !string.IsNullOrWhiteSpace(Item.AssetRef)).Select(Item => Item.AssetRef!)
            .Concat(Profile.Bindings.SelectMany(Item => Item.Sampler?.Zones ?? []).Select(Item => Item.AssetRef))
            .Concat(Profile.Bindings.Where(Item => !string.IsNullOrWhiteSpace(Item.Plugin?.StateAssetRef)).Select(Item => Item.Plugin!.StateAssetRef!))
            .Concat(Project.Tracks.SelectMany(Item => Item.Mixer.Inserts).Concat(Project.Buses.SelectMany(Item => Item.Mixer.Inserts))
                .Where(Item => !string.IsNullOrWhiteSpace(Item.Plugin?.StateAssetRef)).Select(Item => Item.Plugin!.StateAssetRef!))
            .Concat(Project.Tracks.SelectMany(Item => Item.AudioClips).Select(Item => Item.AssetRef))
            .ToHashSet(StringComparer.Ordinal);
        var Root = Path.GetFullPath(Path.GetDirectoryName(ProjectPath) ?? ".");
        var FileSystem = new WorkspaceFileSystem(Root);
        var PresentAssets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var Asset in Project.Assets.Where(Item => RequiredAssets.Contains(Item.Id)))
        {
            PresentAssets.Add(Asset.Id);
            string FullPath;
            try
            {
                FullPath = FileSystem.ResolveExistingFile(Asset.Path);
            }
            catch (ArgumentException)
            {
                AddError(Diagnostics, "MUSIC_ASSET_PATH", "/Assets", $"Asset '{Asset.Id}' must use a safe relative path: {Asset.Path}.");
                continue;
            }
            catch (IOException)
            {
                AddError(Diagnostics, "MUSIC_ASSET_MISSING", "/Assets", $"Asset '{Asset.Id}' is missing: {Asset.Path}.");
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                AddError(Diagnostics, "MUSIC_ASSET_PATH", "/Assets", $"Asset '{Asset.Id}' escapes the project root or crosses a symbolic link/junction: {Asset.Path}.");
                continue;
            }

            if (!string.IsNullOrWhiteSpace(Asset.Sha256))
            {
                var ActualHash = FileHash.GetSha256(FullPath);
                if (!string.Equals(ActualHash, Asset.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    AddError(Diagnostics, "MUSIC_ASSET_HASH", "/Assets", $"Asset '{Asset.Id}' does not match its SHA-256 hash.");
                }
            }
        }

        foreach (var MissingAssetId in RequiredAssets.Except(PresentAssets, StringComparer.Ordinal))
        {
            AddError(Diagnostics, "MUSIC_ASSET_MISSING", "/Assets", $"Required asset '{MissingAssetId}' is not declared.");
        }
    }

    private static bool IsBeginning(MusicalPosition Position) => Position.Bar == 1 && Position.Beat == 1 && Position.Tick == 0;

    private static void ValidateSamplerBinding(
        ProjectDocument Project,
        RenderBinding Binding,
        string Pointer,
        IReadOnlyDictionary<string, ProjectAsset> Assets,
        List<Diagnostic> Diagnostics)
    {
        if (Project.SchemaVersion is not ("0.3.0" or "0.4.0" or "0.5.0" or "0.6.0"))
        {
            AddError(Diagnostics, "MUSIC_SCHEMA_VERSION", $"{Pointer}/Backend", "LayeredSampler bindings require schema version 0.3.0 or newer.");
        }

        if (!string.IsNullOrWhiteSpace(Binding.AssetRef))
        {
            AddError(Diagnostics, "MUSIC_BINDING_ASSET_UNEXPECTED", $"{Pointer}/AssetRef", "LayeredSampler references assets through Sampler.Zones and must not declare binding AssetRef.");
        }

        if (!string.IsNullOrWhiteSpace(Binding.Preset))
        {
            AddError(Diagnostics, "MUSIC_SAMPLER_PRESET_UNEXPECTED", $"{Pointer}/Preset", "LayeredSampler does not use Preset.");
        }

        foreach (var Parameter in Binding.Parameters ?? new Dictionary<string, double>())
        {
            if (!LayeredSamplerDefinition.ParameterRanges.TryGetValue(Parameter.Key, out var Range))
            {
                AddError(Diagnostics, "MUSIC_SAMPLER_PARAMETER_UNSUPPORTED", $"{Pointer}/Parameters/{Parameter.Key}", $"LayeredSampler parameter '{Parameter.Key}' is unsupported.");
            }
            else if (!double.IsFinite(Parameter.Value) || Parameter.Value < Range.Minimum || Parameter.Value > Range.Maximum || Parameter.Key == "VoiceLimit" && Parameter.Value != Math.Truncate(Parameter.Value))
            {
                AddError(Diagnostics, "MUSIC_SAMPLER_PARAMETER_RANGE", $"{Pointer}/Parameters/{Parameter.Key}", $"LayeredSampler parameter '{Parameter.Key}' must be within {Range.Minimum}..{Range.Maximum}.");
            }
        }

        if (Binding.Sampler is null || Binding.Sampler.Zones.Count is < 1 or > 1_024)
        {
            AddError(Diagnostics, "MUSIC_SAMPLER_ZONES", $"{Pointer}/Sampler/Zones", "LayeredSampler requires between 1 and 1024 zones.");
            return;
        }

        var ZoneIds = new HashSet<string>(StringComparer.Ordinal);
        for (var ZoneIndex = 0; ZoneIndex < Binding.Sampler.Zones.Count; ZoneIndex++)
        {
            var Zone = Binding.Sampler.Zones[ZoneIndex];
            var ZonePointer = $"{Pointer}/Sampler/Zones/{ZoneIndex}";
            if (string.IsNullOrWhiteSpace(Zone.Id) || !ZoneIds.Add(Zone.Id))
            {
                AddError(Diagnostics, "MUSIC_SAMPLER_ZONE_ID", $"{ZonePointer}/Id", $"Sampler zone ID '{Zone.Id}' must be non-empty and unique within its binding.");
            }

            if (!Assets.TryGetValue(Zone.AssetRef, out var Asset))
            {
                AddError(Diagnostics, "MUSIC_REFERENCE_MISSING", $"{ZonePointer}/AssetRef", $"Sampler zone references missing asset '{Zone.AssetRef}'.");
            }
            else if (Asset.Kind != "Audio")
            {
                AddError(Diagnostics, "MUSIC_SAMPLER_ASSET_KIND", $"{ZonePointer}/AssetRef", $"Sampler zone asset '{Zone.AssetRef}' must have Kind Audio.");
            }

            if (!Pitch.TryParseMidiNote(Zone.RootPitch, out var Root) || !Pitch.TryParseMidiNote(Zone.LowPitch, out var Low) || !Pitch.TryParseMidiNote(Zone.HighPitch, out var High) || Low > Root || Root > High)
            {
                AddError(Diagnostics, "MUSIC_SAMPLER_PITCH_RANGE", ZonePointer, "LowPitch, RootPitch, and HighPitch must be valid and ordered low <= root <= high.");
            }

            if (Zone.MinimumVelocity is < 1 or > 127 || Zone.MaximumVelocity is < 1 or > 127 || Zone.MinimumVelocity > Zone.MaximumVelocity)
            {
                AddError(Diagnostics, "MUSIC_SAMPLER_VELOCITY_RANGE", ZonePointer, "Sampler velocity range must satisfy 1 <= MinimumVelocity <= MaximumVelocity <= 127.");
            }

            ValidateArticulation(Zone.Articulation, $"{ZonePointer}/Articulation", Diagnostics);
            if (Zone.RoundRobinIndex is < 0 or > 1_023 || Zone.RoundRobinGroup is null && Zone.RoundRobinIndex != 0 || Zone.RoundRobinGroup is not null && string.IsNullOrWhiteSpace(Zone.RoundRobinGroup))
            {
                AddError(Diagnostics, "MUSIC_SAMPLER_ROUND_ROBIN", ZonePointer, "RoundRobinIndex must be 0..1023 and requires a non-empty RoundRobinGroup.");
            }

            if (Zone.ChokeGroup is not null && string.IsNullOrWhiteSpace(Zone.ChokeGroup))
            {
                AddError(Diagnostics, "MUSIC_SAMPLER_CHOKE_GROUP", $"{ZonePointer}/ChokeGroup", "ChokeGroup must be null or non-empty.");
            }

            if (!double.IsFinite(Zone.GainDb) || Zone.GainDb is < -120 or > 24 || !double.IsFinite(Zone.TuneCents) || Zone.TuneCents is < -2_400 or > 2_400 || !double.IsFinite(Zone.Pan) || Zone.Pan is < -1 or > 1)
            {
                AddError(Diagnostics, "MUSIC_SAMPLER_ZONE_PARAMETER_RANGE", ZonePointer, "Zone gain, tuning, or pan is outside its supported range.");
            }

            if (Zone.SourceStartSample < 0 || Zone.SourceEndSample is int SourceEnd && SourceEnd <= Zone.SourceStartSample)
            {
                AddError(Diagnostics, "MUSIC_SAMPLER_SOURCE_RANGE", ZonePointer, "SourceStartSample must be non-negative and SourceEndSample must be greater when provided.");
            }

            if ((Zone.LoopStartSample is null) != (Zone.LoopEndSample is null) || Zone.LoopStartSample is int LoopStart && Zone.LoopEndSample is int LoopEnd && (LoopStart < Zone.SourceStartSample || LoopEnd <= LoopStart || Zone.SourceEndSample is int End && LoopEnd > End))
            {
                AddError(Diagnostics, "MUSIC_SAMPLER_LOOP_RANGE", ZonePointer, "LoopStartSample and LoopEndSample must be provided together and define a positive range inside the source range.");
            }

            if (Zone.OneShot && Zone.LoopStartSample is not null)
            {
                AddError(Diagnostics, "MUSIC_SAMPLER_LOOP_ONESHOT", ZonePointer, "OneShot sampler zones cannot loop.");
            }
        }

        ValidateSamplerCoverage(Project, Binding, Pointer, Diagnostics);
    }

    private static void ValidatePluginBinding(
        ProjectDocument Project,
        RenderBinding Binding,
        string Pointer,
        IReadOnlyDictionary<string, ProjectAsset> Assets,
        List<Diagnostic> Diagnostics)
    {
        if (Project.SchemaVersion is not ("0.5.0" or "0.6.0"))
        {
            AddError(Diagnostics, "MUSIC_SCHEMA_VERSION", $"{Pointer}/Backend", "Plugin bindings require schema version 0.5.0 or newer.");
        }
        var Plugin = Binding.Plugin;
        if (Plugin is null)
        {
            AddError(Diagnostics, "MUSIC_PLUGIN_BINDING_MISSING", $"{Pointer}/Plugin", "Backend Plugin requires a Plugin object.");
            return;
        }
        if (!string.IsNullOrWhiteSpace(Binding.AssetRef) || Binding.Sampler is not null || !string.IsNullOrWhiteSpace(Binding.Preset) || Binding.Parameters is { Count: > 0 } || Binding.Bank != 0 || Binding.Program != 0)
        {
            AddError(Diagnostics, "MUSIC_PLUGIN_BINDING_CONFLICT", Pointer, "Plugin bindings cannot use AssetRef, Sampler, Preset, top-level Parameters, Bank, or Program.");
        }
        ValidatePluginObject(Plugin, $"{Pointer}/Plugin", Assets, Diagnostics);
    }

    private static void ValidatePluginObject(PluginRenderBinding? Plugin, string Pointer, IReadOnlyDictionary<string, ProjectAsset> Assets, List<Diagnostic> Diagnostics)
    {
        if (Plugin is null)
        {
            AddError(Diagnostics, "MUSIC_PLUGIN_BINDING_MISSING", Pointer, "A Plugin object is required.");
            return;
        }
        if (Plugin.Format is not ("Clap" or "Vst3"))
        {
            AddError(Diagnostics, "MUSIC_PLUGIN_FORMAT", $"{Pointer}/Format", "Plugin Format must be Clap or Vst3 with exact casing.");
        }
        if (string.IsNullOrWhiteSpace(Plugin.PluginId) || Plugin.PluginId.Length > 512)
        {
            AddError(Diagnostics, "MUSIC_PLUGIN_ID", $"{Pointer}/PluginId", "PluginId must contain 1..512 characters.");
        }
        if (Plugin.Format == "Vst3" && (!IsHex(Plugin.ClassId, 32) || !string.Equals(Plugin.ClassId, Plugin.PluginId, StringComparison.OrdinalIgnoreCase)))
        {
            AddError(Diagnostics, "MUSIC_PLUGIN_CLASS_ID", $"{Pointer}/ClassId", "VST3 ClassId must be 32 hexadecimal characters and match PluginId.");
        }
        if (!IsHex(Plugin.PackageSha256, 64) || !IsHex(Plugin.BinarySha256, 64) || !IsHex(Plugin.DescriptorSha256, 64))
        {
            AddError(Diagnostics, "MUSIC_PLUGIN_HASH", Pointer, "PackageSha256, BinarySha256, and DescriptorSha256 must be 64 hexadecimal characters.");
        }
        if (Plugin.PackageManifestFormat != "MusicMcpPluginPackageManifestV1" || Plugin.DescriptorFormat != "MusicMcpPluginDescriptorV1")
        {
            AddError(Diagnostics, "MUSIC_PLUGIN_CANONICAL_FORMAT", Pointer, "Plugin canonical format identifiers are unsupported.");
        }
        if (Plugin.Parameters.Count > 256)
        {
            AddError(Diagnostics, "MUSIC_PLUGIN_PARAMETER_COUNT", $"{Pointer}/Parameters", "Plugin bindings support at most 256 static parameters.");
        }
        foreach (var Parameter in Plugin.Parameters)
        {
            if (!uint.TryParse(Parameter.Key, out _) || !double.IsFinite(Parameter.Value) || Plugin.Format == "Vst3" && Parameter.Value is < 0 or > 1)
            {
                AddError(Diagnostics, "MUSIC_PLUGIN_PARAMETER", $"{Pointer}/Parameters/{Parameter.Key}",
                    Plugin.Format == "Vst3" ? "VST3 parameters require uint IDs and normalized finite values in 0..1." : "CLAP parameters require uint IDs and finite plain values.");
            }
        }
        if (Plugin.StateAssetRef is not null)
        {
            if (!Assets.TryGetValue(Plugin.StateAssetRef, out var Asset))
            {
                AddError(Diagnostics, "MUSIC_REFERENCE_MISSING", $"{Pointer}/StateAssetRef", $"Plugin state asset '{Plugin.StateAssetRef}' is missing.");
            }
            else if (Asset.Kind != "PluginState")
            {
                AddError(Diagnostics, "MUSIC_PLUGIN_STATE_KIND", $"{Pointer}/StateAssetRef", "Plugin state assets must use Kind PluginState.");
            }
            else if (Plugin.Format == "Vst3" && !Path.GetExtension(Asset.Path).Equals(".vstpreset", StringComparison.OrdinalIgnoreCase))
            {
                AddError(Diagnostics, "MUSIC_PLUGIN_STATE_FORMAT", $"{Pointer}/StateAssetRef", "VST3 state assets must use the .vstpreset extension.");
            }
        }
    }

    private static bool IsHex(string? Value, int Length) => Value is not null && Value.Length == Length && Value.All(Uri.IsHexDigit);

    private static void ValidateSamplerCoverage(ProjectDocument Project, RenderBinding Binding, string Pointer, List<Diagnostic> Diagnostics)
    {
        var Patterns = Project.Patterns.ToDictionary(Item => Item.Id, StringComparer.Ordinal);
        foreach (var Track in Project.Tracks.Where(Item => Item.InstrumentRef == Binding.PaletteRef))
        {
            foreach (var Clip in Track.Clips)
            {
                if (!Patterns.TryGetValue(Clip.PatternRef, out var Pattern))
                {
                    continue;
                }

                foreach (var Note in Pattern.NoteEvents)
                {
                    if (!Pitch.TryParseMidiNote(Note.Pitch, out var MidiNote))
                    {
                        continue;
                    }

                    MidiNote += Clip.Transpose;
                    var Articulation = Note.Articulation ?? "Default";
                    if (!Binding.Sampler!.Zones.Any(Zone => SamplerZoneMatches(Zone, MidiNote, Note.Velocity, Articulation)))
                    {
                        AddError(Diagnostics, "MUSIC_SAMPLER_ZONE_MISSING", $"{Pointer}/Sampler/Zones", $"Track '{Track.Id}' event '{Note.Id}' has no sampler zone for MIDI note {MidiNote}, velocity {Note.Velocity}, articulation '{Articulation}'.");
                    }
                }

                foreach (var Hit in Pattern.DrumHits)
                {
                    if (!Binding.DrumMap.TryGetValue(Hit.Sound, out var MidiNote))
                    {
                        AddError(Diagnostics, "MUSIC_DRUM_MAP_MISSING", $"{Pointer}/DrumMap", $"Drum sound '{Hit.Sound}' has no MIDI mapping for track '{Track.Id}'.");
                    }
                    else if (!Binding.Sampler!.Zones.Any(Zone => SamplerZoneMatches(Zone, MidiNote, Hit.Velocity, Hit.Articulation ?? "Default")))
                    {
                        AddError(Diagnostics, "MUSIC_SAMPLER_ZONE_MISSING", $"{Pointer}/Sampler/Zones", $"Track '{Track.Id}' drum hit '{Hit.Id}' has no sampler zone for MIDI note {MidiNote}, velocity {Hit.Velocity}, articulation '{Hit.Articulation ?? "Default"}'.");
                    }
                }
            }
        }
    }

    private static bool SamplerZoneMatches(SamplerZone Zone, int MidiNote, int Velocity, string Articulation)
    {
        return Pitch.TryParseMidiNote(Zone.LowPitch, out var Low) && Pitch.TryParseMidiNote(Zone.HighPitch, out var High) &&
            MidiNote >= Low && MidiNote <= High && Velocity >= Zone.MinimumVelocity && Velocity <= Zone.MaximumVelocity &&
            string.Equals(Articulation, Zone.Articulation, StringComparison.Ordinal);
    }

    private static bool BindingUsesExpressiveDrums(ProjectDocument Project, RenderBinding Binding)
    {
        var Patterns = Project.Patterns.ToDictionary(Item => Item.Id, StringComparer.Ordinal);
        return Project.Tracks
            .Where(Item => string.Equals(Item.InstrumentRef, Binding.PaletteRef, StringComparison.Ordinal))
            .SelectMany(Item => Item.Clips)
            .Where(Item => Patterns.ContainsKey(Item.PatternRef))
            .SelectMany(Item => Patterns[Item.PatternRef].DrumHits)
            .Any(HasExpression);
    }

    private static bool HasExpression(DrumHit Hit) =>
        Hit.GainDb != 0 || Hit.Pan != 0 || Hit.TuneCents != 0 || Hit.SampleStartOffsetSamples != 0 || Hit.DecayMs is not null;

    private static void ValidateArticulation(string Articulation, string Pointer, List<Diagnostic> Diagnostics)
    {
        if (string.IsNullOrWhiteSpace(Articulation) || Articulation.Length > 128)
        {
            AddError(Diagnostics, "MUSIC_ARTICULATION_INVALID", Pointer, "Articulation must be a non-empty logical name of at most 128 characters.");
        }
    }

    private static int ComparePositions(MusicalPosition Left, MusicalPosition Right)
    {
        var Bar = Left.Bar.CompareTo(Right.Bar);
        if (Bar != 0)
        {
            return Bar;
        }

        var Beat = Left.Beat.CompareTo(Right.Beat);
        return Beat != 0 ? Beat : Left.Tick.CompareTo(Right.Tick);
    }

    private static void AddError(List<Diagnostic> Diagnostics, string Code, string Pointer, string Message, string? SuggestedFix = null) =>
        Diagnostics.Add(new Diagnostic(Code, DiagnosticSeverity.Error, Pointer, Message, SuggestedFix));

    private static readonly HashSet<string> SupportedEffects = new(StringComparer.Ordinal)
    {
        "Builtin.Gain",
        "Builtin.Eq3",
        "Builtin.LowPass",
        "Builtin.HighPass",
        "Builtin.Compressor",
        "Builtin.Delay",
        "Builtin.RoomReverb",
        "Builtin.PeakLimiter",
        "Plugin",
    };
}
