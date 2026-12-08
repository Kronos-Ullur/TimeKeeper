using Kronos.App.ViewModels;
using Kronos.Core.Models;
using Kronos.Core.Services;

namespace Kronos.Tests;

public class WorkloadParsingTests
{
    [Theory]
    [InlineData("1j", 7 * 60)]
    [InlineData("0,5 j", 210)]
    [InlineData("0.5 jour", 210)]
    [InlineData("2 jours", 14 * 60)]
    [InlineData("4", 4 * 60)]
    [InlineData("4h", 4 * 60)]
    [InlineData("3h30", 210)]
    [InlineData("0", 0)]
    public void Reads_days_and_hours(string text, int minutes)
    {
        Assert.True(WorkloadService.TryParseLoad(text, 7, out var load));
        Assert.Equal(TimeSpan.FromMinutes(minutes), load);
    }

    [Theory]
    [InlineData("")]
    [InlineData("beaucoup")]
    [InlineData("-2j")]
    public void Rejects_invalid_loads(string text) => Assert.False(WorkloadService.TryParseLoad(text, 7, out _));

    [Fact]
    public void Capacity_counts_working_days_of_the_period()
    {
        var settings = new KronosSettings { DailyCapacityHours = 7 };
        var monday = new DateOnly(2026, 11, 23);
        Assert.Equal(TimeSpan.FromHours(35), WorkloadService.Capacity(settings, new WorkloadPeriod(monday, monday.AddDays(6))));
        Assert.Equal(TimeSpan.FromHours(7), WorkloadService.Capacity(settings, new WorkloadPeriod(monday, monday)));
        Assert.Equal(TimeSpan.Zero, WorkloadService.Capacity(settings, new WorkloadPeriod(monday.AddDays(5), monday.AddDays(5)))); // samedi
    }
}

public class WorkloadBuildTests
{
    private static readonly DateOnly Monday = new(2026, 11, 23);

    private static PlannedLoad Plan(string project, DateOnly day, double hours, string note = "") =>
        new() { Project = project, Date = day, Planned = TimeSpan.FromHours(hours), Note = note };

    [Fact]
    public void Weeks_sum_the_planned_days_and_keep_them_for_detail()
    {
        var loads = new[]
        {
            Plan("Alpha", Monday, 7, "Recette"),
            Plan("Alpha", Monday.AddDays(3), 7),
            Plan("Alpha", Monday.AddDays(7), 3.5),
            Plan("Beta", Monday.AddDays(1), 7),
            Plan("Beta", Monday.AddDays(2), 7),
            Plan("Beta", Monday.AddDays(4), 7),
        };
        var done = new[]
        {
            new TimeEntry { Date = Monday.AddDays(2), Duration = TimeSpan.FromHours(5), Project = "alpha" }, // casse différente
            new TimeEntry { Date = Monday.AddDays(3), Duration = TimeSpan.FromHours(2), Project = "" },
            new TimeEntry { Date = Monday.AddDays(30), Duration = TimeSpan.FromHours(9), Project = "Alpha" }, // hors période
        };
        var periods = new[] { new WorkloadPeriod(Monday, Monday.AddDays(6)), new WorkloadPeriod(Monday.AddDays(7), Monday.AddDays(13)) };

        var plan = WorkloadService.Build(loads, done, periods, new KronosSettings());

        Assert.Equal(["Beta", "Alpha", WorkloadService.NoProject], plan.Projects.Select(p => p.Project));
        var alpha = plan.Projects.Single(p => p.Project == "Alpha").Cells[0];
        Assert.Equal(TimeSpan.FromHours(14), alpha.Planned);
        Assert.Equal(TimeSpan.FromHours(5), alpha.Actual);
        Assert.Equal([Monday, Monday.AddDays(3)], alpha.Plans.Select(l => l.Date));
        Assert.Equal("Recette", alpha.Note);

        Assert.Equal(TimeSpan.FromHours(35), plan.Periods[0].Planned);
        Assert.Equal(TimeSpan.FromHours(7), plan.Periods[0].Actual);
        Assert.Equal(1.0, plan.Periods[0].Load, 3);
    }

