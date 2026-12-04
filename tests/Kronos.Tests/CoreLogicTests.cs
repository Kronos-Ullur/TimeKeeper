using Kronos.Core.Abstractions;
using Kronos.Core.Models;
using Kronos.Core.Services;

namespace Kronos.Tests;

public class DurationParserTests
{
    [Theory]
    [InlineData("1h30", 90)]
    [InlineData("1h", 60)]
    [InlineData("45m", 45)]
    [InlineData("45 min", 45)]
    [InlineData("45", 45)]
    [InlineData("1.5", 90)]
    [InlineData("1,5", 90)]
    [InlineData("2:15", 135)]
    [InlineData("2h 15m", 135)]
    [InlineData("0,25", 15)]
    public void Parses_common_formats(string input, int expectedMinutes)
    {
        Assert.True(DurationParser.TryParse(input, out var d));
        Assert.Equal(expectedMinutes, d.TotalMinutes);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("1h70x")]
    [InlineData(null)]
    public void Rejects_invalid_input(string? input) => Assert.False(DurationParser.TryParse(input, out _));

    [Theory]
    [InlineData(45, "45 min")]
    [InlineData(60, "1 h")]
    [InlineData(95, "1 h 35")]
    public void Formats(int minutes, string expected) => Assert.Equal(expected, DurationParser.Format(TimeSpan.FromMinutes(minutes)));

    [Theory]
    [InlineData("30s", 30)]
    [InlineData("5m30s", 330)]
    [InlineData("5 min 30 s", 330)]
    [InlineData("0:05:30", 330)]
    [InlineData("1h 2m 3s", 3723)]
    public void Parses_seconds(string input, int expectedSeconds)
    {
        Assert.True(DurationParser.TryParse(input, out var d));
        Assert.Equal(expectedSeconds, d.TotalSeconds);
    }

    [Fact]
    public void Zero_is_accepted_only_when_allowed()
    {
        Assert.False(DurationParser.TryParse("0", out _));
        Assert.True(DurationParser.TryParse("0", allowZero: true, out var zero));
        Assert.Equal(TimeSpan.Zero, zero);
    }

    [Theory]
    [InlineData(330, "5 min 30 s", "0:05:30")]
    [InlineData(30, "30 s", "0:00:30")]
    [InlineData(3723, "1 h 02 min 03 s", "1:02:03")]
    [InlineData(5400, "1 h 30", "1:30")]
    public void Formats_and_edits_seconds_without_loss(int seconds, string display, string edit)
    {
        var d = TimeSpan.FromSeconds(seconds);
        Assert.Equal(display, DurationParser.Format(d));
        Assert.Equal(edit, DurationParser.ToEditText(d));
        Assert.True(DurationParser.TryParse(edit, out var back));
        Assert.Equal(d, back);
    }
}

public class AlertEvaluatorTests
{
    // Mercredi 25/11/2026
    private static readonly DateTime Wednesday = new(2026, 11, 25, 18, 0, 0);

    private static TimeEntry Entry(DateOnly d, double hours) => new() { Date = d, Duration = TimeSpan.FromHours(hours) };

    private static KronosSettings Settings(params AlertRule[] rules) => new() { AlertRules = [.. rules] };

    [Fact]
    public void No_time_yesterday_triggers_when_previous_working_day_is_empty()
    {
        var s = Settings(new AlertRule { Kind = AlertKind.NoTimeYesterday, NotifyAt = new(9, 0) });
        var alerts = AlertEvaluator.Evaluate(s, [Entry(new(2026, 11, 25), 2)], Wednesday);
        Assert.Single(alerts);
        Assert.Equal(AlertKind.NoTimeYesterday, alerts[0].Kind);
    }

    [Fact]
    public void No_time_yesterday_on_monday_looks_at_friday()
    {
        var s = Settings(new AlertRule { Kind = AlertKind.NoTimeYesterday, NotifyAt = new(9, 0) });
        var monday = new DateTime(2026, 11, 30, 10, 0, 0);
        Assert.Empty(AlertEvaluator.Evaluate(s, [Entry(new(2026, 11, 27), 7)], monday));
        Assert.Single(AlertEvaluator.Evaluate(s, [Entry(new(2026, 11, 29), 7)], monday)); // dimanche ne compte pas
    }

