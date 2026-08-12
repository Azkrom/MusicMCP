namespace MusicMcp.Audio;

public static class BandLimitedResampler
{
    public const int Radius = 8;

    public static (double Left, double Right) Interpolate(
        double SourcePosition,
        double SourceIncrement,
        Func<long, (float Left, float Right)> ReadFrame)
    {
        if (!double.IsFinite(SourcePosition) || !double.IsFinite(SourceIncrement) || SourceIncrement <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(SourceIncrement), "Resampler positions and increments must be finite and increments must be positive.");
        }

        var Center = (long)Math.Floor(SourcePosition);
        var Cutoff = Math.Min(1d, 1d / SourceIncrement);
        double Left = 0;
        double Right = 0;
        double WeightSum = 0;
        for (var Offset = -Radius + 1; Offset <= Radius; Offset++)
        {
            var Index = Center + Offset;
            var Distance = SourcePosition - Index;
            var WindowPosition = Distance / Radius;
            if (Math.Abs(WindowPosition) >= 1)
            {
                continue;
            }

            var Window = 0.5 * (1 + Math.Cos(Math.PI * WindowPosition));
            var Argument = Math.PI * Distance * Cutoff;
            var Sinc = Math.Abs(Argument) < 1e-12 ? 1 : Math.Sin(Argument) / Argument;
            var Weight = Cutoff * Sinc * Window;
            var Frame = ReadFrame(Index);
            Left += Frame.Left * Weight;
            Right += Frame.Right * Weight;
            WeightSum += Weight;
        }

        return Math.Abs(WeightSum) < 1e-12 ? (0, 0) : (Left / WeightSum, Right / WeightSum);
    }
}
