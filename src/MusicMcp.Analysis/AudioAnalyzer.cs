using System.Numerics;
using MusicMcp.Audio;
using MusicMcp.Compiler;

namespace MusicMcp.Analysis;

public sealed record SilenceSpan(double StartSeconds, double EndSeconds);

public sealed record LoudnessMetrics(double IntegratedLufs, double LoudnessRangeLu, double TruePeakDbfs, double ThresholdLufs, string Algorithm);

public sealed record SectionAnalysis(string Id, string Name, double StartSeconds, double EndSeconds, SignalMetrics Metrics);

public sealed record SignalMetrics(
    double Peak,
    double PeakDbfs,
    double Rms,
    double RmsDbfs,
    double CrestFactorDb,
    double DcOffsetLeft,
    double DcOffsetRight,
    long ClippedSamples,
    double StereoBalanceDb,
    double Correlation,
    double WidthRatio,
    double SpectralCentroidHz,
    double SpectralRolloffHz,
    double OnsetDensityPerSecond,
    IReadOnlyDictionary<string, double> BandEnergyDb);

public sealed record AudioAnalysis(
    double DurationSeconds,
    int SampleRate,
    int Channels,
    SignalMetrics Metrics,
    IReadOnlyList<SilenceSpan> Silence,
    IReadOnlyList<SectionAnalysis> Sections,
    LoudnessMetrics? Loudness,
    IReadOnlyList<string> Limitations);

public sealed class AudioAnalyzer
{
    public AudioAnalysis AnalyzeFile(string Path, IReadOnlyList<CompiledSection>? Sections = null, double SilenceThresholdDb = -60, double MinimumSilenceSeconds = 0.25)
    {
        using var Source = new WavBlockSource(Path);
        Sections ??= [];
        var SectionResults = Sections
            .Where(Item => Item.EndSample > 0 && Item.StartSample < Source.Length)
            .Select(Item =>
            {
                var Start = Math.Clamp(Item.StartSample, 0, Source.Length);
                var End = Math.Clamp(Item.EndSample, Start, Source.Length);
                return new SectionAnalysis(Item.Id, Item.Name, Start / (double)Source.SampleRate, End / (double)Source.SampleRate, GetMetrics(Source, Start, End));
            })
            .ToArray();
        return new AudioAnalysis(
            Source.Length / (double)Source.SampleRate,
            Source.SampleRate,
            2,
            GetMetrics(Source, 0, Source.Length),
            GetSilence(Source, SilenceThresholdDb, MinimumSilenceSeconds),
            SectionResults,
            null,
            GetLimitations());
    }

    public AudioAnalysis Analyze(FloatStereoBuffer Buffer, IReadOnlyList<CompiledSection>? Sections = null, double SilenceThresholdDb = -60, double MinimumSilenceSeconds = 0.25)
    {
        Buffer.Validate();
        Sections ??= [];
        var Metrics = GetMetrics(Buffer);
        var SectionResults = Sections
            .Where(Item => Item.EndSample > 0 && Item.StartSample < Buffer.Length)
            .Select(Item =>
            {
                var Start = (int)Math.Clamp(Item.StartSample, 0, Buffer.Length);
                var End = (int)Math.Clamp(Item.EndSample, Start, Buffer.Length);
                var Slice = SliceBuffer(Buffer, Start, End);
                return new SectionAnalysis(Item.Id, Item.Name, Start / (double)Buffer.SampleRate, End / (double)Buffer.SampleRate, GetMetrics(Slice));
            })
            .ToArray();
        return new AudioAnalysis(
            Buffer.Length / (double)Buffer.SampleRate,
            Buffer.SampleRate,
            2,
            Metrics,
            GetSilence(Buffer, SilenceThresholdDb, MinimumSilenceSeconds),
            SectionResults,
            null,
            GetLimitations());
    }

