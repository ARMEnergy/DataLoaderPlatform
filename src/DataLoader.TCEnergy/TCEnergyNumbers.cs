using System.Globalization;

namespace DataLoader.TCEnergy;

/// <summary>A payload that does not match its contract (shape, type, range, width): fails the unit, nothing applied.</summary>
internal sealed class TCEnergyFormatException : Exception
{
    public TCEnergyFormatException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// Numbers are parsed from the vendor's TEXT as <see cref="decimal"/>, invariantly, never through
/// <see cref="double"/> (design §7.3), then rounded HALF AWAY FROM ZERO to the column's scale: the
/// GDSR JSON is a <c>double</c> rendering with noise such as <c>473.1000000000058</c>, and the digits
/// past the column's scale are noise, not precision (the NUCORE PSC precedent). Integer-digit overflow
/// fails the unit and names the column, rather than letting SQL truncate or reject it later.
/// </summary>
internal static class TCEnergyNumbers
{
    private const NumberStyles Styles =
        NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;

    /// <summary>
    /// Parses <paramref name="text"/> (no surrounding whitespace, invariant, optional exponent) and rounds
    /// it to <paramref name="scale"/>; throws <see cref="TCEnergyFormatException"/> naming
    /// <paramref name="column"/> when it is not a number or does not fit <c>DECIMAL(precision, scale)</c>.
    /// </summary>
    public static decimal Parse(string? text, int precision, int scale, string column)
    {
        if (!TryParse(text, out var value))
            throw new TCEnergyFormatException($"{column}: '{TCEnergyHttp.Quote(text)}' is not a number");
        return Fit(value, precision, scale, column);
    }

    /// <summary>True when <paramref name="text"/> is a plain invariant number (sign, digits, point, exponent).</summary>
    public static bool TryParse(string? text, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrEmpty(text) || char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1])) return false;
        try
        {
            return decimal.TryParse(text, Styles, CultureInfo.InvariantCulture, out value);
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    /// <summary>Rounds half away from zero to <paramref name="scale"/> and checks the integer digits fit.</summary>
    public static decimal Fit(decimal value, int precision, int scale, string column)
    {
        var rounded = Math.Round(value, scale, MidpointRounding.AwayFromZero);
        var limit = Pow10(precision - scale);
        if (Math.Abs(rounded) >= limit)
            throw new TCEnergyFormatException(
                $"{column}: {rounded.ToString(CultureInfo.InvariantCulture)} does not fit DECIMAL({precision},{scale}) " +
                $"(at most {precision - scale} integer digit(s))");
        return rounded;
    }

    private static decimal Pow10(int n)
    {
        var r = 1m;
        for (var i = 0; i < n; i++) r *= 10m;
        return r;
    }
}
