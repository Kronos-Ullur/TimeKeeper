using Kronos.App.ViewModels;
using Kronos.Core.Models;
using Kronos.Core.Services;

namespace Kronos.Tests;

public class DayBalanceDistributeTests
{
    private static TimeEntry E(string project, double minutes) =>
        new() { Project = project, Duration = TimeSpan.FromMinutes(minutes), Date = new(2026, 12, 7) };

    [Fact]
    public void Scales_up_keeping_each_project_share()
    {
        // 6 h : A 3 h (50 %), B 2 h (33 %), C 1 h (17 %) → 8 h : 4 h, 2 h 40, 1 h 20.
        var entries = new[] { E("A", 120), E("A", 60), E("B", 120), E("C", 60) };
        var result = DayBalanceService.Distribute(entries, TimeSpan.FromHours(8))!;

        Assert.Equal(TimeSpan.FromHours(8), result.Values.Aggregate(TimeSpan.Zero, (a, d) => a + d));
        Assert.Equal(TimeSpan.FromMinutes(160), result[entries[0].Id]);
        Assert.Equal(TimeSpan.FromMinutes(80), result[entries[1].Id]);
        Assert.Equal(TimeSpan.FromMinutes(160), result[entries[2].Id]);
        Assert.Equal(TimeSpan.FromMinutes(80), result[entries[3].Id]);
    }

    [Fact]
    public void Scales_down_and_rounds_to_an_exact_total()
    {
        var entries = new[] { E("A", 200), E("B", 200), E("C", 200) }; // 10 h → 8 h : 160 min chacun
        var result = DayBalanceService.Distribute(entries, TimeSpan.FromHours(8))!;
        Assert.All(result.Values, d => Assert.Equal(TimeSpan.FromMinutes(160), d));

        var uneven = new[] { E("A", 100), E("B", 100), E("C", 100) }; // 5 h → 8 h : 480 / 3 = 160
        var odd = DayBalanceService.Distribute(uneven, TimeSpan.FromMinutes(481))!; // reste d'une minute
        Assert.Equal(481, odd.Values.Sum(d => d.TotalMinutes));
        Assert.All(odd.Values, d => Assert.InRange(d.TotalMinutes, 160, 161));
    }

    [Fact]
    public void Keeps_at_least_one_minute_per_entry()
    {
        var entries = new[] { E("A", 600), E("B", 1), E("C", 1) };
        var result = DayBalanceService.Distribute(entries, TimeSpan.FromHours(8))!;
        Assert.Equal(480, result.Values.Sum(d => d.TotalMinutes));
        Assert.Equal(TimeSpan.FromMinutes(1), result[entries[1].Id]);
        Assert.Equal(TimeSpan.FromMinutes(1), result[entries[2].Id]);
    }

    [Fact]
    public void Returns_null_when_impossible()
    {
        Assert.Null(DayBalanceService.Distribute([], TimeSpan.FromHours(8)));
        Assert.Null(DayBalanceService.Distribute([E("A", 10), E("B", 10)], TimeSpan.FromMinutes(1)));
    }
}

public sealed class DayBalanceServiceTests : IDisposable
{
    private static readonly DateOnly Monday = new(2026, 12, 7);
    private readonly TempStore _db = new();
    private readonly FakeClock _clock = new(new DateTime(2026, 12, 7, 17, 0, 0));
    private readonly TimeEntryService _entries;
    private readonly TimerService _timer;
    private readonly DayBalanceService _service;

    public DayBalanceServiceTests()
    {
        var s = _db.Store;
        _entries = new TimeEntryService(s, s, _clock);
        _timer = new TimerService(s, s, _entries, _clock);
        _service = new DayBalanceService(s, _entries, _timer, s, s, _clock);
    }

    public void Dispose() => _db.Dispose();

    private Task<TimeEntry> AddAsync(DateOnly day, string project, double hours) =>
        _entries.AddAsync(new TimeEntry
        {
            Date = day, Duration = TimeSpan.FromHours(hours), Project = project, WorkItemLabel = project, Source = EntrySource.Manual,
        }, null);

