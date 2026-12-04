using Kronos.Core.Models;

namespace Kronos.Core.Services;

public sealed record DayTotal(DateOnly Date, TimeSpan Total, bool IsWorkingDay);
public sealed record GroupTotal(string Label, TimeSpan Total, double Share);

public sealed record PeriodReport(
    DateOnly From,
    DateOnly To,
    TimeSpan Total,
    IReadOnlyList<DayTotal> ByDay,
    IReadOnlyList<GroupTotal> ByProject,
    IReadOnlyList<GroupTotal> ByWorkItem,
    IReadOnlyList<GroupTotal> BySource);

public static class ReportService
{
    public static PeriodReport Build(IEnumerable<TimeEntry> entries, DateOnly from, DateOnly to, KronosSettings settings)
    {
        var inRange = entries.Where(e => e.Date >= from && e.Date <= to).ToList();
        var total = Sum(inRange);

        var byDay = new List<DayTotal>();
        for (var d = from; d <= to; d = d.AddDays(1))
            byDay.Add(new DayTotal(d, Sum(inRange.Where(e => e.Date == d)), settings.IsWorkingDay(d)));

        return new PeriodReport(from, to, total, byDay,
            ByProject(inRange),
            Group(inRange, e => string.IsNullOrWhiteSpace(e.WorkItemLabel) ? "Sans ticket" : e.WorkItemLabel, total),
            BySource(inRange));
    }

    /// <summary>Répartition par projet, du plus gros au plus petit.</summary>
    public static IReadOnlyList<GroupTotal> ByProject(IEnumerable<TimeEntry> entries)
    {
        var list = entries as IReadOnlyCollection<TimeEntry> ?? entries.ToList();
        return Group(list, e => string.IsNullOrWhiteSpace(e.Project) ? "Sans projet" : e.Project, Sum(list));
    }

    /// <summary>Répartition par type d'activité (réunion, chronomètre, IA, saisie manuelle).</summary>
    public static IReadOnlyList<GroupTotal> BySource(IEnumerable<TimeEntry> entries)
    {
        var list = entries as IReadOnlyCollection<TimeEntry> ?? entries.ToList();
        return Group(list, e => SourceLabel(e.Source), Sum(list));
    }

    public static string SourceLabel(EntrySource source) => source switch
    {
        EntrySource.Meeting => "Réunions / appels",
        EntrySource.Timer => "Chronomètre",
        EntrySource.Ai => "IA / agents",
        _ => "Saisie manuelle",
    };

    public static TimeSpan Sum(IEnumerable<TimeEntry> entries) =>
        entries.Aggregate(TimeSpan.Zero, (acc, e) => acc + e.Duration);

    private static List<GroupTotal> Group(IEnumerable<TimeEntry> entries, Func<TimeEntry, string> key, TimeSpan total) =>
        entries.GroupBy(key)
            .Select(g => (Label: g.Key, Total: Sum(g)))
            .OrderByDescending(g => g.Total)
            .Select(g => new GroupTotal(g.Label, g.Total, total > TimeSpan.Zero ? g.Total / total : 0))
            .ToList();

    public static DateOnly StartOfWeek(DateOnly date) =>
        date.AddDays(-(((int)date.DayOfWeek + 6) % 7)); // lundi
}

public static class AlertEvaluator
{
    /// <summary>
    /// Évalue les règles d'alerte. <paramref name="entries"/> doit couvrir au moins la semaine en cours
    /// et le jour ouvré précédent. La déduplication (une alerte par règle et par jour) est faite par l'appelant.
    /// </summary>
    public static IReadOnlyList<Alert> Evaluate(KronosSettings settings, IReadOnlyCollection<TimeEntry> entries, DateTime now)
    {
        var today = DateOnly.FromDateTime(now);
        var time = TimeOnly.FromDateTime(now);
        var alerts = new List<Alert>();
        if (!settings.IsWorkingDay(today)) return alerts;

        foreach (var rule in settings.AlertRules.Where(r => r.Enabled && time >= r.NotifyAt))
        {
            switch (rule.Kind)
            {
                case AlertKind.NoTimeYesterday:
                {
                    var previous = PreviousWorkingDay(settings, today);
                    if (previous is { } day && ReportService.Sum(entries.Where(e => e.Date == day)) == TimeSpan.Zero)
                        alerts.Add(new Alert(rule.Id, rule.Kind, today,
                            $"Aucun temps saisi le {day:dddd d MMMM}. Pensez à compléter votre journée."));
                    break;
                }
                case AlertKind.DayBelowThreshold:
                {
                    var done = ReportService.Sum(entries.Where(e => e.Date == today));
                    if (done.TotalHours < rule.ThresholdHours)
                        alerts.Add(new Alert(rule.Id, rule.Kind, today,
                            $"Seulement {DurationParser.Format(done)} saisies aujourd'hui (objectif {rule.ThresholdHours:0.#} h)."));
                    break;
                }
                case AlertKind.WeekBelowThreshold:
                {
                    var monday = ReportService.StartOfWeek(today);
                    var workingDays = Enumerable.Range(0, 7).Select(i => monday.AddDays(i)).Where(settings.IsWorkingDay).ToList();
                    if (workingDays.Count == 0) break;
                    var elapsed = workingDays.Count(d => d <= today);
                    var expected = rule.ThresholdHours * elapsed / workingDays.Count;
                    var done = ReportService.Sum(entries.Where(e => e.Date >= monday && e.Date <= today));
                    if (done.TotalHours < expected)
                        alerts.Add(new Alert(rule.Id, rule.Kind, today,
                            $"{DurationParser.Format(done)} saisies cette semaine, {expected:0.#} h attendues à ce stade."));
                    break;
                }
            }
        }
        return alerts;
    }

    public static DateOnly? PreviousWorkingDay(KronosSettings settings, DateOnly date)
    {
        for (int i = 1; i <= 7; i++)
        {
            var d = date.AddDays(-i);
            if (settings.IsWorkingDay(d)) return d;
        }
        return null;
    }
}

public static class ReminderPolicy
{
    public static bool IsWithinWorkHours(KronosSettings settings, DateTime now) =>
        settings.IsWorkingDay(DateOnly.FromDateTime(now)) &&
        TimeOnly.FromDateTime(now) >= settings.WorkDayStart &&
        TimeOnly.FromDateTime(now) < settings.WorkDayEnd;

    public static bool ShouldRemind(KronosSettings settings, DateTime now, DateTime? lastReminder, bool inCall)
    {
        if (!settings.RemindersEnabled || inCall || !IsWithinWorkHours(settings, now)) return false;
        var interval = TimeSpan.FromMinutes(Math.Max(5, settings.ReminderIntervalMinutes));
        return lastReminder is null || now - lastReminder.Value >= interval;
    }

    public static (string Title, string Message) BuildMessage(RunningTimer? timer, TimeSpan elapsed) =>
        timer is null
            ? ("Sur quoi travaillez-vous ?", "Aucun chronomètre en cours. Cliquez pour démarrer ou saisir du temps.")
            : ("Toujours sur cette tâche ?",
               $"{timer.Label} — en cours depuis {DurationParser.Format(elapsed)}. Cliquez pour changer de tâche.");
}