    [Fact]
    public void Days_show_which_project_is_planned_each_day()
    {
        var loads = new[] { Plan("Alpha", Monday, 7), Plan("Beta", Monday.AddDays(1), 4), Plan("Alpha", Monday.AddDays(1), 4) };
        var periods = Enumerable.Range(0, 5).Select(i => new WorkloadPeriod(Monday.AddDays(i), Monday.AddDays(i))).ToList();

        var plan = WorkloadService.Build(loads, [], periods, new KronosSettings());

        var alpha = plan.Projects.Single(p => p.Project == "Alpha");
        Assert.Equal([7.0, 4, 0, 0, 0], alpha.Cells.Select(c => c.Planned.TotalHours));
        Assert.Equal(TimeSpan.FromHours(8), plan.Periods[1].Planned);
        Assert.True(plan.Periods[1].Load > 1); // 8 h prévues pour 7 h disponibles
    }
}

public sealed class WorkloadServiceTests : IDisposable
{
    private static readonly DateOnly Monday = new(2026, 11, 23);
    private readonly TempStore _db = new();
    private readonly WorkloadService _service;

    public WorkloadServiceTests() => _service = new WorkloadService(_db.Store, _db.Store, _db.Store);

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Sets_load_per_day_and_replaces_it_without_duplicates()
    {
        await _service.SetAsync(" Alpha ", [Monday, Monday.AddDays(3)], TimeSpan.FromHours(7), "Recette");
        await _service.SetAsync("ALPHA", [Monday], TimeSpan.FromHours(4));

        var stored = await _db.Store.GetPlannedLoadsAsync(Monday, Monday.AddDays(6));
        Assert.Equal([Monday, Monday.AddDays(3)], stored.Select(l => l.Date));
        Assert.Equal(TimeSpan.FromHours(4), stored[0].Planned);
        Assert.Equal("ALPHA", stored[0].Project);
        Assert.Equal("Recette", stored[1].Note);
    }

    [Fact]
    public async Task Repeats_same_weekdays_and_zero_removes()
    {
        var changes = 0;
        _service.PlansChanged += (_, _) => changes++;

        await _service.SetAsync("Alpha", [Monday, Monday.AddDays(2)], TimeSpan.FromHours(7), repeatWeeks: 3);
        var all = await _db.Store.GetPlannedLoadsAsync(Monday, Monday.AddDays(20));
        Assert.Equal(6, all.Count);
        Assert.All(all, l => Assert.Contains(l.Date.DayOfWeek, new[] { DayOfWeek.Monday, DayOfWeek.Wednesday }));

        await _service.SetAsync("Alpha", [Monday.AddDays(7)], TimeSpan.Zero);
        Assert.Equal(5, (await _db.Store.GetPlannedLoadsAsync(Monday, Monday.AddDays(20))).Count);
        Assert.Equal(2, changes);
    }

    [Fact]
    public async Task Rejects_invalid_requests()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _service.SetAsync("  ", [Monday], TimeSpan.FromHours(1)));
        await Assert.ThrowsAsync<ArgumentException>(() => _service.SetAsync("Alpha", [], TimeSpan.FromHours(1)));
        await Assert.ThrowsAsync<ArgumentException>(() => _service.SetAsync("Alpha", [Monday], TimeSpan.FromHours(25)));
        await Assert.ThrowsAsync<ArgumentException>(() => _service.SetAsync("Alpha", [Monday], TimeSpan.FromHours(1), repeatWeeks: 0));
    }

    [Fact]
    public async Task Day_view_hides_idle_weekend_but_keeps_planned_one()
    {
        var plan = await _service.GetDaysAsync(Monday.AddDays(2));
        Assert.Equal(5, plan.Periods.Count);

        await _service.SetAsync("Astreinte", [Monday.AddDays(5)], TimeSpan.FromHours(3));
        plan = await _service.GetDaysAsync(Monday);
        Assert.Equal(6, plan.Periods.Count);
        Assert.Equal(Monday.AddDays(5), plan.Periods[^1].Period.From);
    }
}

