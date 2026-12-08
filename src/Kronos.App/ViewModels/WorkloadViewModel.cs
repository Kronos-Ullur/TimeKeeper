using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kronos.App.Services;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;
using Kronos.Core.Services;

namespace Kronos.App.ViewModels;

public enum LoadLevel
{
    /// <summary>Moins de 80 % de la capacité.</summary>
    Free,
    Ok,
    /// <summary>Plus que la capacité de la période.</summary>
    Over,
}

/// <summary>En-tête de colonne : un jour ou une semaine, et sa charge totale.</summary>
public sealed record PeriodColumn(WorkloadPeriod Period, string Title, string Subtitle, string Load, string Tooltip, double Ratio,
    LoadLevel Level, bool IsCurrent);

/// <summary>Case projet × période.</summary>
public sealed record WorkloadCellRow(string Project, WorkloadPeriod Period, string Text, string Days, string Tooltip, double Progress,
    bool HasPlan, bool IsUnplanned, bool IsOver, bool IsCurrent)
{
    public bool IsEmpty => !HasPlan && !IsUnplanned;
    public bool HasDays => Days.Length > 0;
}

public sealed record WorkloadRow(string Project, string Total, IReadOnlyList<WorkloadCellRow> Cells);

/// <summary>Projet à travailler : reste à faire par rapport au prévu.</summary>
public sealed record FocusRow(string Project, string Remaining, string Detail, double Progress, bool Done, bool IsOver);

/// <summary>Case à cocher d'un jour de la semaine dans le formulaire.</summary>
public sealed partial class PlanDayOption(int offset) : ObservableObject
{
    public int Offset { get; } = offset;
    [ObservableProperty] private string _label = "";
    [ObservableProperty] private string _date = "";
    [ObservableProperty] private bool _isChecked;
}

public sealed partial class WorkloadViewModel : ObservableObject
{
    public const int WeekCount = 6;

    private readonly WorkloadService _workload;
    private readonly IWorkItemRepository _workItems;
    private readonly ISettingsStore _settings;
    private readonly IClock _clock;
    private double _hoursPerDay = 7;

    /// <summary>Jours déjà planifiés pour le projet en cours de modification : ceux qu'on décoche sont retirés.</summary>
    private HashSet<DateOnly> _editScope = [];

    public WorkloadViewModel(WorkloadService workload, IWorkItemRepository workItems, ISettingsStore settings, TimeEntryService entries,
        IClock clock, IUiDispatcher ui)
    {
        _workload = workload;
        _workItems = workItems;
        _settings = settings;
        _clock = clock;
        DayOptions = new ObservableCollection<PlanDayOption>(Enumerable.Range(0, 7).Select(i => new PlanDayOption(i)));
        _firstWeek = ThisWeek.ToDateTime(TimeOnly.MinValue);
        _formWeek = _firstWeek;
        RefreshDayLabels();
        workload.PlansChanged += (_, _) => ui.Post(() => _ = LoadAsync());
        entries.EntriesChanged += (_, _) => ui.Post(() => _ = LoadAsync());
    }

    public ObservableCollection<PeriodColumn> Columns { get; } = [];
    public ObservableCollection<WorkloadRow> Rows { get; } = [];
    public ObservableCollection<FocusRow> TodayFocus { get; } = [];
    public ObservableCollection<FocusRow> WeekFocus { get; } = [];
    public ObservableCollection<string> ProjectSuggestions { get; } = [];
    public ObservableCollection<PlanDayOption> DayOptions { get; }

    /// <summary>Vue jour par jour (une semaine) ; sinon semaine par semaine (6 semaines).</summary>
    [ObservableProperty] private bool _isDayView = true;
    [ObservableProperty] private DateTime _firstWeek;
    [ObservableProperty] private string _period = "";
    [ObservableProperty] private string _todaySummary = "";
    [ObservableProperty] private string _weekSummary = "";
    [ObservableProperty] private bool _hasRows;