    private static SignalMetrics GetMetrics(IAudioBlockSource Source, long Start, long End)
    {
        var Length = Math.Max(0, End - Start);
        if (Length == 0)
        {
            return GetEmptyMetrics();
        }

        const int BlockSize = 16_384;
        var LeftBuffer = new float[BlockSize];
        var RightBuffer = new float[BlockSize];
        double SumSquares = 0;
        double LeftSquares = 0;
        double RightSquares = 0;
        double LeftSum = 0;
        double RightSum = 0;
        double Cross = 0;
        double MidSquares = 0;
        double SideSquares = 0;
        double Peak = 0;
        long Clipped = 0;
        for (long Offset = 0; Offset < Length; Offset += BlockSize)
        {
            var Count = checked((int)Math.Min(BlockSize, Length - Offset));
            _ = Source.ReadBlock(Start + Offset, LeftBuffer.AsSpan(0, Count), RightBuffer.AsSpan(0, Count));
            for (var Index = 0; Index < Count; Index++)
            {
                var Left = LeftBuffer[Index];
                var Right = RightBuffer[Index];
                Peak = Math.Max(Peak, Math.Max(Math.Abs(Left), Math.Abs(Right)));
                if (Math.Abs(Left) >= 1 || Math.Abs(Right) >= 1)
                {
                    Clipped++;
                }

                LeftSum += Left;
                RightSum += Right;
                LeftSquares += Left * Left;
                RightSquares += Right * Right;
                SumSquares += (Left * Left) + (Right * Right);
                Cross += Left * Right;
                var Mid = (Left + Right) * 0.5;
                var Side = (Left - Right) * 0.5;
                MidSquares += Mid * Mid;
                SideSquares += Side * Side;
            }
        }

        var Rms = Math.Sqrt(SumSquares / (Length * 2d));
        var LeftRms = Math.Sqrt(LeftSquares / Length);
        var RightRms = Math.Sqrt(RightSquares / Length);
        var Correlation = Cross / Math.Sqrt(Math.Max(1e-24, LeftSquares * RightSquares));
        var Width = Math.Sqrt(SideSquares / Math.Max(1e-24, MidSquares));
        var Spectrum = GetSpectrumMetrics(Source, Start, End);
        return new SignalMetrics(
            Peak,
            ToDb(Peak),
            Rms,
            ToDb(Rms),
            ToDb(Peak / Math.Max(Rms, 1e-12)),
            LeftSum / Length,
            RightSum / Length,
            Clipped,
            ToDb(RightRms / Math.Max(LeftRms, 1e-12)),
            Math.Clamp(Correlation, -1, 1),
            Width,
            Spectrum.Centroid,
            Spectrum.Rolloff,
            Spectrum.Onsets / Math.Max(Length / (double)Source.SampleRate, 1e-12),
            Spectrum.Bands);
    }

