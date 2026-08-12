using System.Globalization;

namespace MusicMcp.Domain;

public readonly record struct Rational : IComparable<Rational>
{
    public static readonly Rational Zero = new(0, 1);
    public static readonly Rational One = new(1, 1);

    public Rational(long Numerator, long Denominator)
    {
        if (Denominator == 0)
        {
            throw new DivideByZeroException("A musical duration denominator cannot be zero.");
        }

        if (Denominator < 0)
        {
            Numerator = checked(-Numerator);
            Denominator = checked(-Denominator);
        }

        var Divisor = GetGreatestCommonDivisor(Math.Abs(Numerator), Denominator);
        this.Numerator = Numerator / Divisor;
        this.Denominator = Denominator / Divisor;
    }

    public long Numerator { get; }

    public long Denominator { get; }

    public static Rational Parse(string Value)
    {
        if (!TryParse(Value, out var Result))
        {
            throw new FormatException($"'{Value}' is not a valid rational number.");
        }

        return Result;
    }

    public static bool TryParse(string? Value, out Rational Result)
    {
        Result = Zero;
        if (string.IsNullOrWhiteSpace(Value))
        {
            return false;
        }

        var Parts = Value.Split('/', StringSplitOptions.TrimEntries);
        if (Parts.Length is < 1 or > 2 ||
            !long.TryParse(Parts[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var Numerator))
        {
            return false;
        }

        var Denominator = 1L;
        if (Parts.Length == 2 &&
            (!long.TryParse(Parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out Denominator) || Denominator == 0))
        {
            return false;
        }

        try
        {
            Result = new Rational(Numerator, Denominator);
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    public decimal ToDecimal() => (decimal)Numerator / Denominator;

    public long RoundToInt64() => decimal.ToInt64(decimal.Round(ToDecimal(), 0, MidpointRounding.ToEven));

    public int CompareTo(Rational Other) => checked(Numerator * Other.Denominator).CompareTo(checked(Other.Numerator * Denominator));

    public override string ToString() => Denominator == 1
        ? Numerator.ToString(CultureInfo.InvariantCulture)
        : string.Create(CultureInfo.InvariantCulture, $"{Numerator}/{Denominator}");

    public static Rational operator +(Rational Left, Rational Right) =>
        new(checked(Left.Numerator * Right.Denominator + Right.Numerator * Left.Denominator), checked(Left.Denominator * Right.Denominator));

    public static Rational operator -(Rational Left, Rational Right) =>
        new(checked(Left.Numerator * Right.Denominator - Right.Numerator * Left.Denominator), checked(Left.Denominator * Right.Denominator));

    public static Rational operator *(Rational Value, long Multiplier) => new(checked(Value.Numerator * Multiplier), Value.Denominator);

    public static Rational operator /(Rational Value, long Divisor) => new(Value.Numerator, checked(Value.Denominator * Divisor));

    public static bool operator <(Rational Left, Rational Right) => Left.CompareTo(Right) < 0;

    public static bool operator >(Rational Left, Rational Right) => Left.CompareTo(Right) > 0;

    public static bool operator <=(Rational Left, Rational Right) => Left.CompareTo(Right) <= 0;

    public static bool operator >=(Rational Left, Rational Right) => Left.CompareTo(Right) >= 0;

    private static long GetGreatestCommonDivisor(long Left, long Right)
    {
        while (Right != 0)
        {
            (Left, Right) = (Right, Left % Right);
        }

        return Left == 0 ? 1 : Left;
    }
}