    private async Task<Dictionary<string, TimeSpan>> ByProjectAsync(DateOnly day) =>
        (await _db.Store.GetEntriesAsync(day, day)).GroupBy(e => e.Project)
            .ToDictionary(g => g.Key, g => g.Aggregate(TimeSpan.Zero, (a, e) => a + e.Duration));

    [Fact]
    public async Task Balances_a_day_and_logs_the_reason()
    {
        var a = await AddAsync(Monday, "A", 4.5);
        await AddAsync(Monday, "B", 4.5); // 9 h → 8 h

        var result = await _service.BalanceAsync(Monday);

        Assert.NotNull(result);
        Assert.Equal(TimeSpan.FromHours(9), result.Before);
        Assert.Equal(2, result.Changed);
        var totals = await ByProjectAsync(Monday);
        Assert.Equal(TimeSpan.FromHours(4), totals["A"]);
        Assert.Equal(TimeSpan.FromHours(4), totals["B"]);
        var history = await _entries.GetHistoryAsync(a.Id);
        Assert.Contains(history, h => h.Kind == EntryChangeKind.Modified && h.Description.StartsWith("Répartition de la journée sur 8 h"));

        Assert.Null(await _service.BalanceAsync(Monday)); // déjà juste
    }

    [Fact]
    public async Task Sent_entries_are_queued_for_correction()
    {
        var e = await AddAsync(Monday, "A", 6);
        e.Sent = SentTime.Of(e, "R1");
        e.SyncStatus = SyncStatus.Synced;
        await _db.Store.SaveEntryAsync(e);

        await _service.BalanceAsync(Monday);

        var saved = (await _db.Store.GetEntryAsync(e.Id))!;
        Assert.Equal(TimeSpan.FromHours(8), saved.Duration);
        Assert.Equal(SyncStatus.Pending, saved.SyncStatus);
    }

    [Fact]
    public async Task End_of_day_waits_for_the_end_hour_then_runs_once()
    {
        await AddAsync(Monday, "A", 3);
        await AddAsync(Monday, "B", 3);

        Assert.Empty(await _service.RunEndOfDayAsync()); // 17 h : journée pas finie
        Assert.Equal(TimeSpan.FromHours(6), (await ByProjectAsync(Monday)).Values.Aggregate(TimeSpan.Zero, (x, y) => x + y));

        _clock.Now = new DateTime(2026, 12, 7, 18, 0, 0);
        var done = Assert.Single(await _service.RunEndOfDayAsync());
        Assert.Equal(Monday, done.Date);
        var totals = await ByProjectAsync(Monday);
        Assert.Equal(TimeSpan.FromHours(4), totals["A"]);
        Assert.Equal(TimeSpan.FromHours(4), totals["B"]);

        // Une saisie ajoutée ensuite n'est pas re-répartie automatiquement.
        await AddAsync(Monday, "C", 1);
        Assert.Empty(await _service.RunEndOfDayAsync());
        Assert.Equal(TimeSpan.FromHours(1), (await ByProjectAsync(Monday))["C"]);
    }

    [Fact]
    public async Task End_of_day_waits_for_a_running_timer()
    {
        await AddAsync(Monday, "A", 5);
        await _timer.StartAsync(null, "Revue");
        _clock.Now = new DateTime(2026, 12, 7, 18, 30, 0);
        Assert.Empty(await _service.RunEndOfDayAsync());

        await _timer.StopAsync(); // 1 h 30 de chronomètre → 6 h 30 au total
        var done = Assert.Single(await _service.RunEndOfDayAsync());
        Assert.Equal(TimeSpan.FromMinutes(390), done.Before);
        Assert.Equal(TimeSpan.FromHours(8), done.After);
    }