public sealed class WorkloadViewModelTests : IDisposable
{
    private static readonly DateOnly Monday = new(2026, 11, 23);
    private readonly TempStore _db = new();
    private readonly FakeClock _clock = new(new DateTime(2026, 11, 25, 10, 0, 0)); // mercredi
    private readonly TimeEntryService _entries;
    private readonly WorkloadService _service;
    private readonly WorkloadViewModel _vm;

    public WorkloadViewModelTests()
    {
        var s = _db.Store;
        _entries = new TimeEntryService(s, s, _clock);
        _service = new WorkloadService(s, s, s);
        _vm = new WorkloadViewModel(_service, s, s, _entries, _clock, new ImmediateDispatcher());
    }

    public void Dispose() => _db.Dispose();

    private PlanDayOption Day(DayOfWeek day) => _vm.DayOptions[((int)day + 6) % 7];

    [Fact]
    public async Task Day_view_shows_each_working_day_with_its_projects()
    {
        await _service.SetAsync("Alpha", [Monday, Monday.AddDays(1)], TimeSpan.FromHours(7));
        await _service.SetAsync("Beta", [Monday.AddDays(2)], TimeSpan.FromHours(7));
        await _vm.LoadAsync();

        Assert.True(_vm.IsDayView);
        Assert.Equal(5, _vm.Columns.Count);
        Assert.True(_vm.Columns[2].IsCurrent);
        Assert.Equal(["Alpha", "Beta"], _vm.Rows.Select(r => r.Project));
        Assert.Equal([true, true, false, false, false], _vm.Rows[0].Cells.Select(c => c.HasPlan));
        Assert.Equal([false, false, true, false, false], _vm.Rows[1].Cells.Select(c => c.HasPlan));
    }

    [Fact]
    public async Task Week_view_recalls_the_planned_days()
    {
        await _service.SetAsync("Alpha", [Monday.AddDays(7), Monday.AddDays(10)], TimeSpan.FromHours(7));
        await _vm.LoadAsync();
        _vm.ShowWeeksCommand.Execute(null);
        await _vm.LoadAsync();

        Assert.Equal(WorkloadViewModel.WeekCount, _vm.Columns.Count);
        Assert.Equal("S48", _vm.Columns[0].Title);
        var cell = _vm.Rows.Single().Cells[1];
        Assert.Equal("14 h", cell.Text);
        Assert.Equal(2, cell.Days.Split(" · ").Length);
    }

    [Fact]
    public async Task Focus_lists_today_and_this_week()
    {
        await _service.SetAsync("Alpha", [Monday, Monday.AddDays(2)], TimeSpan.FromHours(5));
        await _service.SetAsync("Beta", [Monday.AddDays(1)], TimeSpan.FromHours(4));
        await _entries.AddAsync(new TimeEntry { Date = Monday.AddDays(2), Duration = TimeSpan.FromHours(2), Project = "Alpha", WorkItemLabel = "Dev" }, null);
        await _entries.AddAsync(new TimeEntry { Date = Monday.AddDays(1), Duration = TimeSpan.FromHours(5), Project = "Beta", WorkItemLabel = "Run" }, null);
        await _vm.LoadAsync();

        var today = Assert.Single(_vm.TodayFocus);
        Assert.Equal("Alpha", today.Project);
        Assert.Equal("reste 3 h", today.Remaining);

        Assert.Equal(["Alpha", "Beta"], _vm.WeekFocus.Select(f => f.Project));
        Assert.Equal("reste 8 h", _vm.WeekFocus[0].Remaining);
        Assert.True(_vm.WeekFocus[1].IsOver);
        Assert.Contains("3 jour(s) ouvré(s)", _vm.WeekSummary); // mercredi, jeudi, vendredi
    }

