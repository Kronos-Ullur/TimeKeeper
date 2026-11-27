using System.Windows.Threading;
using Kronos.App.ViewModels;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;
using Kronos.Core.Services;
using Kronos.Infrastructure.Graph;
using Kronos.Infrastructure.Teams;
using Microsoft.Win32;

namespace Kronos.App.Shell;

/// <summary>
/// Boucle de fond : détection des appels Teams, rappels réguliers, alertes, synchronisation
/// et surveillance du verrouillage de session.
/// </summary>
public sealed class BackgroundAgent : IDisposable
{
    private static readonly TimeSpan SyncInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan CallHistoryInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan CallHistoryFirstLookback = TimeSpan.FromDays(3);

    private readonly IKronosStore _store;
    private readonly TimerService _timer;
    private readonly SyncService _sync;
    private readonly MeetingTracker _tracker;
    private readonly HybridMeetingDetector _detector;
    private readonly ICallHistorySource _history;
    private readonly MeetingService _meetings;
    private readonly INotifier _notifier;
    private readonly IClock _clock;
    private readonly MainViewModel _vm;
    private readonly DispatcherTimer _loop;
    private readonly DispatcherTimer _second;

    private bool _busy;
    private bool _syncRequested = true;
    private DateTime _lastReminder;
    private DateTime _lastMinute = DateTime.MinValue;
    private DateTime _lastSync = DateTime.MinValue;
    private DateTime _lastRefresh = DateTime.MinValue;
    private DateTime _lastCallHistory = DateTime.MinValue;
    private bool _graphSessionWarned;
    private DateTime? _lockedAt;
    private RunningTimer? _pausedForCall;

    public BackgroundAgent(IKronosStore store, TimerService timer, SyncService sync, TimeEntryService entries,
        MeetingTracker tracker, HybridMeetingDetector detector, ICallHistorySource history, MeetingService meetings,
        INotifier notifier, IClock clock, MainViewModel vm)
    {
        _store = store;
        _timer = timer;
        _sync = sync;
        _tracker = tracker;
        _detector = detector;
        _history = history;
        _meetings = meetings;
        _notifier = notifier;
        _clock = clock;
        _vm = vm;
        _lastReminder = clock.Now; // premier rappel après un intervalle complet

        entries.EntriesChanged += (_, _) => _syncRequested = true;
        SystemEvents.SessionSwitch += OnSessionSwitch;

        _loop = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _loop.Tick += async (_, _) => await TickAsync();
        _second = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _second.Tick += (_, _) => _vm.Today.Tick();
    }

    public void Start()
    {
        _loop.Start();
        _second.Start();
        _ = TickAsync();
    }

    private async Task TickAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var now = _clock.Now;
            var settings = await _store.GetSettingsAsync();

            if (settings.TeamsDetectionEnabled) await DetectCallsAsync(settings);

            if (now - _lastMinute >= TimeSpan.FromMinutes(1))
            {
                _lastMinute = now;
                CheckReminder(settings, now);
                await CheckAlertsAsync(settings, now);
            }

            if (_syncRequested || now - _lastSync >= SyncInterval)
            {
                _syncRequested = false;
                _lastSync = now;
                await _sync.SyncPendingAsync(CancellationToken.None);
            }

            if (_history.IsAvailable && now - _lastCallHistory >= CallHistoryInterval)
            {
                _lastCallHistory = now;
                await SyncCallHistoryAsync();
            }