    private static (double Centroid, double Rolloff, int Onsets, IReadOnlyDictionary<string, double> Bands) GetSpectrumMetrics(IAudioBlockSource Source, long Start, long End)
    {
        const int FftSize = 2048;
        const int HopSize = 1024;
        var Length = End - Start;
        if (Length < FftSize)
        {
            return (0, 0, 0, new Dictionary<string, double>());
        }

        var Spectrum = new double[(FftSize / 2) + 1];
        var FluxSummary = AccumulateSpectrum(true, Spectrum);
        if (FluxSummary.TotalPower <= 1e-24)
        {
            return (0, 0, 0, GetEmptyBands());
        }

        var MeanFlux = FluxSummary.Frames == 0 ? 0 : FluxSummary.Flux / FluxSummary.Frames;
        var Onsets = CountOnsets(MeanFlux);
        double Weighted = 0;
        for (var Bin = 0; Bin < Spectrum.Length; Bin++)
        {
            Weighted += GetFrequency(Bin, Source.SampleRate, FftSize) * Spectrum[Bin];
        }

        var RolloffTarget = FluxSummary.TotalPower * 0.85;
        double Cumulative = 0;
        var Rolloff = 0d;
        for (var Bin = 0; Bin < Spectrum.Length; Bin++)
        {
            Cumulative += Spectrum[Bin];
            if (Cumulative >= RolloffTarget)
            {
                Rolloff = GetFrequency(Bin, Source.SampleRate, FftSize);
                break;
            }
        }

        var BandPower = GetBandPower();
        for (var Bin = 0; Bin < Spectrum.Length; Bin++)
        {
            BandPower[GetBandName(GetFrequency(Bin, Source.SampleRate, FftSize))] += Spectrum[Bin];
        }

        var Bands = BandPower.ToDictionary(Item => Item.Key, Item => ToDb(Math.Sqrt(Item.Value / Math.Max(1, FluxSummary.Frames))), StringComparer.Ordinal);
        return (Weighted / FluxSummary.TotalPower, Rolloff, Onsets, Bands);

        (double Flux, double TotalPower, int Frames) AccumulateSpectrum(bool SaveSpectrum, double[] Destination)
        {
            var PreviousMagnitude = new double[Destination.Length];
            var Left = new float[FftSize];
            var Right = new float[FftSize];
            double TotalFlux = 0;
            var Frames = 0;
            for (long Offset = 0; Offset + FftSize <= Length; Offset += HopSize)
            {
                _ = Source.ReadBlock(Start + Offset, Left, Right);
                var Frame = CreateWindowedFrame(Left, Right);
                Transform(Frame);
                double FrameFlux = 0;
                for (var Bin = 0; Bin < Destination.Length; Bin++)
                {
                    var Magnitude = Frame[Bin].Magnitude * 4d / FftSize;
                    if (SaveSpectrum)
                    {
                        Destination[Bin] += Magnitude * Magnitude;
                    }

                    FrameFlux += Math.Max(0, Magnitude - PreviousMagnitude[Bin]);
                    PreviousMagnitude[Bin] = Magnitude;
                }

                TotalFlux += FrameFlux;
                Frames++;
            }

            return (TotalFlux, Destination.Sum(), Frames);
        }

        int CountOnsets(double Threshold)
        {
            var PreviousMagnitude = new double[Spectrum.Length];
            var Left = new float[FftSize];
            var Right = new float[FftSize];
            var Count = 0;
            for (long Offset = 0; Offset + FftSize <= Length; Offset += HopSize)
            {
                _ = Source.ReadBlock(Start + Offset, Left, Right);
                var Frame = CreateWindowedFrame(Left, Right);
                Transform(Frame);
                double Flux = 0;
                for (var Bin = 0; Bin < Spectrum.Length; Bin++)
                {
                    var Magnitude = Frame[Bin].Magnitude * 4d / FftSize;
                    Flux += Math.Max(0, Magnitude - PreviousMagnitude[Bin]);
                    PreviousMagnitude[Bin] = Magnitude;
                }

                if (Flux > Threshold * 1.5 && Flux > 1e-6)
                {
                    Count++;
                }
            }

            return Count;
        }
    }

    private static IReadOnlyList<SilenceSpan> GetSilence(IAudioBlockSource Source, double ThresholdDb, double MinimumSeconds)
    {
        const int BlockSize = 16_384;
        var Threshold = Math.Pow(10, ThresholdDb / 20d);
        var MinimumSamples = checked((long)Math.Round(MinimumSeconds * Source.SampleRate, MidpointRounding.ToEven));
        var Result = new List<SilenceSpan>();
        var Left = new float[BlockSize];
        var Right = new float[BlockSize];
        long? SilenceStart = null;
        for (long BlockStart = 0; BlockStart < Source.Length; BlockStart += BlockSize)
        {
            var Count = checked((int)Math.Min(BlockSize, Source.Length - BlockStart));
            _ = Source.ReadBlock(BlockStart, Left.AsSpan(0, Count), Right.AsSpan(0, Count));
            for (var Index = 0; Index < Count; Index++)
            {
                var Position = BlockStart + Index;
                var Silent = Math.Max(Math.Abs(Left[Index]), Math.Abs(Right[Index])) < Threshold;
                if (Silent && SilenceStart is null)
                {
                    SilenceStart = Position;
                }
                else if (!Silent && SilenceStart is long StartIndex)
                {
                    if (Position - StartIndex >= MinimumSamples)
                    {
                        Result.Add(new SilenceSpan(StartIndex / (double)Source.SampleRate, Position / (double)Source.SampleRate));
                    }

                    SilenceStart = null;
                }
            }
        }

        if (SilenceStart is long FinalStart && Source.Length - FinalStart >= MinimumSamples)
        {
            Result.Add(new SilenceSpan(FinalStart / (double)Source.SampleRate, Source.Length / (double)Source.SampleRate));
        }

        return Result;
    }