    [Fact]
    public async Task Form_plans_checked_days_and_repeats()
    {
        await _vm.LoadAsync();
        _vm.Project = "Alpha";
        _vm.FormWeek = new DateTime(2026, 12, 2);
        Day(DayOfWeek.Monday).IsChecked = true;
        Day(DayOfWeek.Thursday).IsChecked = true;
        _vm.Load = "0,5j";
        _vm.RepeatWeeks = 2;
        await _vm.SaveCommand.ExecuteAsync(null);

        Assert.Contains("3 h 30 par jour", _vm.Message);
        var stored = await _db.Store.GetPlannedLoadsAsync(Monday, Monday.AddDays(27));
        Assert.Equal([new DateOnly(2026, 11, 30), new(2026, 12, 3), new(2026, 12, 7), new(2026, 12, 10)], stored.Select(l => l.Date));
        Assert.All(_vm.DayOptions, d => Assert.False(d.IsChecked));
    }

    [Fact]
    public async Task Requires_a_day()
    {
        await _vm.LoadAsync();
        _vm.Project = "Alpha";
        await _vm.SaveCommand.ExecuteAsync(null);
        Assert.Contains("au moins un jour", _vm.Message);

        _vm.Load = "beaucoup";
        Day(DayOfWeek.Monday).IsChecked = true;
        await _vm.SaveCommand.ExecuteAsync(null);
        Assert.Contains("Charge invalide", _vm.Message);
    }

    [Fact]
    public async Task Editing_a_week_cell_moves_days()
    {
        await _service.SetAsync("Alpha", [Monday, Monday.AddDays(1)], TimeSpan.FromHours(7));
        _vm.ShowWeeksCommand.Execute(null);
        await _vm.LoadAsync();

        await _vm.EditCellCommand.ExecuteAsync(_vm.Rows.Single().Cells[0]);
        Assert.True(_vm.CanDelete);
        Assert.Equal("7h", _vm.Load);
        Assert.Equal([true, true, false, false, false, false, false], _vm.DayOptions.Select(d => d.IsChecked));

        Day(DayOfWeek.Tuesday).IsChecked = false;
        Day(DayOfWeek.Friday).IsChecked = true;
        await _vm.SaveCommand.ExecuteAsync(null);

        var stored = await _db.Store.GetPlannedLoadsAsync(Monday, Monday.AddDays(6));
        Assert.Equal([Monday, Monday.AddDays(4)], stored.Select(l => l.Date));
    }

    [Fact]
    public async Task Editing_a_day_cell_and_deleting_it()
    {
        await _service.SetAsync("Alpha", [Monday, Monday.AddDays(1)], TimeSpan.FromHours(7));
        await _vm.LoadAsync();

        await _vm.EditCellCommand.ExecuteAsync(_vm.Rows.Single().Cells[1]);
        Assert.Equal([false, true, false, false, false, false, false], _vm.DayOptions.Select(d => d.IsChecked));
        await _vm.DeleteCommand.ExecuteAsync(null);

        var stored = await _db.Store.GetPlannedLoadsAsync(Monday, Monday.AddDays(6));
        Assert.Equal([Monday], stored.Select(l => l.Date));
    }

    [Fact]
    public async Task Saves_capacity_and_navigates()
    {
        await _vm.LoadAsync();
        _vm.Capacity = "7,5";
        await _vm.SaveCapacityCommand.ExecuteAsync(null);
        Assert.Equal(7.5, (await _db.Store.GetSettingsAsync()).DailyCapacityHours);

        _vm.NextWeeksCommand.Execute(null);
        Assert.Equal(new DateTime(2026, 11, 30), _vm.FirstWeek);
        _vm.GoThisWeekCommand.Execute(null);
        Assert.Equal(new DateTime(2026, 11, 23), _vm.FirstWeek);
    }
}
