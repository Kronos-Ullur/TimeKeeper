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
    public async Task Modify_moves_local_entry_to_remote_ticket_and_changes_duration()
    {
        var service = new TimeEntryService(Store, Store, _clock);
        var entry = await service.AddAsync(new TimeEntry
        {
            Date = new(2026, 11, 25), Start = new DateTime(2026, 11, 25, 14, 0, 0), Duration = TimeSpan.FromHours(1),
            WorkItemLabel = "Veille", Project = "Sans projet", Comment = "Veille",
        }, null);

        await service.ModifyAsync(entry.Id, new(2026, 11, 24), TimeSpan.FromMinutes(90), "dev", await RemoteItemAsync());

        var saved = (await Store.GetEntryAsync(entry.Id))!;
        Assert.Equal(TimeSpan.FromMinutes(90), saved.Duration);
        Assert.Equal(new DateOnly(2026, 11, 24), saved.Date);
        Assert.Equal(new DateTime(2026, 11, 24, 14, 0, 0), saved.Start);
        Assert.Equal("ABC-1 · Login", saved.WorkItemLabel);
        Assert.Equal("Alpha", saved.Project);
        Assert.Equal(_jira.Id, saved.ConnectorId);
        Assert.Equal(SyncStatus.Pending, saved.SyncStatus);
    }

    [Fact]
    public async Task Modify_without_ticket_makes_entry_local_and_clears_failure()
    {
        var service = new TimeEntryService(Store, Store, _clock);
        var entry = await service.AddAsync(new TimeEntry { Date = new(2026, 11, 25), Duration = TimeSpan.FromHours(1) }, await RemoteItemAsync());
        entry.SyncStatus = SyncStatus.Failed;
        entry.SyncError = "404";
        await Store.SaveEntryAsync(entry);

        await service.ModifyAsync(entry.Id, entry.Date, entry.Duration, "Réunion interne", null);

        var saved = (await Store.GetEntryAsync(entry.Id))!;
        Assert.Null(saved.WorkItemKey);
        Assert.Equal("Réunion interne", saved.WorkItemLabel);
        Assert.Equal(ConnectorConfig.LocalId, saved.ConnectorId);
        Assert.Equal(SyncStatus.LocalOnly, saved.SyncStatus);
        Assert.Null(saved.SyncError);
    }

    private SyncService Sync => new(Store, Store, Store, new FakeConnectorFactory(_connector), _clock);

    /// <summary>Saisie de 1 h sur ABC-1, déjà envoyée (worklog « wl-1 »).</summary>
    private async Task<(TimeEntryService Service, TimeEntry Entry, WorkItem Item)> SentEntryAsync()
    {
        var service = new TimeEntryService(Store, Store, _clock);
        var item = await RemoteItemAsync();
        var entry = await service.AddAsync(new TimeEntry { Date = new(2026, 11, 25), Duration = TimeSpan.FromHours(1), Comment = "dev" }, item);
        await Sync.SyncPendingAsync(CancellationToken.None);
        return (service, (await Store.GetEntryAsync(entry.Id))!, item);
    }

    [Fact]
    public async Task Correcting_a_sent_entry_updates_the_remote_worklog()
    {
        var (service, entry, item) = await SentEntryAsync();
        Assert.Equal(SyncStatus.Synced, entry.SyncStatus);
        Assert.Equal("wl-1", entry.Sent!.RemoteId);

        await service.ModifyAsync(entry.Id, entry.Date, TimeSpan.FromMinutes(90), "dev", item);
        Assert.Equal(SyncStatus.Pending, (await Store.GetEntryAsync(entry.Id))!.SyncStatus);

        var result = await Sync.SyncPendingAsync(CancellationToken.None);

        Assert.Equal(1, result.Synced);
        var (sent, updated) = Assert.Single(_connector.Updated);
        Assert.Equal((TimeSpan.FromHours(1), "wl-1"), (sent.Duration, sent.RemoteId));
        Assert.Equal(TimeSpan.FromMinutes(90), updated.Duration);
        Assert.Single(_connector.Logged); // pas de second worklog
        var saved = (await Store.GetEntryAsync(entry.Id))!;
        Assert.Equal(SyncStatus.Synced, saved.SyncStatus);
        Assert.Equal(TimeSpan.FromMinutes(90), saved.Sent!.Duration);
    }

    [Fact]
    public async Task Moving_a_sent_entry_to_another_ticket_removes_then_logs()
    {
        var (service, entry, _) = await SentEntryAsync();
        var other = new WorkItem { ConnectorId = _jira.Id, ExternalId = "ABC-2", Title = "Export", Project = "Alpha" };
        await Store.SaveWorkItemsAsync([other]);

        await service.ModifyAsync(entry.Id, entry.Date, entry.Duration, "dev", other);
        await Sync.SyncPendingAsync(CancellationToken.None);

        Assert.Equal("ABC-1", Assert.Single(_connector.Deleted).ExternalId);
        Assert.Equal(["ABC-1", "ABC-2"], _connector.Logged.Select(l => l.Id));
        var saved = (await Store.GetEntryAsync(entry.Id))!;
        Assert.Equal(("ABC-2", "wl-2", SyncStatus.Synced), (saved.Sent!.ExternalId, saved.RemoteId, saved.SyncStatus));
    }

    [Fact]
    public async Task Moving_a_sent_entry_to_a_local_activity_removes_remote_time()
    {
        var (service, entry, _) = await SentEntryAsync();

        await service.ModifyAsync(entry.Id, entry.Date, entry.Duration, "Veille", null);
        await Sync.SyncPendingAsync(CancellationToken.None);

        Assert.Single(_connector.Deleted);
        var saved = (await Store.GetEntryAsync(entry.Id))!;
        Assert.Equal(SyncStatus.LocalOnly, saved.SyncStatus);
        Assert.Null(saved.Sent);
    }

    [Fact]
    public async Task Deleting_a_sent_entry_hides_it_until_removed_remotely()
    {
        var (service, entry, _) = await SentEntryAsync();
        _connector.OnDelete = _ => throw new ConnectorUnavailableException("pas de réseau");

        await service.DeleteAsync(entry.Id);

        Assert.Empty(await Store.GetEntriesAsync(entry.Date, entry.Date));
        await Sync.SyncPendingAsync(CancellationToken.None);
        Assert.True((await Store.GetEntryAsync(entry.Id))!.IsDeleted); // toujours en attente

        _connector.OnDelete = null;
        await Sync.SyncPendingAsync(CancellationToken.None);
        Assert.Null(await Store.GetEntryAsync(entry.Id));
        Assert.Equal("wl-1", Assert.Single(_connector.Deleted).RemoteId);
    }

    [Fact]
    public async Task Reverting_a_pending_correction_needs_no_remote_call()
    {
        var (service, entry, item) = await SentEntryAsync();

        await service.ModifyAsync(entry.Id, entry.Date, TimeSpan.FromHours(3), "dev", item);
        await service.ModifyAsync(entry.Id, entry.Date, TimeSpan.FromHours(1), "dev", item);

        Assert.Equal(SyncStatus.Synced, (await Store.GetEntryAsync(entry.Id))!.SyncStatus);
    }

    [Fact]
    public async Task Every_change_is_kept_in_the_entry_history()
    {
        var (service, entry, item) = await SentEntryAsync();
        _clock.Advance(TimeSpan.FromMinutes(5));
        await service.ModifyAsync(entry.Id, new(2026, 11, 24), TimeSpan.FromMinutes(90), "revue", item);
        await Sync.SyncPendingAsync(CancellationToken.None);
        await service.DeleteAsync(entry.Id);
        await Sync.SyncPendingAsync(CancellationToken.None);

        var history = await service.GetHistoryAsync(entry.Id);

        Assert.Equal(
            [EntryChangeKind.Created, EntryChangeKind.Sent, EntryChangeKind.Modified, EntryChangeKind.RemoteUpdated,
             EntryChangeKind.Deleted, EntryChangeKind.RemoteDeleted],
            history.Select(h => h.Kind));
        var modified = history[2].Description;
        Assert.Contains("Durée : 1 h → 1 h 30", modified);
        Assert.Contains("Date : 25/11/2026 → 24/11/2026", modified);
        Assert.Contains("Commentaire : « dev » → « revue »", modified);
        Assert.Equal(_clock.Now, history[2].At);
    }

    [Fact]
    public async Task Rejected_correction_is_marked_failed_and_logged()
    {
        var (service, entry, _) = await SentEntryAsync();
        _connector.OnDelete = _ => throw new ConnectorException("Worklog verrouillé");

        await service.ModifyAsync(entry.Id, entry.Date, entry.Duration, "x", null);
        var result = await Sync.SyncPendingAsync(CancellationToken.None);

        Assert.Equal(1, result.Failed);
        var saved = (await Store.GetEntryAsync(entry.Id))!;
        Assert.Equal((SyncStatus.Failed, "Worklog verrouillé"), (saved.SyncStatus, saved.SyncError));
        Assert.NotNull(saved.Sent); // toujours présent dans Jira
        Assert.Equal(EntryChangeKind.SyncFailed, (await service.GetHistoryAsync(entry.Id)).Last().Kind);
    }

    [Fact]
    public async Task Entries_synced_before_upgrade_can_still_be_corrected()
    {
        var service = new TimeEntryService(Store, Store, _clock);
        var item = await RemoteItemAsync();
        var entry = await service.AddAsync(new TimeEntry { Date = new(2026, 11, 25), Duration = TimeSpan.FromHours(1) }, item);
        entry.SyncStatus = SyncStatus.Synced; // ancienne version : statut et référence, sans instantané
        entry.RemoteId = "wl-9";
        await Store.SaveEntryAsync(entry);

        await service.ModifyAsync(entry.Id, entry.Date, TimeSpan.FromHours(2), "", item);
        await Sync.SyncPendingAsync(CancellationToken.None);

        Assert.Equal("wl-9", Assert.Single(_connector.Updated).Sent.RemoteId);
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
    public async Task Refresh_stops_offering_tickets_no_longer_assigned_but_keeps_them_for_entries()
    {
        var closed = await RemoteItemAsync(); // ABC-1 en cache, désormais clos
        var local = await new WorkItemService(Store, Store, new FakeConnectorFactory(_connector), _clock)
            .CreateAsync(ConnectorConfig.LocalId, "Veille", null, CancellationToken.None);
        _connector.OffersOnlyAssigned = true;
        _connector.Assigned.Add(new RemoteWorkItem("ABC-7", "Corriger l'export", "Alpha", "En cours", "u"));

        await new SyncService(Store, Store, Store, new FakeConnectorFactory(_connector), _clock).RefreshWorkItemsAsync(CancellationToken.None);

        var offered = (await Store.SearchWorkItemsAsync(null)).Select(w => w.ExternalId).ToList();
        Assert.Contains("ABC-7", offered);
        Assert.Contains(local.ExternalId, offered); // autres connecteurs non concernés
        Assert.DoesNotContain("ABC-1", offered);
        Assert.Empty(await Store.SearchWorkItemsAsync("Login"));
        Assert.NotNull(await Store.GetWorkItemAsync(closed.Key)); // toujours utilisable pour corriger une saisie

        _connector.Assigned.Add(new RemoteWorkItem("ABC-1", "Login", "Alpha", "Rouvert", "u"));
        await new SyncService(Store, Store, Store, new FakeConnectorFactory(_connector), _clock).RefreshWorkItemsAsync(CancellationToken.None);
        Assert.Single(await Store.SearchWorkItemsAsync("Login")); // rouvert : de nouveau proposé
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

    private async Task<(MeetingService Service, DetectedMeeting Meeting)> AssignedMeetingAsync(WorkItem? item)
    {
        var service = new MeetingService(Store, new TimeEntryService(Store, Store, _clock), null);
        var meeting = await service.RecordAsync(new DetectedMeeting
        {
            Start = new DateTime(2026, 11, 25, 10, 0, 0), End = new DateTime(2026, 11, 25, 10, 30, 0), Title = "Daily",
        });
        await service.AssignAsync(meeting, item);
        return (service, meeting);
    }

    private async Task<MeetingService> RefocusServiceAsync(int refocusMinutes)
    {
        var settings = await Store.GetSettingsAsync();
        settings.RefocusMinutes = refocusMinutes;
        await Store.SaveSettingsAsync(settings);
        return new MeetingService(Store, new TimeEntryService(Store, Store, _clock), null, Store);
    }

    private async Task<DetectedMeeting> ShortCallAsync(MeetingService service) => await service.RecordAsync(new DetectedMeeting
    {
        Start = new DateTime(2026, 11, 25, 10, 0, 0), End = new DateTime(2026, 11, 25, 10, 0, 30), Title = "Appel",
    });

    [Fact]
    public async Task Refocus_time_is_added_to_a_short_call()
    {
        var service = await RefocusServiceAsync(5);
        var meeting = await ShortCallAsync(service);

        var entry = await service.AssignAsync(meeting, null);

        Assert.Equal(TimeSpan.FromSeconds(330), entry.Duration); // 30 s + 5 min
        Assert.Equal("5 min 30 s", DurationParser.Format(entry.Duration));
        Assert.Equal(TimeSpan.FromMinutes(5), (await Store.GetMeetingsAsync(new(2026, 11, 25), new(2026, 11, 25))).Single().Refocus);
    }

    [Fact]
    public async Task Refocus_time_can_be_changed_per_meeting_and_kept_on_reassignment()
    {
        var service = await RefocusServiceAsync(5);
        var meeting = await ShortCallAsync(service);

        await service.UpdateAsync(meeting, "Appel", meeting.Duration, TimeSpan.FromMinutes(10));
        var entry = await service.AssignAsync(meeting, null);
        Assert.Equal(TimeSpan.FromSeconds(630), entry.Duration);

        // Le paramètre change ensuite : la réunion déjà imputée garde son temps de reprise.
        await RefocusServiceAsync(2);
        entry = await service.ReassignAsync(meeting, await RemoteItemAsync(), "Appel", TimeSpan.FromMinutes(1));
        Assert.Equal(TimeSpan.FromMinutes(11), entry.Duration);

        entry = await service.ReassignAsync(meeting, null, "Appel", TimeSpan.FromMinutes(1), TimeSpan.Zero);
        Assert.Equal(TimeSpan.FromMinutes(1), entry.Duration);
    }

    [Fact]
    public async Task No_refocus_keeps_a_one_minute_minimum()
    {
        var service = await RefocusServiceAsync(0);
        var entry = await service.AssignAsync(await ShortCallAsync(service), null);
        Assert.Equal(TimeSpan.FromMinutes(1), entry.Duration);
    }

    [Fact]
    public async Task Assigned_meeting_can_move_to_another_ticket_with_new_duration()
    {
        var (service, meeting) = await AssignedMeetingAsync(null);
        var item = await RemoteItemAsync();

        var entry = await service.ReassignAsync(meeting, item, "Daily équipe", TimeSpan.FromMinutes(45));

        Assert.Equal(meeting.TimeEntryId, entry.Id);
        var saved = (await Store.GetEntryAsync(entry.Id))!;
        Assert.Equal((TimeSpan.FromMinutes(45), "ABC-1 · Login", SyncStatus.Pending), (saved.Duration, saved.WorkItemLabel, saved.SyncStatus));
        Assert.Equal("Réunion : Daily équipe", saved.Comment);
        var stored = (await Store.GetMeetingsAsync(new(2026, 11, 25), new(2026, 11, 25))).Single();
        Assert.Equal(("Daily équipe", TimeSpan.FromMinutes(45)), (stored.Title, stored.Duration));
        Assert.Contains(await Store.GetEntryChangesAsync(entry.Id), c => c.Kind == EntryChangeKind.Modified);
    }

    [Fact]
    public async Task Reassigning_a_meeting_whose_entry_was_deleted_assigns_again()
    {
        var (service, meeting) = await AssignedMeetingAsync(null);
        var entries = new TimeEntryService(Store, Store, _clock);
        await entries.DeleteAsync(meeting.TimeEntryId!.Value);

        var entry = await service.ReassignAsync(meeting, null, "Daily", TimeSpan.FromMinutes(30));

        Assert.Equal(entry.Id, meeting.TimeEntryId);
        Assert.Single(await Store.GetEntriesAsync(new(2026, 11, 25), new(2026, 11, 25)));
    }

    [Fact]
    public async Task Unassigning_deletes_the_entry_and_restoring_brings_ignored_back()
    {
        var (service, meeting) = await AssignedMeetingAsync(null);

        await service.UnassignAsync(meeting);

        Assert.Empty(await Store.GetEntriesAsync(new(2026, 11, 25), new(2026, 11, 25)));
        Assert.Equal((MeetingStatus.New, (Guid?)null), (meeting.Status, meeting.TimeEntryId));

        await service.IgnoreAsync(meeting);
        await service.RestoreAsync(meeting);
        Assert.Equal(MeetingStatus.New, (await Store.GetMeetingsAsync(new(2026, 11, 25), new(2026, 11, 25))).Single().Status);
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
        public Task<string> UpdateTimeAsync(SentTime sent, TimeEntry entry, CancellationToken ct) => throw new ConnectorUnavailableException("off");
        public Task DeleteTimeAsync(SentTime sent, CancellationToken ct) => throw new ConnectorUnavailableException("off");
        public Task<RemoteWorkItem> CreateWorkItemAsync(string title, string? description, CancellationToken ct) => throw new ConnectorUnavailableException("off");
    }

    private sealed class FakeCalendar(CalendarEvent? evt) : ICalendarReader
    {
        public Task<CalendarEvent?> FindOverlappingAsync(DateTime start, DateTime end, CancellationToken ct) => Task.FromResult(evt);
    }
}
