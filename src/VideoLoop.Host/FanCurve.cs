using System.Globalization;

namespace VideoLoop.Host;

/// <summary>
/// Fan speed from the temperature, in steps like Argon's own argononed: 50 % from the on-temperature, 75 % from 5 °C
/// above it and 100 % from 10 °C above it. Going down, each step is only left once the temperature is 5 °C below
/// where it starts, so a Pi sitting right at a threshold does not switch the fan every few seconds.
/// </summary>
internal static class FanCurve
{
    /// <summary>Degrees above the on-temperature where the fan goes to 75 %.</summary>
    public const int MediumAboveC = 5;

    /// <summary>Degrees above the on-temperature where the fan goes to 100 %.</summary>
    public const int FullAboveC = 10;

    /// <summary>A step is left only this many degrees below where it starts.</summary>
    public const int HysteresisC = 5;

    /// <summary>Lowest running speed in percent: Argon's first step, quiet but still moving air.</summary>
    public const int LowPercent = 50;

    /// <summary>Middle speed in percent.</summary>
    public const int MediumPercent = 75;

    /// <summary>Full speed in percent.</summary>
    public const int FullPercent = 100;

    /// <summary>The speed in percent (0, 50, 75 or 100) for <paramref name="celsius"/>, given the speed now.</summary>
    public static int Speed(double celsius, int currentPercent, int onTemperatureC)
    {
        var rising = Step(celsius, onTemperatureC);
        if (rising >= currentPercent)
        {
            return rising;
        }

        // Cooling down: judge as if 5 °C warmer, but never go up again on the way down.
        return Math.Min(currentPercent, Step(celsius + HysteresisC, onTemperatureC));
    }

    /// <summary>The step for a temperature without hysteresis.</summary>
    private static int Step(double celsius, int onTemperatureC)
    {
        if (celsius >= onTemperatureC + FullAboveC)
        {
            return FullPercent;
        }

        if (celsius >= onTemperatureC + MediumAboveC)
        {
            return MediumPercent;
        }

        if (celsius >= onTemperatureC)
        {
            return LowPercent;
        }

        return 0;
    }

    /// <summary>
    /// The temperature in °C from a thermal zone's "temp" file, which holds millidegrees ("48312" = 48.312 °C), or
    /// null when the text is not a number.
    /// </summary>
    public static double? ParseThermalZone(string text)
    {
        if (!int.TryParse(text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var milli))
        {
            return null;
        }

        // Millidegrees to degrees.
        return milli / 1000.0;
    }
}
