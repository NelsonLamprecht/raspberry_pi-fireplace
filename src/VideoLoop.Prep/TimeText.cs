using System.Globalization;
using System.Text.RegularExpressions;

namespace VideoLoop.Prep;

/// <summary>
/// Reads and writes times for <c>--length</c> and <c>--start</c>. Accepted forms:
///
///   1. Plain seconds, with or without decimals: "600", "90.5".
///   2. Units: hours "h", minutes "m" and seconds "s", each at most once and in that order, upper or lower case,
///      each with or without decimals: "10m", "1m30s", "1h", "1h5m", "2.5m", "45s".
///   3. Clock form: "mm:ss" or "hh:mm:ss", where the last part may have decimals: "10:00", "1:02:03", "9:59.5".
///
/// In the clock form the seconds must be below 60, and so must the minutes when hours are given ("1:75:00" is a
/// typo, not 2 h 15 min). Minutes without hours may be any number ("90:00" is 90 minutes), because that is how
/// many players show long clips. Negative times are never valid.
/// </summary>
internal static partial class TimeText
{
    /// <summary>Seconds in a minute (60), for the unit and clock forms.</summary>
    private const double SecondsPerMinute = 60;

    /// <summary>Seconds in an hour (60 x 60 = 3600), for the unit and clock forms.</summary>
    private const double SecondsPerHour = 3600;

    /// <summary>
    /// The unit form: optional hours, then optional minutes, then optional seconds, each a number such as "1" or
    /// "2.5" followed by its letter. At least one part must be present; that is checked after matching, because a
    /// regular expression made only of optional parts also matches the empty string.
    /// </summary>
    [GeneratedRegex(@"^(?:(?<h>\d+(?:\.\d+)?)h)?(?:(?<m>\d+(?:\.\d+)?)m)?(?:(?<s>\d+(?:\.\d+)?)s)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnitForm();

    /// <summary>
    /// The clock form: "mm:ss" or "hh:mm:ss". Hours and minutes are whole numbers; the seconds may have decimals.
    /// </summary>
    [GeneratedRegex(@"^(?:(?<h>\d+):)?(?<m>\d+):(?<s>\d+(?:\.\d+)?)$", RegexOptions.CultureInvariant)]
    private static partial Regex ClockForm();

    /// <summary>Reads a time and returns it in seconds (zero or more).</summary>
    /// <exception cref="ArgumentException">The text is not a time in one of the accepted forms.</exception>
    public static double Parse(string text)
    {
        string t = text.Trim();
        double seconds;

        // 1. Plain seconds. NumberStyles.AllowDecimalPoint (and nothing else) rejects signs, exponents ("1e3"),
        //    thousands separators and "Infinity", so only "600" or "90.5" style text gets through here.
        if (double.TryParse(t, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double plain))
        {
            seconds = plain;
        }
        else if (UnitForm().Match(t) is { Success: true } unit && t.Length > 0)
        {
            // 2. Units. An absent part counts as zero.
            seconds = Part(unit, "h") * SecondsPerHour + Part(unit, "m") * SecondsPerMinute + Part(unit, "s");
        }
        else if (ClockForm().Match(t) is { Success: true } clock)
        {
            // 3. Clock form. The range checks catch typos such as "10:75" (75 seconds) or "1:75:00" (75 minutes
            //    after a full hour), which most likely meant something else.
            bool hasHours = clock.Groups["h"].Success;
            double h = Part(clock, "h");
            double m = Part(clock, "m");
            double s = Part(clock, "s");
            if (s >= SecondsPerMinute || (hasHours && m >= SecondsPerMinute))
            {
                throw Bad(text);
            }

            seconds = h * SecondsPerHour + m * SecondsPerMinute + s;
        }
        else
        {
            throw Bad(text);
        }

        // A very long string of digits parses as infinity; that is not a time either.
        if (!double.IsFinite(seconds))
        {
            throw Bad(text);
        }

        return seconds;
    }

    /// <summary>
    /// A time for people: "mm:ss" (two-digit minutes, such as "09:05" or "39:12"), or "h:mm:ss" when
    /// <paramref name="withHours"/> is true (such as "1:02:03"). Rounded to the nearest whole second. Pass the same
    /// <paramref name="withHours"/> for every time on one line, so "00:00 to 10:02 of 39:12" lines up.
    /// </summary>
    public static string Format(double seconds, bool withHours)
    {
        long total = (long)Math.Round(Math.Max(0, seconds));
        long h = total / 3600;           // 3600 seconds in an hour
        long m = total / 60 % 60;        // whole minutes, then what is left after the whole hours
        long s = total % 60;             // what is left after the whole minutes
        var inv = CultureInfo.InvariantCulture;
        if (withHours)
        {
            return string.Format(inv, "{0}:{1:00}:{2:00}", h, m, s);
        }

        // Without hours, the minutes carry on past 59 (75:00), so nothing is lost if a caller passes false for a
        // time over an hour.
        return string.Format(inv, "{0:00}:{1:00}", total / 60, s);
    }

    /// <summary>The number in group <paramref name="name"/>, or 0 if that part is absent.</summary>
    private static double Part(Match match, string name)
    {
        Group g = match.Groups[name];
        return g.Success ? double.Parse(g.Value, CultureInfo.InvariantCulture) : 0;
    }

    private static ArgumentException Bad(string text) =>
        new($"'{text}' is not a time. Use seconds (600 or 90.5), units (10m, 1m30s, 1h) or mm:ss / hh:mm:ss (10:00, 1:02:03).");
}