    // Formulaire
    [ObservableProperty] private string _project = "";
    [ObservableProperty] private DateTime _formWeek;
    [ObservableProperty] private string _load = "1j";
    [ObservableProperty] private int _repeatWeeks = 1;
    [ObservableProperty] private string _note = "";
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private string _formTitle = "Ajouter un prévisionnel";
    [ObservableProperty] private string _editHint = "";
    [ObservableProperty] private bool _canDelete;
    [ObservableProperty] private string _capacity = "7";

    private DateOnly Today => DateOnly.FromDateTime(_clock.Now);
    private DateOnly ThisWeek => ReportService.StartOfWeek(Today);
    private DateOnly First => ReportService.StartOfWeek(DateOnly.FromDateTime(FirstWeek));
    private DateOnly FormMonday => ReportService.StartOfWeek(DateOnly.FromDateTime(FormWeek));

    partial void OnFirstWeekChanged(DateTime value) => _ = LoadAsync();
    partial void OnIsDayViewChanged(bool value) => _ = LoadAsync();
    partial void OnFormWeekChanged(DateTime value) => RefreshDayLabels();

    public async Task LoadAsync()
    {
        var settings = await _settings.GetSettingsAsync();
        _hoursPerDay = settings.DailyCapacityHours;
        Capacity = _hoursPerDay.ToString("0.##", CultureInfo.CurrentCulture);

        var plan = IsDayView ? await _workload.GetDaysAsync(First) : await _workload.GetWeeksAsync(First, WeekCount);
        var last = IsDayView ? First.AddDays(6) : First.AddDays(7 * WeekCount - 1);
        Period = IsDayView
            ? $"Semaine {Iso(First)} · du {First:dd/MM} au {last:dd/MM/yyyy}"
            : $"Semaines {Iso(First)} à {Iso(last)} · du {First:dd/MM} au {last:dd/MM/yyyy}";

        Fill(Columns, plan.Periods.Select(ToColumn));
        Fill(Rows, plan.Projects.Select(p => new WorkloadRow(p.Project,
            p.Planned > TimeSpan.Zero
                ? $"{DurationParser.Format(p.Planned)} prévues ({WorkloadService.FormatDays(p.Planned, _hoursPerDay)})"
                : "non prévu",
            p.Cells.Select(c => ToCell(p.Project, c)).ToList())));
        HasRows = Rows.Count > 0;

        await LoadFocusAsync(settings);
        await LoadSuggestionsAsync(plan);
    }

    /// <summary>« Aujourd'hui » et « Cette semaine » : toujours le présent, quelle que soit la période affichée.</summary>
    private async Task LoadFocusAsync(KronosSettings settings)
    {
        var days = await _workload.GetDaysAsync(Today);
        var index = days.Periods.ToList().FindIndex(p => p.Period.From == Today);
        var today = index < 0 ? (Rows: new List<FocusRow>(), Planned: TimeSpan.Zero, Remaining: TimeSpan.Zero) : Focus(days.Projects.Select(p => p.Cells[index]), days.Projects);
        Fill(TodayFocus, today.Rows);
        TodaySummary = TodayFocus.Count == 0
            ? "Rien de prévu aujourd'hui."
            : $"{DurationParser.Format(today.Remaining)} restant sur {DurationParser.Format(today.Planned)} prévues";

        var week = await _workload.GetWeeksAsync(ThisWeek, 1);
        var thisWeek = Focus(week.Projects.Select(p => p.Cells[0]), week.Projects);
        Fill(WeekFocus, thisWeek.Rows);
        var remainingDays = Enumerable.Range(0, 7).Select(i => ThisWeek.AddDays(i)).Count(d => d >= Today && settings.IsWorkingDay(d));
        WeekSummary = WeekFocus.Count == 0
            ? "Rien de prévu cette semaine : ajoutez un prévisionnel."
            : $"{DurationParser.Format(thisWeek.Remaining)} restant · {remainingDays} jour(s) ouvré(s) restant(s) · " +
              $"capacité {DurationParser.Format(week.Periods[0].Capacity)}";
    }

