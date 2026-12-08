using System.Windows.Threading;
using Kronos.App.Services;
using Kronos.App.ViewModels;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;
using Kronos.Core.Services;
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
    private static readonly TimeSpan AiScanInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan AiLookback = TimeSpan.FromDays(7);

    private readonly ISettingsStore _settings;
    private readonly IRuntimeStateStore _runtime;
    private readonly ITimeEntryRepository _entries;
    private readonly IWorkItemRepository _workItems;
    private readonly IAlertLog _alerts;
    private readonly IUiDispatcher _ui;
    private readonly TimerService _timer;
    private readonly SyncService _sync;
    private readonly MeetingTracker _tracker;
    private readonly IMeetingDetector _detector;
    private readonly IDetectionModeProvider _mode;
    private readonly ICallHistorySource _history;
    private readonly MeetingService _meetings;
    private readonly AiSessionService _ai;
    private readonly DayBalanceService _balance;
    private readonly IAiActivitySource _aiSource;
    private readonly IAiSessionRepository _aiStore;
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
    private DateTime _lastAiScan = DateTime.MinValue;
    private HashSet<Guid>? _aiNotified;

    public BackgroundAgent(ISettingsStore settings, IRuntimeStateStore runtime, ITimeEntryRepository entryStore,
        IWorkItemRepository workItems, IAlertLog alerts, TimerService timer, SyncService sync, TimeEntryService entries,
        MeetingTracker tracker, IMeetingDetector detector, IDetectionModeProvider mode, ICallHistorySource history,
        MeetingService meetings, AiSessionService ai, IAiActivitySource aiSource, IAiSessionRepository aiStore,
        DayBalanceService balance, INotifier notifier, IClock clock, MainViewModel vm, IUiDispatcher ui)
    {
        _settings = settings;
        _runtime = runtime;
        _entries = entryStore;
        _workItems = workItems;
        _alerts = alerts;
        _ui = ui;
        _mode = mode;
        _timer = timer;
        _sync = sync;
        _tracker = tracker;
        _detector = detector;
        _history = history;
        _meetings = meetings;
        _ai = ai;
        _balance = balance;
        _aiSource = aiSource;
        _aiStore = aiStore;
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
            var settings = await _settings.GetSettingsAsync();

            if (settings.TeamsDetectionEnabled) await DetectCallsAsync(settings);

            if (now - _lastMinute >= TimeSpan.FromMinutes(1))
            {
                _lastMinute = now;
                CheckReminder(settings, now);
                await CheckAlertsAsync(settings, now);
                await BalanceEndedDaysAsync();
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

            if (settings.Ai.Enabled && now - _lastAiScan >= AiScanInterval)
            {
                _lastAiScan = now;
                await ScanAiSessionsAsync(settings.Ai, now);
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

        _vm.Meetings.DetectionMode = _mode.Mode;
        _vm.Meetings.IsDegraded = !_mode.UsingPrimarySource;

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
                var item = paused.WorkItemKey is null ? null : await _workItems.GetWorkItemAsync(paused.WorkItemKey);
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
        var since = ((await _runtime.GetLastCallSyncAsync()) ?? _clock.Now - CallHistoryFirstLookback) - TimeSpan.FromMinutes(15);
        try
        {
            var calls = await _history.GetCallsAsync(since, CancellationToken.None);
            var added = await _meetings.ReconcileAsync(calls);

            await _runtime.SetLastCallSyncAsync(_clock.Now);
            _graphSessionWarned = false;

            if (added > 0)
                _notifier.Notify("Appels Teams retrouvés",
                    $"{added} appel(s) ou réunion(s) récupérés depuis Microsoft 365, à imputer.", NotificationTarget.Meetings);
        }
        catch (Microsoft365AuthRequiredException ex) when (!_graphSessionWarned)
        {
            _graphSessionWarned = true;
            _notifier.Notify("Microsoft 365 — reconnexion nécessaire", $"{ex.Message} Mode dégradé en attendant.", NotificationTarget.Meetings);
        }
        catch (Microsoft365Exception)
        {
            // Hors ligne / permission refusée : le mode dégradé couvre la détection, on réessaiera.
        }
    }

    /// <summary>
    /// Agents d'IA : lit l'historique de Claude Code et signale les sessions terminées à imputer,
    /// y compris celles déclarées par kronos-cli depuis un autre processus.
    /// </summary>
    private async Task ScanAiSessionsAsync(AiTrackingSettings settings, DateTime now)
    {
        if (settings.ClaudeCode)
        {
            var batch = await _aiSource.ReadNewAsync(settings, now - AiLookback, CancellationToken.None);
            await _ai.IngestAsync(batch, settings);
            _aiSource.Commit();
        }

        var today = DateOnly.FromDateTime(now);
        var ready = (await _aiStore.GetAiSessionsAsync(today.AddDays(-30), today)).Where(s => _ai.IsReady(s, settings)).ToList();
        if (ready.Count != _vm.AiSessions.PendingCount) await _vm.AiSessions.LoadAsync();

        if (_aiNotified is null)
        {
            _aiNotified = ready.Select(s => s.Id).ToHashSet(); // au démarrage : pas de rafale de notifications
            return;
        }
        var fresh = ready.Where(s => _aiNotified.Add(s.Id)).ToList();
        if (fresh.Count == 0) return;

        var total = TimeSpan.FromTicks(fresh.Sum(s => s.Active.Ticks));
        _notifier.Notify("Session IA terminée — à imputer",
            fresh.Count == 1
                ? $"{fresh[0].Tool} : {DurationParser.Format(total)} — {AiSessionService.DefaultComment(fresh[0])}. Cliquez pour valider le ticket."
                : $"{fresh.Count} sessions d'agents d'IA ({DurationParser.Format(total)}). Cliquez pour valider les tickets.",
            NotificationTarget.AiSessions);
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
        var entries = await _entries.GetEntriesAsync(from, today);

        foreach (var alert in AlertEvaluator.Evaluate(settings, entries, now))
        {
            if (await _alerts.WasAlertSentAsync(alert.RuleId, alert.ForDate)) continue;
            await _alerts.MarkAlertSentAsync(alert.RuleId, alert.ForDate);
            _notifier.Notify("Kronos — saisie des temps", alert.Message,
                alert.Kind == AlertKind.NoTimeYesterday ? NotificationTarget.History : NotificationTarget.Today);
        }
    }

    /// <summary>Fin de journée : ramène le total du jour à la durée cible, au prorata des projets travaillés.</summary>
    private async Task BalanceEndedDaysAsync()
    {
        var done = await _balance.RunEndOfDayAsync();
        if (done.Count == 0) return;
        _notifier.Notify("Journée répartie",
            done.Count == 1 ? done[0].Describe() : string.Join("\n", done.Select(d => d.Describe())),
            NotificationTarget.Today);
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
            _ui.Post(async () =>
            {
                var settings = await _settings.GetSettingsAsync();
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
