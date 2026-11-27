using Kronos.Core.Abstractions;
using Kronos.Core.Models;
using Kronos.Core.Services;

namespace Kronos.Tests;

public sealed class ServiceTests : IDisposable
{
    private readonly TempStore _db = new();
    private readonly FakeClock _clock = new(new DateTime(2026, 11, 25, 9, 0, 0));
    private readonly FakeConnector _connector = new();
    private readonly ConnectorConfig _jira = new() { Name = "Jira", Type = "jira", BaseUrl = "https://x.atlassian.net", UserName = "a@b.c", Secret = "s" };

    private Kronos.Infrastructure.Persistence.SqliteKronosStore Store => _db.Store;
    public void Dispose() => _db.Dispose();

    private async Task<WorkItem> RemoteItemAsync()
    {
        await Store.SaveConnectorAsync(_jira);
        var item = new WorkItem { ConnectorId = _jira.Id, ExternalId = "ABC-1", Title = "Login", Project = "Alpha" };
        await Store.SaveWorkItemsAsync([item]);
        return item;
    }

    [Fact]
    public async Task Entry_on_remote_ticket_is_pending_and_local_entry_is_local_only()
    {
        var service = new TimeEntryService(Store, Store, _clock);
        var remote = await service.AddAsync(new TimeEntry { Date = new(2026, 11, 25), Duration = TimeSpan.FromHours(1) }, await RemoteItemAsync());
        var local = await service.AddAsync(new TimeEntry { Date = new(2026, 11, 25), Duration = TimeSpan.FromHours(1), WorkItemLabel = "Veille" }, null);

        Assert.Equal(SyncStatus.Pending, remote.SyncStatus);
        Assert.Equal("ABC-1 · Login", remote.WorkItemLabel);
        Assert.Equal("Alpha", remote.Project);
        Assert.Equal(SyncStatus.LocalOnly, local.SyncStatus);
        Assert.Equal(2, (await Store.GetEntriesAsync(new(2026, 11, 25), new(2026, 11, 25))).Count);
    }