    private static (List<FocusRow> Rows, TimeSpan Planned, TimeSpan Remaining) Focus(IEnumerable<WorkloadCell> cells,
        IEnumerable<ProjectWorkload> projects)
    {
        var items = cells.Zip(projects, (c, p) => (p.Project, c.Planned, c.Actual)).Where(x => x.Planned > TimeSpan.Zero).ToList();
        var rows = items
            .OrderByDescending(x => x.Planned - x.Actual)
            .Select(x =>
            {
                var remaining = x.Planned - x.Actual;
                var done = remaining <= TimeSpan.Zero;
                return new FocusRow(x.Project,
                    done ? "terminé" : $"reste {DurationParser.Format(remaining)}",
                    $"{DurationParser.Format(x.Actual)} / {DurationParser.Format(x.Planned)}",
                    Math.Min(1, x.Actual / x.Planned), done, x.Actual > x.Planned);
            }).ToList();
        var total = items.Aggregate(TimeSpan.Zero, (acc, x) => acc + x.Planned);
        var left = items.Where(x => x.Planned > x.Actual).Aggregate(TimeSpan.Zero, (acc, x) => acc + (x.Planned - x.Actual));
        return (rows, total, left);
    }

    private async Task LoadSuggestionsAsync(WorkloadPlan plan)
    {
        var known = (await _workItems.SearchWorkItemsAsync(null, 500)).Select(w => w.Project)
            .Concat(plan.Projects.Select(p => p.Project))
            .Where(p => !string.IsNullOrWhiteSpace(p) && p != WorkloadService.NoProject)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.CurrentCultureIgnoreCase);
        Fill(ProjectSuggestions, known);
    }

    private PeriodColumn ToColumn(PeriodWorkload w)
    {
        var p = w.Period;
        var level = w.Load > 1 ? LoadLevel.Over : w.Load >= 0.8 ? LoadLevel.Ok : LoadLevel.Free;
        var free = w.Capacity - w.Planned;
        var tooltip = $"Prévu {DurationParser.Format(w.Planned)} ({WorkloadService.FormatDays(w.Planned, _hoursPerDay)}) " +
                      $"sur {DurationParser.Format(w.Capacity)} disponibles" +
                      (free > TimeSpan.Zero ? $" · libre {DurationParser.Format(free)}" : free < TimeSpan.Zero ? $" · surcharge {DurationParser.Format(-free)}" : "") +
                      (p.From <= Today ? $"\nRéalisé {DurationParser.Format(w.Actual)}" : "");
        var title = p.IsDay ? Capitalize(DayName(p.From)) : $"S{Iso(p.From)}";
        var subtitle = p.IsDay ? $"{p.From:dd/MM}" : $"{p.From:dd/MM} – {p.From.AddDays(4):dd/MM}";
        return new PeriodColumn(p, title, subtitle, w.Capacity > TimeSpan.Zero ? $"{w.Load:P0}" : "—", tooltip,
            double.IsFinite(w.Load) ? Math.Min(1, w.Load) : 1, level, p.Contains(Today));
    }

    private WorkloadCellRow ToCell(string project, WorkloadCell c)
    {
        var p = c.Period;
        var started = p.From <= Today;
        var hasPlan = c.Planned > TimeSpan.Zero;
        var unplanned = !hasPlan && c.Actual > TimeSpan.Zero;
        var text = hasPlan
            ? started ? $"{DurationParser.Format(c.Actual)} / {DurationParser.Format(c.Planned)}" : DurationParser.Format(c.Planned)
            : unplanned ? DurationParser.Format(c.Actual) : "";
        // En vue semaines, les jours planifiés sont rappelés sous la durée (« lun · mar · jeu »).
        var days = p.IsDay ? "" : string.Join(" · ", c.Plans.Select(l => DayName(l.Date)));
        var where = p.IsDay ? Capitalize(p.From.ToString("dddd d MMMM", CultureInfo.CurrentCulture)) : $"semaine {Iso(p.From)}";
        var detail = p.IsDay ? "" : string.Concat(c.Plans.Select(l => $"\n  {DayName(l.Date)} {l.Date:dd/MM} : {DurationParser.Format(l.Planned)}"));
        var tooltip = hasPlan
            ? $"{project} — {where}\nPrévu : {DurationParser.Format(c.Planned)} ({WorkloadService.FormatDays(c.Planned, _hoursPerDay)}){detail}" +
              (started ? $"\nRéalisé : {DurationParser.Format(c.Actual)}" : "") +
              (c.Note.Length > 0 ? $"\n{c.Note}" : "") + "\nCliquer pour modifier."
            : unplanned
                ? $"{project} — {where}\nRéalisé sans prévisionnel : {DurationParser.Format(c.Actual)}\nCliquer pour planifier."
                : $"Cliquer pour planifier {project} — {where}.";
        return new WorkloadCellRow(project, p, text, days, tooltip, hasPlan ? Math.Min(1, c.Actual / c.Planned) : 0,
            hasPlan, unplanned, hasPlan && c.Actual > c.Planned, p.Contains(Today));
    }

    // ---------- Formulaire ----------

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (string.IsNullOrWhiteSpace(Project))
        {
            Message = "Indiquez le projet.";
            return;
        }
        if (!WorkloadService.TryParseLoad(Load, _hoursPerDay, out var load))
        {
            Message = "Charge invalide. Exemples : 1j, 0,5 j, 4h, 3h30.";
            return;
        }
        var days = CheckedDays();
        var removed = _editScope.Except(days).Order().ToList();
        if (days.Count == 0 && removed.Count == 0)
        {
            Message = "Cochez au moins un jour.";
            return;
        }
        try
        {
            if (days.Count > 0) await _workload.SetAsync(Project, days, load, Note, RepeatWeeks);
            if (removed.Count > 0) await _workload.SetAsync(Project, removed, TimeSpan.Zero);

            var parts = new List<string>();
            if (days.Count > 0)
            {
                var when = $"{string.Join(", ", days.Select(DayName))}" +
                           (RepeatWeeks > 1 ? $", sur {RepeatWeeks} semaines à partir de la S{Iso(FormMonday)}" : $" (S{Iso(FormMonday)})");
                parts.Add(load == TimeSpan.Zero
                    ? $"Prévisionnel retiré : {when}"
                    : $"{DurationParser.Format(load)} par jour ({WorkloadService.FormatDays(load, _hoursPerDay)}) : {when}");
            }
            if (removed.Count > 0) parts.Add($"retiré : {string.Join(", ", removed.Select(DayName))}");
            Message = $"{Project.Trim()} — {string.Join(" · ", parts)}.";
            ResetForm(keepProject: true);
        }
        catch (ArgumentException ex)
        {
            Message = ex.Message;
        }
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (_editScope.Count == 0) return;
        await _workload.SetAsync(Project, _editScope, TimeSpan.Zero);
        Message = $"Prévisionnel retiré pour {Project.Trim()} : {string.Join(", ", _editScope.Order().Select(DayName))}.";
        ResetForm(keepProject: false);
    }

    /// <summary>Clic sur une case : charge le projet, la semaine et les jours planifiés dans le formulaire.</summary>
    [RelayCommand]
    private async Task EditCellAsync(WorkloadCellRow? cell)
    {
        if (cell is null) return;
        Message = "";
        RepeatWeeks = 1;
        Project = cell.Project == WorkloadService.NoProject ? "" : cell.Project;
        FormWeek = ReportService.StartOfWeek(cell.Period.From).ToDateTime(TimeOnly.MinValue);

        var plan = cell.Period.IsDay ? await _workload.GetDaysAsync(cell.Period.From) : await _workload.GetWeeksAsync(cell.Period.From, 1);
        var plans = plan.Projects.FirstOrDefault(p => string.Equals(p.Project, cell.Project, StringComparison.OrdinalIgnoreCase))?
            .Cells.FirstOrDefault(c => c.Period == cell.Period)?.Plans ?? [];

        _editScope = plans.Select(l => l.Date).ToHashSet();
        foreach (var option in DayOptions)
        {
            var day = FormMonday.AddDays(option.Offset);
            option.IsChecked = cell.Period.IsDay ? day == cell.Period.From : _editScope.Contains(day);
        }

        var distinct = plans.Select(l => l.Planned).Distinct().ToList();
        Load = distinct.Count == 1 ? EditText(distinct[0]) : distinct.Count == 0 ? "1j" : "";
        Note = string.Join(" · ", plans.Select(l => l.Note).Where(n => n.Length > 0).Distinct());
        CanDelete = _editScope.Count > 0;
        var where = cell.Period.IsDay ? $"{DayName(cell.Period.From)} {cell.Period.From:dd/MM}" : $"semaine {Iso(cell.Period.From)}";
        FormTitle = CanDelete ? $"Modifier {cell.Project} · {where}" : $"Planifier {cell.Project} · {where}";
        EditHint = !CanDelete ? ""
            : distinct.Count > 1 ? "Charges différentes selon les jours : saisissez la charge à appliquer aux jours cochés."
            : "Les jours décochés seront retirés du prévisionnel.";
    }

    [RelayCommand]
    private async Task CheckWorkingDaysAsync()
    {
        var settings = await _settings.GetSettingsAsync();
        foreach (var option in DayOptions) option.IsChecked = settings.IsWorkingDay(FormMonday.AddDays(option.Offset));
    }

    [RelayCommand]
    private void CancelEdit()
    {
        ResetForm(keepProject: false);
        Message = "";
    }

    private void ResetForm(bool keepProject)
    {
        if (!keepProject) Project = "";
        Load = "1j";
        Note = "";
        RepeatWeeks = 1;
        foreach (var option in DayOptions) option.IsChecked = false;
        _editScope = [];
        CanDelete = false;
        EditHint = "";
        FormTitle = "Ajouter un prévisionnel";
    }

    private List<DateOnly> CheckedDays() => DayOptions.Where(o => o.IsChecked).Select(o => FormMonday.AddDays(o.Offset)).ToList();

    private void RefreshDayLabels()
    {
        foreach (var option in DayOptions)
        {
            var day = FormMonday.AddDays(option.Offset);
            option.Label = Capitalize(DayName(day));
            option.Date = $"{day:dd/MM}";
        }
    }

    [RelayCommand]
    private async Task SaveCapacityAsync()
    {
        if (!double.TryParse(Capacity.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var hours) || hours is <= 0 or > 24)
        {
            Message = "Capacité invalide : nombre d'heures par jour, entre 0 et 24.";
            return;
        }
        var settings = await _settings.GetSettingsAsync();
        settings.DailyCapacityHours = hours;
        await _settings.SaveSettingsAsync(settings);
        Message = $"Capacité : {hours:0.##} h par jour ouvré (1 j = {hours:0.##} h).";
        await LoadAsync();
    }

    // ---------- Navigation ----------

    [RelayCommand] private void PreviousWeeks() => FirstWeek = FirstWeek.AddDays(-7);
    [RelayCommand] private void NextWeeks() => FirstWeek = FirstWeek.AddDays(7);
    [RelayCommand] private void GoThisWeek() => FirstWeek = ThisWeek.ToDateTime(TimeOnly.MinValue);
    [RelayCommand] private void ShowDays() => IsDayView = true;
    [RelayCommand] private void ShowWeeks() => IsDayView = false;

    private static string EditText(TimeSpan load) =>
        load.TotalMinutes % 60 == 0 ? $"{(long)load.TotalHours}h" : DurationParser.ToEditText(load);

    private static string DayName(DateOnly d) => d.ToString("ddd", CultureInfo.CurrentCulture).TrimEnd('.');

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpper(s[0], CultureInfo.CurrentCulture) + s[1..];

    private static int Iso(DateOnly d) => ISOWeek.GetWeekOfYear(d.ToDateTime(TimeOnly.MinValue));

    private static void Fill<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (var i in items) target.Add(i);
    }
}