    [Fact]
    public async Task Catches_up_missed_working_days_and_skips_weekends()
    {
        // Kronos lancé le lundi 7 à 17 h : rien avant ce jour (première exécution).
        await _service.RunEndOfDayAsync();
        await AddAsync(Monday, "A", 7);
        var tuesday = Monday.AddDays(1);
        await AddAsync(tuesday, "A", 6);
        var saturday = Monday.AddDays(5);
        await AddAsync(saturday, "A", 2);

        _clock.Now = new DateTime(2026, 12, 14, 9, 0, 0); // lundi suivant, 9 h
        var done = await _service.RunEndOfDayAsync();

        Assert.Equal([Monday, tuesday], done.Select(d => d.Date));
        Assert.Equal(TimeSpan.FromHours(2), (await ByProjectAsync(saturday))["A"]);
        Assert.Equal(new DateOnly(2026, 12, 13), await _db.Store.GetLastBalancedDayAsync());
    }

    [Fact]
    public async Task Does_nothing_when_disabled()
    {
        var settings = await _db.Store.GetSettingsAsync();
        settings.AutoBalanceDay = false;
        await _db.Store.SaveSettingsAsync(settings);
        await AddAsync(Monday, "A", 6);
        _clock.Now = new DateTime(2026, 12, 7, 19, 0, 0);

        Assert.Empty(await _service.RunEndOfDayAsync());
        Assert.Equal(TimeSpan.FromHours(6), (await ByProjectAsync(Monday))["A"]);
    }

    [Fact]
    public async Task Uses_the_configured_target()
    {
        var settings = await _db.Store.GetSettingsAsync();
        settings.DailyTargetHours = 7.5;
        await _db.Store.SaveSettingsAsync(settings);
        await AddAsync(Monday, "A", 5);

        var result = await _service.BalanceAsync(Monday);
        Assert.Equal(TimeSpan.FromMinutes(450), result!.After);
    }
}

public sealed class TodayBalanceTests : IDisposable
{
    private readonly TempStore _db = new();
    private readonly FakeClock _clock = new(new DateTime(2026, 12, 7, 16, 0, 0));
    private readonly FakeDialogs _dialogs = new();
    private readonly TimeEntryService _entries;
    private readonly TodayViewModel _vm;

    public TodayBalanceTests()
    {
        var s = _db.Store;
        _entries = new TimeEntryService(s, s, _clock);
        var timer = new TimerService(s, s, _entries, _clock);
        var picker = new WorkItemPickerViewModel(new WorkItemService(s, s, new FakeConnectorFactory(new FakeConnector()), _clock), s);
        _vm = new TodayViewModel(s, _entries, timer, picker, _clock, new ImmediateDispatcher(), _dialogs,
            new DayBalanceService(s, _entries, timer, s, s, _clock));
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Offers_and_applies_the_balance_of_the_displayed_day()
    {
        await _vm.LoadAsync();
        Assert.False(_vm.CanBalance); // aucune saisie

        await _entries.AddAsync(new TimeEntry { Date = new(2026, 12, 7), Duration = TimeSpan.FromHours(2), Project = "A", WorkItemLabel = "A" }, null);
        await _entries.AddAsync(new TimeEntry { Date = new(2026, 12, 7), Duration = TimeSpan.FromHours(6), Project = "B", WorkItemLabel = "B" }, null);
        await _vm.LoadAsync();
        Assert.False(_vm.CanBalance); // déjà 8 h

        await _entries.AddAsync(new TimeEntry { Date = new(2026, 12, 7), Duration = TimeSpan.FromHours(2), Project = "C", WorkItemLabel = "C" }, null);
        await _vm.LoadAsync();
        Assert.True(_vm.CanBalance);
        Assert.Equal("⚖ Ramener à 8 h", _vm.BalanceLabel);

        _dialogs.ConfirmAnswer = false;
        await _vm.BalanceDayCommand.ExecuteAsync(null);
        Assert.True(_vm.CanBalance);

        _dialogs.ConfirmAnswer = true;
        await _vm.BalanceDayCommand.ExecuteAsync(null);
        Assert.False(_vm.CanBalance);
        Assert.Contains("ramenée de 10 h à 8 h", _vm.Message);
        Assert.Equal(["1 h 36", "1 h 36", "4 h 48"], _vm.Entries.Select(r => r.Duration).Order());
    }
}
