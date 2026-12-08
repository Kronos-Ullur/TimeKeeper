using System.Globalization;
using System.Text.RegularExpressions;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;

namespace Kronos.Core.Services;

/// <summary>Une période de la grille : un jour (From == To) ou une semaine.</summary>
public sealed record WorkloadPeriod(DateOnly From, DateOnly To)
{
    public bool IsDay => From == To;
    public bool Contains(DateOnly d) => d >= From && d <= To;
}

/// <summary>Une case du plan : prévu (jour par jour) et réalisé d'un projet sur une période.</summary>
public sealed record WorkloadCell(WorkloadPeriod Period, TimeSpan Planned, TimeSpan Actual, string Note, IReadOnlyList<PlannedLoad> Plans);

public sealed record ProjectWorkload(string Project, IReadOnlyList<WorkloadCell> Cells)
{
    public TimeSpan Planned => Cells.Aggregate(TimeSpan.Zero, (acc, c) => acc + c.Planned);
    public TimeSpan Actual => Cells.Aggregate(TimeSpan.Zero, (acc, c) => acc + c.Actual);
}

/// <summary>Charge d'une période, tous projets confondus, face au temps disponible.</summary>
public sealed record PeriodWorkload(WorkloadPeriod Period, TimeSpan Capacity, TimeSpan Planned, TimeSpan Actual)
{
    public double Load => Capacity > TimeSpan.Zero ? Planned / Capacity : Planned > TimeSpan.Zero ? double.PositiveInfinity : 0;
}

public sealed record WorkloadPlan(IReadOnlyList<PeriodWorkload> Periods, IReadOnlyList<ProjectWorkload> Projects);

/// <summary>
/// Plan de charge : prévisionnel par projet et par jour, comparé au temps réellement saisi.
/// La grille se lit jour par jour (une semaine) ou semaine par semaine (cumul des jours).
/// </summary>
public sealed partial class WorkloadService(IWorkloadRepository plans, ITimeEntryRepository entries, ISettingsStore settings)
{
    public const string NoProject = "Sans projet";

    public event EventHandler? PlansChanged;

    /// <summary>Grille semaine par semaine, à partir de la semaine de <paramref name="firstDay"/>.</summary>
    public Task<WorkloadPlan> GetWeeksAsync(DateOnly firstDay, int weeks)
    {
        var first = ReportService.StartOfWeek(firstDay);
        return GetAsync(Enumerable.Range(0, weeks).Select(i => new WorkloadPeriod(first.AddDays(7 * i), first.AddDays(7 * i + 6))).ToList(),
            dropIdleDays: false);
    }

    /// <summary>Grille jour par jour de la semaine de <paramref name="anyDay"/> : jours ouvrés, plus les autres jours s'ils ont du prévu ou du réalisé.</summary>
    public Task<WorkloadPlan> GetDaysAsync(DateOnly anyDay)
    {
        var first = ReportService.StartOfWeek(anyDay);
        return GetAsync(Enumerable.Range(0, 7).Select(i => new WorkloadPeriod(first.AddDays(i), first.AddDays(i))).ToList(), dropIdleDays: true);
    }

    private async Task<WorkloadPlan> GetAsync(IReadOnlyList<WorkloadPeriod> periods, bool dropIdleDays)
    {
        var from = periods[0].From;
        var to = periods[^1].To;
        var loads = await plans.GetPlannedLoadsAsync(from, to);
        var done = await entries.GetEntriesAsync(from, to);
        var s = await settings.GetSettingsAsync();
        if (dropIdleDays)
            periods = periods.Where(p => s.IsWorkingDay(p.From) || loads.Any(l => p.Contains(l.Date)) || done.Any(e => p.Contains(e.Date))).ToList();
        return Build(loads, done, periods, s);
    }

    public static WorkloadPlan Build(IEnumerable<PlannedLoad> loads, IEnumerable<TimeEntry> done, IReadOnlyList<WorkloadPeriod> periods,
        KronosSettings settings)
    {
        bool InRange(DateOnly d) => periods.Any(p => p.Contains(d));
        var plannedLoads = loads.Where(l => InRange(l.Date)).ToList();
        var actual = done.Where(e => InRange(e.Date)).ToList();

        // Un projet est désigné par son nom, sans tenir compte de la casse ; le nom prévu l'emporte pour l'affichage.
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in plannedLoads) names.TryAdd(l.Project.Trim(), l.Project.Trim());
        foreach (var e in actual) names.TryAdd(ProjectOf(e), ProjectOf(e));