            if (now - _lastRefresh >= RefreshInterval)
            {
                _lastRefresh = now;
                await _sync.RefreshWorkItemsAsync(CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError($"Kronos background tick: {ex}");
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task DetectCallsAsync(KronosSettings settings)
    {
        CallSnapshot snapshot;
        try { snapshot = await _detector.ProbeAsync(CancellationToken.None); }
        catch { return; }

        _vm.Meetings.DetectionMode = _detector.Mode;
        _vm.Meetings.IsDegraded = !_detector.UsingGraph;

        var wasInCall = _tracker.InCall;
        var meeting = _tracker.Update(snapshot, TimeSpan.FromMinutes(settings.MinMeetingMinutes));

        if (!wasInCall && _tracker.InCall)
        {
            _vm.Meetings.DetectionStatus = $"En appel depuis {_tracker.CallStart:HH:mm}{(snapshot.Title is null ? "" : $" — {snapshot.Title}")}";
            if (settings.PauseTimerDuringCalls && _timer.Current is { } running)
            {
                _pausedForCall = running;
                await _timer.StopAsync(_tracker.CallStart);
                _notifier.Notify("Appel Teams détecté",
                    $"Chronomètre « {running.Label} » mis en pause pendant l'appel. Il reprendra ensuite.", NotificationTarget.Meetings);
            }
        }
        else if (wasInCall && !_tracker.InCall)
        {
            _vm.Meetings.DetectionStatus = "Détection active — pas d'appel en cours";
            if (meeting is not null)
            {
                var saved = await _meetings.RecordAsync(meeting);
                _notifier.Notify("Appel terminé — à imputer",
                    $"{saved.Title} ({DurationParser.Format(saved.Duration)}). Cliquez pour l'associer à un ticket.",
                    NotificationTarget.Meetings);
            }
            if (_pausedForCall is { } paused)
            {
                _pausedForCall = null;
                var item = paused.WorkItemKey is null ? null : await _store.GetWorkItemAsync(paused.WorkItemKey);
                await _timer.StartAsync(item, paused.Comment);
            }
        }
        else if (!_tracker.InCall && string.IsNullOrEmpty(_vm.Meetings.DetectionStatus))
        {
            _vm.Meetings.DetectionStatus = "Détection active — pas d'appel en cours";
        }
    }

    /// <summary>Historique Graph : durée exacte, participants, et appels manqués pendant que Kronos était fermé.</summary>
    private async Task SyncCallHistoryAsync()
    {
        var settings = await _store.GetSettingsAsync();
        var since = (settings.Graph.LastCallSync ?? _clock.Now - CallHistoryFirstLookback) - TimeSpan.FromMinutes(15);
        try
        {
            var calls = await _history.GetCallsAsync(since, CancellationToken.None);
            var added = await _meetings.ReconcileAsync(calls);

            settings = await _store.GetSettingsAsync(); // relire : ne pas écraser le chronomètre
            settings.Graph.LastCallSync = _clock.Now;
            await _store.SaveSettingsAsync(settings);
            _graphSessionWarned = false;

            if (added > 0)
                _notifier.Notify("Appels Teams retrouvés",
                    $"{added} appel(s) ou réunion(s) récupérés depuis Microsoft 365, à imputer.", NotificationTarget.Meetings);
        }
        catch (GraphAuthRequiredException ex) when (!_graphSessionWarned)
        {
            _graphSessionWarned = true;
            _notifier.Notify("Microsoft 365 — reconnexion nécessaire", $"{ex.Message} Mode dégradé en attendant.", NotificationTarget.Meetings);
        }
        catch (GraphException)
        {
            // Hors ligne / permission refusée : le mode dégradé couvre la détection, on réessaiera.
        }
    }

    /// <summary>À appeler après un changement de configuration Microsoft 365.</summary>
    public void RequestCallHistorySync() => _lastCallHistory = DateTime.MinValue;

    private void CheckReminder(KronosSettings settings, DateTime now)
    {
        if (!ReminderPolicy.ShouldRemind(settings, now, _lastReminder, _tracker.InCall)) return;
        _lastReminder = now;
        var (title, message) = ReminderPolicy.BuildMessage(_timer.Current, _timer.Elapsed);
        _notifier.Notify(title, message);
    }

    private async Task CheckAlertsAsync(KronosSettings settings, DateTime now)
    {
        var today = DateOnly.FromDateTime(now);
        var from = ReportService.StartOfWeek(today);
        if (AlertEvaluator.PreviousWorkingDay(settings, today) is { } prev && prev < from) from = prev;
        var entries = await _store.GetEntriesAsync(from, today);

        foreach (var alert in AlertEvaluator.Evaluate(settings, entries, now))
        {
            if (await _store.WasAlertSentAsync(alert.RuleId, alert.ForDate)) continue;
            await _store.MarkAlertSentAsync(alert.RuleId, alert.ForDate);
            _notifier.Notify("Kronos — saisie des temps", alert.Message,
                alert.Kind == AlertKind.NoTimeYesterday ? NotificationTarget.History : NotificationTarget.Today);
        }
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
        {
            _lockedAt = _clock.Now;
        }
        else if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect
                 && _lockedAt is { } locked)
        {
            _lockedAt = null;
            var now = _clock.Now;
            TodayViewModel.OnUi(async () =>
            {
                var settings = await _store.GetSettingsAsync();
                if (!_timer.IsRunning || now - locked < TimeSpan.FromMinutes(settings.IdleWarningMinutes)) return;
                _vm.Today.ReportIdle(locked, now);
                _notifier.Notify("Bon retour !",
                    $"Absent {DurationParser.Format(now - locked)}, le chronomètre a continué. Cliquez pour corriger.");
            });
        }
    }

    public void Dispose()
    {
        _loop.Stop();
        _second.Stop();
        SystemEvents.SessionSwitch -= OnSessionSwitch;
    }
}
