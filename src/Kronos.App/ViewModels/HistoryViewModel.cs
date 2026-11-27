using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kronos.App.Services;
using Kronos.Core.Abstractions;
using Kronos.Core.Services;

namespace Kronos.App.ViewModels;

public sealed record BarRow(string Label, string Value, double BarWidth, bool Highlight, string Detail = "");

public sealed partial class HistoryViewModel : ObservableObject
{
    private const double MaxBar = 260;
    private readonly ITimeEntryRepository _store;
    private readonly ISettingsStore _settings;
    private readonly IClock _clock;
    private readonly IDialogService _dialogs;

    public HistoryViewModel(ITimeEntryRepository store, ISettingsStore settings, TimeEntryService entries, IClock clock,
        IUiDispatcher ui, IDialogService dialogs)
    {
        _store = store;
        _settings = settings;
        _clock = clock;
        _dialogs = dialogs;
        var monday = ReportService.StartOfWeek(DateOnly.FromDateTime(clock.Now));
        _from = monday.ToDateTime(TimeOnly.MinValue);
        _to = monday.AddDays(6).ToDateTime(TimeOnly.MinValue);
        entries.EntriesChanged += (_, _) => ui.Post(() => _ = LoadAsync());
    }

    public ObservableCollection<BarRow> Days { get; } = [];
    public ObservableCollection<BarRow> Projects { get; } = [];
    public ObservableCollection<BarRow> WorkItems { get; } = [];
    public ObservableCollection<BarRow> Sources { get; } = [];
    public ObservableCollection<EntryRow> Entries { get; } = [];

    [ObservableProperty] private DateTime _from;
    [ObservableProperty] private DateTime _to;
    [ObservableProperty] private string _total = "";
    [ObservableProperty] private string _summary = "";

    private bool _suppressReload;

    partial void OnFromChanged(DateTime value) { if (!_suppressReload) _ = LoadAsync(); }
    partial void OnToChanged(DateTime value) { if (!_suppressReload) _ = LoadAsync(); }

    public async Task LoadAsync()
    {
        if (To < From) return;
        var from = DateOnly.FromDateTime(From);
        var to = DateOnly.FromDateTime(To);
        var settings = await _settings.GetSettingsAsync();
        var entries = await _store.GetEntriesAsync(from, to);
        var report = ReportService.Build(entries, from, to, settings);

        Total = DurationParser.Format(report.Total);
        var workingDays = report.ByDay.Count(d => d.IsWorkingDay);
        var filled = report.ByDay.Count(d => d.IsWorkingDay && d.Total > TimeSpan.Zero);
        Summary = $"{filled}/{workingDays} jours ouvrés renseignés · {entries.Count} saisies";

        var maxDay = Math.Max(1, report.ByDay.Max(d => d.Total.TotalHours));
        Fill(Days, report.ByDay
            .Where(d => d.IsWorkingDay || d.Total > TimeSpan.Zero)
            .Select(d => new BarRow(d.Date.ToString("ddd dd/MM"), DurationParser.Format(d.Total),
                d.Total.TotalHours / maxDay * MaxBar, d.IsWorkingDay && d.Total == TimeSpan.Zero)));
        Fill(Projects, report.ByProject.Select(ToBar));
        Fill(WorkItems, report.ByWorkItem.Take(15).Select(ToBar));
        Fill(Sources, report.BySource.Select(ToBar));
        Fill(Entries, entries.OrderByDescending(e => e.Date).ThenByDescending(e => e.Start).Select(e => new EntryRow(e)));
    }

    private static BarRow ToBar(GroupTotal g) =>
        new(g.Label, DurationParser.Format(g.Total), g.Share * MaxBar, false, $"{g.Share:P0}");

    private static void Fill<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (var i in items) target.Add(i);
    }

    private void SetRange(DateOnly from, DateOnly to)
    {
        _suppressReload = true;
        From = from.ToDateTime(TimeOnly.MinValue);
        To = to.ToDateTime(TimeOnly.MinValue);
        _suppressReload = false;
        _ = LoadAsync();
    }

    private DateOnly Today => DateOnly.FromDateTime(_clock.Now);

    [RelayCommand]
    private void ThisWeek()
    {
        var m = ReportService.StartOfWeek(Today);
        SetRange(m, m.AddDays(6));
    }

    [RelayCommand]
    private void LastWeek()
    {
        var m = ReportService.StartOfWeek(Today).AddDays(-7);
        SetRange(m, m.AddDays(6));
    }

    [RelayCommand]
    private void ThisMonth()
    {
        var first = new DateOnly(Today.Year, Today.Month, 1);
        SetRange(first, first.AddMonths(1).AddDays(-1));
    }

    [RelayCommand]
    private void LastMonth()
    {
        var first = new DateOnly(Today.Year, Today.Month, 1).AddMonths(-1);
        SetRange(first, first.AddMonths(1).AddDays(-1));
    }

    [RelayCommand]
    private async Task ExportCsvAsync()
    {
        var path = _dialogs.AskSaveFile($"kronos_{From:yyyyMMdd}_{To:yyyyMMdd}.csv", "CSV (*.csv)|*.csv");
        if (path is null) return;

        var entries = await _store.GetEntriesAsync(DateOnly.FromDateTime(From), DateOnly.FromDateTime(To));
        var sb = new StringBuilder("Date;Début;Durée (h);Ticket;Projet;Commentaire;Origine;Synchronisation\n");
        foreach (var e in entries)
        {
            var row = new EntryRow(e);
            sb.AppendJoin(';', e.Date.ToString("yyyy-MM-dd"), row.Start,
                    e.Duration.TotalHours.ToString("0.00", CultureInfo.GetCultureInfo("fr-FR")),
                    Csv(e.WorkItemLabel), Csv(e.Project), Csv(e.Comment), e.Source, row.Sync)
                .Append('\n');
        }
        await File.WriteAllTextAsync(path, sb.ToString(), new UTF8Encoding(true));
    }

    private static string Csv(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
}