        var projects = names.Values
            .Select(name => new ProjectWorkload(name, periods.Select(p =>
            {
                var plan = plannedLoads.Where(l => p.Contains(l.Date) && Same(l.Project, name)).OrderBy(l => l.Date).ToList();
                return new WorkloadCell(p,
                    plan.Aggregate(TimeSpan.Zero, (acc, l) => acc + l.Planned),
                    ReportService.Sum(actual.Where(e => p.Contains(e.Date) && Same(ProjectOf(e), name))),
                    string.Join(" · ", plan.Select(l => l.Note).Where(n => n.Length > 0).Distinct()),
                    plan);
            }).ToList()))
            .OrderByDescending(p => p.Planned)
            .ThenByDescending(p => p.Actual)
            .ThenBy(p => p.Project, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        var totals = periods.Select((p, i) => new PeriodWorkload(p, Capacity(settings, p),
            projects.Aggregate(TimeSpan.Zero, (acc, pr) => acc + pr.Cells[i].Planned),
            projects.Aggregate(TimeSpan.Zero, (acc, pr) => acc + pr.Cells[i].Actual))).ToList();

        return new WorkloadPlan(totals, projects);
    }

    /// <summary>
    /// Fixe la charge prévue d'un projet sur chacun des <paramref name="days"/>, répétée sur <paramref name="repeatWeeks"/>
    /// semaines consécutives (mêmes jours de la semaine). Une charge nulle retire le prévisionnel de ces jours.
    /// </summary>
    public async Task SetAsync(string project, IReadOnlyCollection<DateOnly> days, TimeSpan planned, string note = "", int repeatWeeks = 1)
    {
        project = project.Trim();
        if (project.Length == 0) throw new ArgumentException("Indiquez le projet.");
        if (days.Count == 0) throw new ArgumentException("Choisissez au moins un jour.");
        if (planned < TimeSpan.Zero) throw new ArgumentException("La charge ne peut pas être négative.");
        if (planned > TimeSpan.FromHours(24)) throw new ArgumentException("La charge d'un jour ne peut pas dépasser 24 h.");
        if (repeatWeeks is < 1 or > 52) throw new ArgumentException("Répétition : entre 1 et 52 semaines.");

        var targets = days.Distinct().SelectMany(d => Enumerable.Range(0, repeatWeeks).Select(w => d.AddDays(7 * w))).Order().ToList();
        var existing = await plans.GetPlannedLoadsAsync(targets[0], targets[^1]);
        foreach (var day in targets)
        {
            var same = existing.Where(l => l.Date == day && Same(l.Project, project)).ToList();
            foreach (var duplicate in same.Skip(1)) await plans.DeletePlannedLoadAsync(duplicate.Id);
            var current = same.FirstOrDefault();
            if (planned == TimeSpan.Zero)
            {
                if (current is not null) await plans.DeletePlannedLoadAsync(current.Id);
                continue;
            }
            current ??= new PlannedLoad { Date = day };
            current.Project = project;
            current.Planned = planned;
            current.Note = note.Trim();
            await plans.SavePlannedLoadAsync(current);
        }
        PlansChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Temps disponible sur la période : jours ouvrés × capacité journalière.</summary>
    public static TimeSpan Capacity(KronosSettings settings, WorkloadPeriod period)
    {
        var days = 0;
        for (var d = period.From; d <= period.To; d = d.AddDays(1))
            if (settings.IsWorkingDay(d)) days++;
        return TimeSpan.FromHours(settings.DailyCapacityHours * days);
    }

    [GeneratedRegex(@"^\s*(?<n>\d+(?:[.,]\d+)?)\s*(?<u>j|jours?|d|h)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex Quantity();

    /// <summary>
    /// Lit une charge : « 1j » / « 0,5 j » (jours de <paramref name="hoursPerDay"/> heures), « 4 », « 4h », « 3h30 ».
    /// Un nombre seul est un nombre d'heures. « 0 » est accepté (retrait du prévisionnel).
    /// </summary>
    public static bool TryParseLoad(string? text, double hoursPerDay, out TimeSpan load)
    {
        load = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var match = Quantity().Match(text);
        if (match.Success)
        {
            var n = double.Parse(match.Groups["n"].Value.Replace(',', '.'), CultureInfo.InvariantCulture);
            var unit = match.Groups["u"].Value.ToLowerInvariant();
            var hours = unit.StartsWith('j') || unit == "d" ? n * hoursPerDay : n;
            load = TimeSpan.FromMinutes(Math.Round(hours * 60));
            return true;
        }
        return DurationParser.TryParse(text, allowZero: true, out load);
    }

    /// <summary>Affichage d'une charge en jours (« 2 j », « 1,5 j »).</summary>
    public static string FormatDays(TimeSpan load, double hoursPerDay) =>
        hoursPerDay <= 0 ? "" : $"{Math.Round(load.TotalHours / hoursPerDay, 1).ToString("0.#", CultureInfo.CurrentCulture)} j";

    public static string ProjectOf(TimeEntry e) => string.IsNullOrWhiteSpace(e.Project) ? NoProject : e.Project.Trim();

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}