    [Fact]
    public async Task Synced_entry_cannot_change_duration()
    {
        var service = new TimeEntryService(Store, Store, _clock);
        var entry = await service.AddAsync(new TimeEntry { Date = new(2026, 11, 25), Duration = TimeSpan.FromHours(1) }, await RemoteItemAsync());
        entry.SyncStatus = SyncStatus.Synced;
        await Store.SaveEntryAsync(entry);

        entry.Duration = TimeSpan.FromHours(2);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateAsync(entry));
    }

    [Fact]
    public async Task Timer_survives_restart_and_creates_entry_on_stop()
    {
        var item = await RemoteItemAsync();
        var entries = new TimeEntryService(Store, Store, _clock);
        await new TimerService(Store, Store, entries, _clock).StartAsync(item, "dev");

        _clock.Advance(TimeSpan.FromMinutes(95));
        var restarted = new TimerService(Store, Store, entries, _clock); // nouvelle instance = redémarrage
        await restarted.LoadAsync();
        Assert.True(restarted.IsRunning);

        var entry = await restarted.StopAsync();

        Assert.NotNull(entry);
        Assert.Equal(TimeSpan.FromMinutes(95), entry.Duration);
        Assert.Equal(EntrySource.Timer, entry.Source);
        Assert.Equal(item.Key, entry.WorkItemKey);
        Assert.Null(await Store.GetRunningTimerAsync());
    }

    [Fact]
    public async Task Starting_a_new_timer_closes_the_previous_one()
    {
        var timer = new TimerService(Store, Store, new TimeEntryService(Store, Store, _clock), _clock);
        await timer.StartAsync(null, "Revue de code");
        _clock.Advance(TimeSpan.FromMinutes(30));
        var previous = await timer.StartAsync(null, "Réunion");

        Assert.NotNull(previous);
        Assert.Equal("Revue de code", previous.WorkItemLabel);
        Assert.Equal("Réunion", timer.Current!.Label);
    }

    [Fact]
    public async Task Timer_under_one_minute_creates_nothing()
    {
        var timer = new TimerService(Store, Store, new TimeEntryService(Store, Store, _clock), _clock);
        await timer.StartAsync(null, "x");
        _clock.Advance(TimeSpan.FromSeconds(20));
        Assert.Null(await timer.StopAsync());
    }

    [Fact]
    public async Task Sync_sends_pending_entries()
    {
        var entries = new TimeEntryService(Store, Store, _clock);
        await entries.AddAsync(new TimeEntry { Date = new(2026, 11, 25), Duration = TimeSpan.FromHours(1) }, await RemoteItemAsync());

        var result = await new SyncService(Store, Store, Store, new FakeConnectorFactory(_connector), _clock).SyncPendingAsync(CancellationToken.None);

        Assert.Equal(1, result.Synced);
        Assert.Equal("ABC-1", _connector.Logged.Single().Id);
        var saved = (await Store.GetEntriesBySyncStatusAsync(SyncStatus.Synced)).Single();
        Assert.Equal("wl-1", saved.RemoteId);
    }

    [Fact]
    public async Task Offline_keeps_entries_pending_for_later()
    {
        var entries = new TimeEntryService(Store, Store, _clock);
        await entries.AddAsync(new TimeEntry { Date = new(2026, 11, 25), Duration = TimeSpan.FromHours(1) }, await RemoteItemAsync());
        _connector.OnLog = (_, _) => throw new ConnectorUnavailableException("pas de réseau");
        var sync = new SyncService(Store, Store, Store, new FakeConnectorFactory(_connector), _clock);

        var result = await sync.SyncPendingAsync(CancellationToken.None);

        Assert.True(result.Offline);
        Assert.True(sync.IsOffline);
        Assert.Equal(1, result.StillPending);

        _connector.OnLog = null; // retour du réseau
        result = await sync.SyncPendingAsync(CancellationToken.None);
        Assert.Equal(1, result.Synced);
        Assert.False(sync.IsOffline);
    }

    [Fact]
    public async Task Rejected_entry_is_marked_failed_and_can_be_retried()
    {
        var entries = new TimeEntryService(Store, Store, _clock);
        var entry = await entries.AddAsync(new TimeEntry { Date = new(2026, 11, 25), Duration = TimeSpan.FromHours(1) }, await RemoteItemAsync());
        _connector.OnLog = (_, _) => throw new ConnectorException("Ticket fermé");

        var result = await new SyncService(Store, Store, Store, new FakeConnectorFactory(_connector), _clock).SyncPendingAsync(CancellationToken.None);

        Assert.Equal(1, result.Failed);
        var failed = await Store.GetEntryAsync(entry.Id);
        Assert.Equal(SyncStatus.Failed, failed!.SyncStatus);
        Assert.Equal("Ticket fermé", failed.SyncError);

        await entries.RetryAsync(entry.Id);
        Assert.Equal(SyncStatus.Pending, (await Store.GetEntryAsync(entry.Id))!.SyncStatus);
    }

    [Fact]
    public async Task Refresh_caches_assigned_tickets_for_offline_search()
    {
        await Store.SaveConnectorAsync(_jira);
        _connector.Assigned.Add(new RemoteWorkItem("ABC-7", "Corriger l'export", "Alpha", "En cours", "u"));

        await new SyncService(Store, Store, Store, new FakeConnectorFactory(_connector), _clock).RefreshWorkItemsAsync(CancellationToken.None);

        var found = await Store.SearchWorkItemsAsync("export");
        Assert.Equal("ABC-7", found.Single().ExternalId);
    }

    [Fact]
    public async Task Local_tickets_are_numbered_sequentially()
    {
        var service = new WorkItemService(Store, Store, new FakeConnectorFactory(_connector), _clock);
        var a = await service.CreateAsync(ConnectorConfig.LocalId, "Veille techno", null, CancellationToken.None);
        var b = await service.CreateAsync(ConnectorConfig.LocalId, "Support", null, CancellationToken.None);

        Assert.Equal("LOC-1", a.ExternalId);
        Assert.Equal("LOC-2", b.ExternalId);
        Assert.True(a.IsLocal);
    }

    [Fact]
    public async Task Remote_search_falls_back_to_cache_when_offline()
    {
        var item = await RemoteItemAsync();
        var factory = new ThrowingFactory();
        var service = new WorkItemService(Store, Store, factory, _clock);

        var results = await service.SearchAsync("Login", includeRemote: true, CancellationToken.None);

        Assert.Equal(item.Key, results.Single().Key);
    }

    [Fact]
    public async Task Meeting_is_enriched_from_calendar_and_assigned()
    {
        var calendar = new FakeCalendar(new CalendarEvent("Point Alpha", default, default, ["Marie Dupont", "Paul Martin"]));
        var entries = new TimeEntryService(Store, Store, _clock);
        var service = new MeetingService(Store, entries, calendar);
        var meeting = await service.RecordAsync(new DetectedMeeting
        {
            Start = new DateTime(2026, 11, 25, 10, 0, 0),
            End = new DateTime(2026, 11, 25, 10, 42, 0),
            Title = "Appel Teams",
        });

        Assert.Equal("Point Alpha", meeting.Title);
        Assert.Equal("Marie Dupont, Paul Martin", meeting.Participants);

        var entry = await service.AssignAsync(meeting, await RemoteItemAsync());

        Assert.Equal(TimeSpan.FromMinutes(42), entry.Duration);
        Assert.Equal(EntrySource.Meeting, entry.Source);
        Assert.Contains("Marie Dupont", entry.Comment);
        var stored = (await Store.GetMeetingsAsync(new(2026, 11, 25), new(2026, 11, 25))).Single();
        Assert.Equal(MeetingStatus.Assigned, stored.Status);
        Assert.Equal(entry.Id, stored.TimeEntryId);
    }

    [Fact]
    public async Task Settings_and_alert_log_roundtrip()
    {
        var s = await Store.GetSettingsAsync();
        s.ReminderIntervalMinutes = 45;
        s.WorkingDays = [DayOfWeek.Monday];
        await Store.SaveSettingsAsync(s);
        await Store.SetRunningTimerAsync(new RunningTimer { Label = "x", StartedAt = _clock.Now });

        var reloaded = await Store.GetSettingsAsync();
        Assert.Equal(45, reloaded.ReminderIntervalMinutes);
        Assert.Equal([DayOfWeek.Monday], reloaded.WorkingDays);
        Assert.Equal(_clock.Now, (await Store.GetRunningTimerAsync())!.StartedAt);
        Assert.Equal(3, reloaded.AlertRules.Count);

        var rule = Guid.NewGuid();
        Assert.False(await Store.WasAlertSentAsync(rule, new(2026, 11, 25)));
        await Store.MarkAlertSentAsync(rule, new(2026, 11, 25));
        await Store.MarkAlertSentAsync(rule, new(2026, 11, 25));
        Assert.True(await Store.WasAlertSentAsync(rule, new(2026, 11, 25)));
    }

    private sealed class ThrowingFactory : IConnectorFactory
    {
        public IProjectConnector Create(ConnectorConfig config) => new ThrowingConnector();
    }

    private sealed class ThrowingConnector : IProjectConnector
    {
        public Task<string> TestConnectionAsync(CancellationToken ct) => throw new ConnectorUnavailableException("off");
        public Task<IReadOnlyList<RemoteWorkItem>> FetchAssignedAsync(CancellationToken ct) => throw new ConnectorUnavailableException("off");
        public Task<IReadOnlyList<RemoteWorkItem>> SearchAsync(string text, CancellationToken ct) => throw new ConnectorUnavailableException("off");
        public Task<string> LogTimeAsync(string externalId, TimeEntry entry, CancellationToken ct) => throw new ConnectorUnavailableException("off");
        public Task<RemoteWorkItem> CreateWorkItemAsync(string title, string? description, CancellationToken ct) => throw new ConnectorUnavailableException("off");
    }

    private sealed class FakeCalendar(CalendarEvent? evt) : ICalendarReader
    {
        public Task<CalendarEvent?> FindOverlappingAsync(DateTime start, DateTime end, CancellationToken ct) => Task.FromResult(evt);
    }
}