    [Fact]
    public void Rules_are_not_evaluated_before_their_time_or_on_non_working_days()
    {
        var s = Settings(new AlertRule { Kind = AlertKind.DayBelowThreshold, ThresholdHours = 6, NotifyAt = new(17, 30) });
        Assert.Empty(AlertEvaluator.Evaluate(s, [], new DateTime(2026, 11, 25, 17, 0, 0)));
        Assert.Empty(AlertEvaluator.Evaluate(s, [], new DateTime(2026, 11, 28, 18, 0, 0))); // samedi
        Assert.Single(AlertEvaluator.Evaluate(s, [], Wednesday));
    }

    [Fact]
    public void Day_below_threshold_respects_threshold()
    {
        var s = Settings(new AlertRule { Kind = AlertKind.DayBelowThreshold, ThresholdHours = 6, NotifyAt = new(17, 0) });
        var today = DateOnly.FromDateTime(Wednesday);
        Assert.Single(AlertEvaluator.Evaluate(s, [Entry(today, 5.5)], Wednesday));
        Assert.Empty(AlertEvaluator.Evaluate(s, [Entry(today, 4), Entry(today, 2)], Wednesday));
    }

    [Fact]
    public void Week_below_threshold_is_prorated()
    {
        // Mercredi = 3e jour ouvré sur 5 → 35 h × 3/5 = 21 h attendues
        var s = Settings(new AlertRule { Kind = AlertKind.WeekBelowThreshold, ThresholdHours = 35, NotifyAt = new(16, 0) });
        var monday = new DateOnly(2026, 11, 23);
        Assert.Single(AlertEvaluator.Evaluate(s, [Entry(monday, 7), Entry(monday.AddDays(1), 7), Entry(monday.AddDays(2), 6)], Wednesday));
        Assert.Empty(AlertEvaluator.Evaluate(s, [Entry(monday, 7), Entry(monday.AddDays(1), 7), Entry(monday.AddDays(2), 7)], Wednesday));
    }

    [Fact]
    public void Disabled_rules_are_ignored()
    {
        var s = Settings(new AlertRule { Kind = AlertKind.DayBelowThreshold, ThresholdHours = 6, Enabled = false });
        Assert.Empty(AlertEvaluator.Evaluate(s, [], Wednesday));
    }
}

public class ReportServiceTests
{
    [Fact]
    public void Builds_totals_by_day_project_and_ticket()
    {
        var d1 = new DateOnly(2026, 11, 23);
        var entries = new[]
        {
            new TimeEntry { Date = d1, Duration = TimeSpan.FromHours(2), Project = "Alpha", WorkItemLabel = "A-1" },
            new TimeEntry { Date = d1, Duration = TimeSpan.FromHours(1), Project = "Beta", WorkItemLabel = "B-1", Source = EntrySource.Meeting },
            new TimeEntry { Date = d1.AddDays(1), Duration = TimeSpan.FromHours(3), Project = "Alpha", WorkItemLabel = "A-1" },
            new TimeEntry { Date = d1.AddDays(10), Duration = TimeSpan.FromHours(9), Project = "Hors période" },
        };

        var report = ReportService.Build(entries, d1, d1.AddDays(6), new KronosSettings());

        Assert.Equal(TimeSpan.FromHours(6), report.Total);
        Assert.Equal(7, report.ByDay.Count);
        Assert.Equal(TimeSpan.FromHours(3), report.ByDay[0].Total);
        Assert.False(report.ByDay[5].IsWorkingDay); // samedi
        Assert.Equal("Alpha", report.ByProject[0].Label);
        Assert.Equal(5.0 / 6, report.ByProject[0].Share, 3);
        Assert.Equal(TimeSpan.FromHours(5), report.ByWorkItem.Single(w => w.Label == "A-1").Total);
        Assert.Contains(report.BySource, s => s.Label == "Réunions / appels" && s.Total == TimeSpan.FromHours(1));
    }

    [Fact]
    public void Groups_by_source_including_ai()
    {
        var d = new DateOnly(2026, 11, 23);
        var groups = ReportService.BySource(
        [
            new TimeEntry { Date = d, Duration = TimeSpan.FromHours(3), Source = EntrySource.Ai },
            new TimeEntry { Date = d, Duration = TimeSpan.FromHours(1), Source = EntrySource.Manual },
        ]);

        Assert.Equal(["IA / agents", "Saisie manuelle"], groups.Select(g => g.Label));
        Assert.Equal(0.75, groups[0].Share, 3);
    }