    private static Complex[] CreateWindowedFrame(float[] Left, float[] Right)
    {
        var Frame = new Complex[Left.Length];
        for (var Index = 0; Index < Frame.Length; Index++)
        {
            var Mono = (Left[Index] + Right[Index]) * 0.5;
            var Window = 0.5 - (0.5 * Math.Cos(2 * Math.PI * Index / (Frame.Length - 1)));
            Frame[Index] = new Complex(Mono * Window, 0);
        }

        return Frame;
    }

    private static Dictionary<string, double> GetBandPower() => new(StringComparer.Ordinal)
    {
        ["Sub"] = 0,
        ["Bass"] = 0,
        ["LowMid"] = 0,
        ["Mid"] = 0,
        ["HighMid"] = 0,
        ["Air"] = 0,
    };

    private static string GetBandName(double Frequency) => Frequency switch
    {
        < 60 => "Sub",
        < 250 => "Bass",
        < 500 => "LowMid",
        < 2_000 => "Mid",
        < 6_000 => "HighMid",
        _ => "Air",
    };

    private static SignalMetrics GetEmptyMetrics() => new(0, -120, 0, -120, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, new Dictionary<string, double>());

    private static IReadOnlyList<string> GetLimitations() =>
    [
        "Signal metrics describe measurable audio characteristics, not musical quality.",
        "Tempo and key are read reliably from project data; perceptual re-detection is deferred.",
        "Integrated LUFS/LRA/true peak are populated only when the optional FFmpeg analysis pass is requested."
    ];

    private static SignalMetrics GetMetrics(FloatStereoBuffer Buffer)
    {
        if (Buffer.Length == 0)
        {
            return new SignalMetrics(0, -120, 0, -120, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, new Dictionary<string, double>());
        }

        double SumSquares = 0;
        double LeftSquares = 0;
        double RightSquares = 0;
        double LeftSum = 0;
        double RightSum = 0;
        double Cross = 0;
        double MidSquares = 0;
        double SideSquares = 0;
        double Peak = 0;
        long Clipped = 0;
        for (var Index = 0; Index < Buffer.Length; Index++)
        {
            var Left = Buffer.Left[Index];
            var Right = Buffer.Right[Index];
            Peak = Math.Max(Peak, Math.Max(Math.Abs(Left), Math.Abs(Right)));
            if (Math.Abs(Left) >= 1 || Math.Abs(Right) >= 1)
            {
                Clipped++;
            }

            LeftSum += Left;
            RightSum += Right;
            LeftSquares += Left * Left;
            RightSquares += Right * Right;
            SumSquares += (Left * Left) + (Right * Right);
            Cross += Left * Right;
            var Mid = (Left + Right) * 0.5;
            var Side = (Left - Right) * 0.5;
            MidSquares += Mid * Mid;
            SideSquares += Side * Side;
        }

        var Rms = Math.Sqrt(SumSquares / (Buffer.Length * 2d));
        var LeftRms = Math.Sqrt(LeftSquares / Buffer.Length);
        var RightRms = Math.Sqrt(RightSquares / Buffer.Length);
        var Correlation = Cross / Math.Sqrt(Math.Max(1e-24, LeftSquares * RightSquares));
        var Width = Math.Sqrt(SideSquares / Math.Max(1e-24, MidSquares));
        var Spectrum = GetSpectrumMetrics(Buffer);
        return new SignalMetrics(
            Peak,
            ToDb(Peak),
            Rms,
            ToDb(Rms),
            ToDb(Peak / Math.Max(Rms, 1e-12)),
            LeftSum / Buffer.Length,
            RightSum / Buffer.Length,
            Clipped,
            ToDb(RightRms / Math.Max(LeftRms, 1e-12)),
            Math.Clamp(Correlation, -1, 1),
            Width,
            Spectrum.Centroid,
            Spectrum.Rolloff,
            Spectrum.Onsets / Math.Max(Buffer.Length / (double)Buffer.SampleRate, 1e-12),
            Spectrum.Bands);
    }

