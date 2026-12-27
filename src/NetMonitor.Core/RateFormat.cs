using System.Globalization;

namespace NetMonitor.Core;

/// <summary>Speed limits in bits per second. Network units are decimal: 1 kbps = 1000 bps.</summary>
public static class RateFormat
{
    public const long Maximum = 1_000_000_000_000; // 1000 gbps
    public static readonly (string Name, long Factor)[] Units =
    [
        ("bps", 1), ("kbps", 1_000), ("mbps", 1_000_000), ("gbps", 1_000_000_000),
    ];

    public static bool TryParse(string text, long factor, out long bits)
    {
        bits = 0;
        text = text.Trim();
        const NumberStyles style = NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign;
        if (!decimal.TryParse(text, style, CultureInfo.CurrentCulture, out var value) &&
            !decimal.TryParse(text, style, CultureInfo.InvariantCulture, out value))
            return false;
        if (value <= 0 || value > (decimal)Maximum / factor)
            return false;
        var result = decimal.Round(value * factor, MidpointRounding.AwayFromZero);
        if (result < 1)
            return false;
        bits = (long)result;
        return true;
    }

    public static string Format(long bits)
    {
        for (var i = Units.Length - 1; i >= 0; i--)
        {
            if (bits >= Units[i].Factor)
                return (bits / (double)Units[i].Factor).ToString("0.##", CultureInfo.CurrentCulture) + " " + Units[i].Name;
        }
        return bits.ToString(CultureInfo.CurrentCulture) + " bps";
    }
}
