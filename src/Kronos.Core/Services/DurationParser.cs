using System.Globalization;
using System.Text.RegularExpressions;

namespace Kronos.Core.Services;

/// <summary>
/// Saisie rapide de durée : "1h30", "1h", "45m", "45", "1.5", "1,5", "1:30", "2h 15m".
/// Un nombre seul ≤ 12 est interprété en heures, au-delà en minutes.
/// </summary>
public static partial class DurationParser
{
    [GeneratedRegex(@"^\s*(?:(?<h>\d+(?:[.,]\d+)?)\s*h)?\s*(?:(?<m>\d+)\s*(?:m|min)?)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex HoursMinutes();

    [GeneratedRegex(@"^\s*(?<h>\d+):(?<m>[0-5]\d)\s*$")]
    private static partial Regex Clock();

    public static bool TryParse(string? text, out TimeSpan duration)
    {
        duration = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();

        var clock = Clock().Match(text);
        if (clock.Success)
        {
            duration = new TimeSpan(int.Parse(clock.Groups["h"].Value), int.Parse(clock.Groups["m"].Value), 0);
            return duration > TimeSpan.Zero;
        }

        if (double.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            duration = number <= 12 ? TimeSpan.FromHours(number) : TimeSpan.FromMinutes(number);
            duration = TimeSpan.FromMinutes(Math.Round(duration.TotalMinutes));
            return duration > TimeSpan.Zero;
        }

        var match = HoursMinutes().Match(text);
        if (!match.Success || (!match.Groups["h"].Success && !match.Groups["m"].Success)) return false;

        double hours = match.Groups["h"].Success
            ? double.Parse(match.Groups["h"].Value.Replace(',', '.'), CultureInfo.InvariantCulture)
            : 0;
        int minutes = match.Groups["m"].Success ? int.Parse(match.Groups["m"].Value) : 0;
        duration = TimeSpan.FromMinutes(Math.Round(hours * 60) + minutes);
        return duration > TimeSpan.Zero;
    }

    public static string Format(TimeSpan duration)
    {
        var totalMinutes = (int)Math.Round(duration.TotalMinutes);
        int h = totalMinutes / 60, m = totalMinutes % 60;
        return h == 0 ? $"{m} min" : m == 0 ? $"{h} h" : $"{h} h {m:00}";
    }
}