    private static (double Centroid, double Rolloff, int Onsets, IReadOnlyDictionary<string, double> Bands) GetSpectrumMetrics(FloatStereoBuffer Buffer)
    {
        const int FftSize = 2048;
        const int HopSize = 1024;
        if (Buffer.Length < FftSize)
        {
            return (0, 0, 0, new Dictionary<string, double>());
        }

        var Spectrum = new double[(FftSize / 2) + 1];
        var PreviousMagnitude = new double[Spectrum.Length];
        var Flux = new List<double>();
        var Frames = 0;
        for (var Start = 0; Start + FftSize <= Buffer.Length; Start += HopSize)
        {
            var Frame = new Complex[FftSize];
            for (var Index = 0; Index < FftSize; Index++)
            {
                var Mono = (Buffer.Left[Start + Index] + Buffer.Right[Start + Index]) * 0.5;
                var Window = 0.5 - (0.5 * Math.Cos(2 * Math.PI * Index / (FftSize - 1)));
                Frame[Index] = new Complex(Mono * Window, 0);
            }

            Transform(Frame);
            double FrameFlux = 0;
            for (var Bin = 0; Bin < Spectrum.Length; Bin++)
            {
                var Magnitude = Frame[Bin].Magnitude * 4d / FftSize;
                Spectrum[Bin] += Magnitude * Magnitude;
                FrameFlux += Math.Max(0, Magnitude - PreviousMagnitude[Bin]);
                PreviousMagnitude[Bin] = Magnitude;
            }

            Flux.Add(FrameFlux);
            Frames++;
        }

        var TotalPower = Spectrum.Sum();
        if (TotalPower <= 1e-24)
        {
            return (0, 0, 0, GetEmptyBands());
        }

        double Weighted = 0;
        for (var Bin = 0; Bin < Spectrum.Length; Bin++)
        {
            Weighted += GetFrequency(Bin, Buffer.SampleRate, FftSize) * Spectrum[Bin];
        }

        var RolloffTarget = TotalPower * 0.85;
        double Cumulative = 0;
        var Rolloff = 0d;
        for (var Bin = 0; Bin < Spectrum.Length; Bin++)
        {
            Cumulative += Spectrum[Bin];
            if (Cumulative >= RolloffTarget)
            {
                Rolloff = GetFrequency(Bin, Buffer.SampleRate, FftSize);
                break;
            }
        }

        var BandPower = new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["Sub"] = 0,
            ["Bass"] = 0,
            ["LowMid"] = 0,
            ["Mid"] = 0,
            ["HighMid"] = 0,
            ["Air"] = 0,
        };
        for (var Bin = 0; Bin < Spectrum.Length; Bin++)
        {
            var Frequency = GetFrequency(Bin, Buffer.SampleRate, FftSize);
            var Name = Frequency switch
            {
                < 60 => "Sub",
                < 250 => "Bass",
                < 500 => "LowMid",
                < 2_000 => "Mid",
                < 6_000 => "HighMid",
                _ => "Air",
            };
            BandPower[Name] += Spectrum[Bin];
        }

