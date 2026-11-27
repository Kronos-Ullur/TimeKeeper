using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Kronos.Core.Abstractions;

namespace Kronos.Infrastructure.Teams;

/// <summary>
/// Lit le calendrier d'Outlook classique (bureau) via COM, sans Graph, pour retrouver la réunion planifiée
/// correspondant à un appel détecté (sujet + participants). Ne démarre jamais Outlook :
/// s'il n'est pas lancé (ou si seul le « nouvel Outlook » est utilisé), renvoie null.
/// </summary>
public sealed class OutlookCalendarReader : ICalendarReader
{
    private const int OlFolderCalendar = 9;

    public Task<CalendarEvent?> FindOverlappingAsync(DateTime start, DateTime end, CancellationToken ct) =>
        Task.FromResult(FindOverlapping(start, end));

    public CalendarEvent? FindOverlapping(DateTime start, DateTime end)
    {
        var outlook = Process.GetProcessesByName("OUTLOOK");
        foreach (var p in outlook) p.Dispose();
        if (outlook.Length == 0) return null;
        var type = Type.GetTypeFromProgID("Outlook.Application");
        if (type is null) return null;

        dynamic? app = null;
        try
        {
            app = Activator.CreateInstance(type);
            dynamic items = app!.GetNamespace("MAPI").GetDefaultFolder(OlFolderCalendar).Items;
            items.IncludeRecurrences = true;
            items.Sort("[Start]");

            // Outlook attend des dates au format de la culture courante, sans secondes.
            string F(DateTime d) => d.ToString("g", CultureInfo.CurrentCulture);
            dynamic restricted = items.Restrict($"[Start] < '{F(end.AddMinutes(1))}' AND [End] > '{F(start)}'");

            CalendarEvent? best = null;
            var bestOverlap = TimeSpan.Zero;
            foreach (dynamic appt in restricted)
            {
                DateTime s = appt.Start, e = appt.End;
                if (e - s >= TimeSpan.FromHours(12)) continue; // évènements « journée entière »
                var overlap = (e < end ? e : end) - (s > start ? s : start);
                if (overlap <= bestOverlap) continue;
                bestOverlap = overlap;
                best = new CalendarEvent((string)appt.Subject, s, e,
                    SplitAttendees((string)appt.RequiredAttendees, (string)appt.OptionalAttendees));
            }
            return best;
        }
        catch (COMException)
        {
            return null;
        }
        finally
        {
            if (app is not null) Marshal.FinalReleaseComObject(app);
        }
    }

    private static List<string> SplitAttendees(params string?[] lists) =>
        lists.Where(l => !string.IsNullOrWhiteSpace(l))
            .SelectMany(l => l!.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}