    [Fact]
    public void Start_of_week_is_monday()
    {
        Assert.Equal(new DateOnly(2026, 11, 23), ReportService.StartOfWeek(new DateOnly(2026, 11, 29))); // dimanche
        Assert.Equal(new DateOnly(2026, 11, 23), ReportService.StartOfWeek(new DateOnly(2026, 11, 23)));
    }
}

public class ReminderPolicyTests
{
    private readonly KronosSettings _settings = new() { ReminderIntervalMinutes = 60 };
    private static readonly DateTime Wednesday10 = new(2026, 11, 25, 10, 0, 0);

    [Fact]
    public void Reminds_after_interval_during_work_hours()
    {
        Assert.True(ReminderPolicy.ShouldRemind(_settings, Wednesday10, Wednesday10.AddMinutes(-60), false));
        Assert.False(ReminderPolicy.ShouldRemind(_settings, Wednesday10, Wednesday10.AddMinutes(-30), false));
    }

    [Fact]
    public void Never_reminds_outside_hours_in_call_or_when_disabled()
    {
        Assert.False(ReminderPolicy.ShouldRemind(_settings, new DateTime(2026, 11, 25, 19, 0, 0), null, false));
        Assert.False(ReminderPolicy.ShouldRemind(_settings, new DateTime(2026, 11, 28, 10, 0, 0), null, false));
        Assert.False(ReminderPolicy.ShouldRemind(_settings, Wednesday10, null, inCall: true));
        _settings.RemindersEnabled = false;
        Assert.False(ReminderPolicy.ShouldRemind(_settings, Wednesday10, null, false));
    }

    [Fact]
    public void Message_depends_on_timer()
    {
        Assert.Contains("Aucun chronomètre", ReminderPolicy.BuildMessage(null, TimeSpan.Zero).Message);
        var timer = new RunningTimer { Label = "ABC-1 · Login" };
        Assert.Contains("ABC-1", ReminderPolicy.BuildMessage(timer, TimeSpan.FromMinutes(90)).Message);
    }
}

public class MeetingTrackerTests
{
    [Fact]
    public void Emits_meeting_when_call_ends_with_most_frequent_title()
    {
        var clock = new FakeClock(new DateTime(2026, 11, 25, 10, 0, 0));
        var tracker = new MeetingTracker(clock);
        var min = TimeSpan.FromMinutes(5);

        Assert.Null(tracker.Update(new CallSnapshot(true, new DateTime(2026, 11, 25, 9, 58, 0), "Daily"), min));
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Null(tracker.Update(new CallSnapshot(true, null, "Daily"), min));
        Assert.Null(tracker.Update(new CallSnapshot(true, null, "Chat parasite"), min));
        clock.Advance(TimeSpan.FromMinutes(5));

        var meeting = tracker.Update(new CallSnapshot(false, null, null), min);

        Assert.NotNull(meeting);
        Assert.Equal("Daily", meeting.Title);
        Assert.Equal(new DateTime(2026, 11, 25, 9, 58, 0), meeting.Start);
        Assert.Equal(TimeSpan.FromMinutes(17), meeting.Duration);
        Assert.False(tracker.InCall);
    }

    [Fact]
    public void Ignores_short_calls()
    {
        var clock = new FakeClock(new DateTime(2026, 11, 25, 10, 0, 0));
        var tracker = new MeetingTracker(clock);
        tracker.Update(new CallSnapshot(true, null, null), TimeSpan.FromMinutes(5));
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Null(tracker.Update(new CallSnapshot(false, null, null), TimeSpan.FromMinutes(5)));
    }
}

public class TeamsTitleParserTests
{
    [Fact]
    public void Prefers_dedicated_call_window_over_main_window()
    {
        var title = TeamsTitleParser.ExtractCallTitle(["Chat | Marie Dupont | Microsoft Teams", "Point projet Alpha | Microsoft Teams"]);
        Assert.Equal("Point projet Alpha", title);
    }

    [Fact]
    public void Falls_back_to_chat_contact()
    {
        Assert.Equal("Marie Dupont", TeamsTitleParser.ExtractCallTitle(["Chat | Marie Dupont | Microsoft Teams", "Microsoft Teams"]));
    }

    [Fact]
    public void Returns_null_without_usable_title()
    {
        Assert.Null(TeamsTitleParser.ExtractCallTitle(["Microsoft Teams", "Calendrier | Microsoft Teams"]));
    }
}