        var Bands = BandPower.ToDictionary(Item => Item.Key, Item => ToDb(Math.Sqrt(Item.Value / Math.Max(1, Frames))), StringComparer.Ordinal);
        var MeanFlux = Flux.Count == 0 ? 0 : Flux.Average();
        var Onsets = Flux.Count(Item => Item > MeanFlux * 1.5 && Item > 1e-6);
        return (Weighted / TotalPower, Rolloff, Onsets, Bands);
    }

    private static IReadOnlyList<SilenceSpan> GetSilence(FloatStereoBuffer Buffer, double ThresholdDb, double MinimumSeconds)
    {
        var Threshold = Math.Pow(10, ThresholdDb / 20d);
        var MinimumSamples = checked((int)Math.Round(MinimumSeconds * Buffer.SampleRate, MidpointRounding.ToEven));
        var Result = new List<SilenceSpan>();
        int? Start = null;
        for (var Index = 0; Index <= Buffer.Length; Index++)
        {
            var Silent = Index < Buffer.Length && Math.Max(Math.Abs(Buffer.Left[Index]), Math.Abs(Buffer.Right[Index])) < Threshold;
            if (Silent && Start is null)
            {
                Start = Index;
            }
            else if (!Silent && Start is int StartIndex)
            {
                if (Index - StartIndex >= MinimumSamples)
                {
                    Result.Add(new SilenceSpan(StartIndex / (double)Buffer.SampleRate, Index / (double)Buffer.SampleRate));
                }

                Start = null;
            }
        }

        return Result;
    }

    private static FloatStereoBuffer SliceBuffer(FloatStereoBuffer Buffer, int Start, int End)
    {
        var Length = End - Start;
        var Left = new float[Length];
        var Right = new float[Length];
        Array.Copy(Buffer.Left, Start, Left, 0, Length);
        Array.Copy(Buffer.Right, Start, Right, 0, Length);
        return new FloatStereoBuffer(Buffer.SampleRate, Left, Right);
    }

    private static void Transform(Complex[] Buffer)
    {
        var Length = Buffer.Length;
        for (var Index = 1; Index < Length; Index++)
        {
            var Bit = Length >> 1;
            var Reversed = 0;
            for (var Value = Index; Bit > 0; Bit >>= 1, Value >>= 1)
            {
                Reversed = (Reversed << 1) | (Value & 1);
            }

            if (Index < Reversed)
            {
                (Buffer[Index], Buffer[Reversed]) = (Buffer[Reversed], Buffer[Index]);
            }
        }

        for (var Size = 2; Size <= Length; Size <<= 1)
        {
            var Angle = -2 * Math.PI / Size;
            var Step = new Complex(Math.Cos(Angle), Math.Sin(Angle));
            for (var Start = 0; Start < Length; Start += Size)
            {
                var Factor = Complex.One;
                for (var Offset = 0; Offset < Size / 2; Offset++)
                {
                    var Even = Buffer[Start + Offset];
                    var Odd = Buffer[Start + Offset + (Size / 2)] * Factor;
                    Buffer[Start + Offset] = Even + Odd;
                    Buffer[Start + Offset + (Size / 2)] = Even - Odd;
                    Factor *= Step;
                }
            }
        }
    }

    private static double GetFrequency(int Bin, int SampleRate, int FftSize) => Bin * SampleRate / (double)FftSize;

    private static double ToDb(double Value) => Value <= 1e-12 ? -120 : 20 * Math.Log10(Value);

    private static IReadOnlyDictionary<string, double> GetEmptyBands() => new Dictionary<string, double>(StringComparer.Ordinal)
    {
        ["Sub"] = -120,
        ["Bass"] = -120,
        ["LowMid"] = -120,
        ["Mid"] = -120,
        ["HighMid"] = -120,
        ["Air"] = -120,
    };
}
