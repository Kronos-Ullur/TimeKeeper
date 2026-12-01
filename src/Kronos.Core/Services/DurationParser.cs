using System.Globalization;
using System.Text.RegularExpressions;

namespace Kronos.Core.Services;

/// <summary>
/// Saisie rapide de durée : "1h30", "1h", "45m", "45", "1.5", "1,5", "1:30", "2h 15m", et avec secondes
/// "5m30s", "30s", "0:05:30". Un nombre seul ≤ 12 est interprété en heures, au-delà en minutes.
/// </summary>
public static partial class DurationParser
{
    [GeneratedRegex(@"^\s*(?:(?<h>\d+(?:[.,]\d+)?)\s*h)?\s*(?:(?<m>\d+)(?!\d)(?!\s*s)\s*(?:min|m)?)?\s*(?:(?<s>\d+)\s*s)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex HoursMinutes();

    [GeneratedRegex(@"^\s*(?<h>\d+):(?<m>[0-5]\d)(?::(?<s>[0-5]\d))?\s*$")]
    private static partial Regex Clock();

    public static bool TryParse(string? text, out TimeSpan duration) => TryParse(text, allowZero: false, out duration);

    /// <param name="allowZero">Accepte une durée nulle (« 0 ») : utile pour un temps optionnel.</param>
    public static bool TryParse(string? text, bool allowZero, out TimeSpan duration)
    {
        duration = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();
        bool Valid(TimeSpan d) => allowZero ? d >= TimeSpan.Zero : d > TimeSpan.Zero;

        var clock = Clock().Match(text);
        if (clock.Success)
        {
            duration = new TimeSpan(int.Parse(clock.Groups["h"].Value), int.Parse(clock.Groups["m"].Value),
                clock.Groups["s"].Success ? int.Parse(clock.Groups["s"].Value) : 0);
            return Valid(duration);
        }

        if (double.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            duration = number <= 12 ? TimeSpan.FromHours(number) : TimeSpan.FromMinutes(number);
            duration = TimeSpan.FromMinutes(Math.Round(duration.TotalMinutes));
            return Valid(duration);
        }

        var match = HoursMinutes().Match(text);
        if (!match.Success || (!match.Groups["h"].Success && !match.Groups["m"].Success && !match.Groups["s"].Success)) return false;

        double hours = match.Groups["h"].Success
            ? double.Parse(match.Groups["h"].Value.Replace(',', '.'), CultureInfo.InvariantCulture)
            : 0;
        int minutes = match.Groups["m"].Success ? int.Parse(match.Groups["m"].Value) : 0;
        int seconds = match.Groups["s"].Success ? int.Parse(match.Groups["s"].Value) : 0;
        duration = TimeSpan.FromMinutes(Math.Round(hours * 60) + minutes) + TimeSpan.FromSeconds(seconds);
        return Valid(duration);
    }

    /// <summary>Affichage : « 45 min », « 1 h 30 » ; les secondes n'apparaissent que si la durée en a (« 5 min 30 s »).</summary>
    public static string Format(TimeSpan duration)
    {
        var totalSeconds = (long)Math.Round(duration.TotalSeconds);
        if (totalSeconds % 60 != 0)
        {
            long hs = totalSeconds / 3600, ms = totalSeconds / 60 % 60, ss = totalSeconds % 60;
            return hs > 0 ? $"{hs} h {ms:00} min {ss:00} s" : ms > 0 ? $"{ms} min {ss:00} s" : $"{ss} s";
        }
        var totalMinutes = (int)(totalSeconds / 60);
        int h = totalMinutes / 60, m = totalMinutes % 60;
        return h == 0 ? $"{m} min" : m == 0 ? $"{h} h" : $"{h} h {m:00}";
    }

    /// <summary>Texte de saisie relu sans perte par <see cref="TryParse(string?, out TimeSpan)"/> : « 1:30 » ou « 0:05:30 ».</summary>
    public static string ToEditText(TimeSpan duration)
    {
        var total = (long)Math.Round(duration.TotalSeconds);
        var text = $"{total / 3600}:{total / 60 % 60:00}";
        return total % 60 == 0 ? text : $"{text}:{total % 60:00}";
    }
}
