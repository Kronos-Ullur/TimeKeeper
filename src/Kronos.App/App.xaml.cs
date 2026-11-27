using System.IO;
using System.Windows;
using System.Windows.Threading;
using Kronos.App.Shell;
using Kronos.App.ViewModels;
using Kronos.App.Views;
using Kronos.Core.Abstractions;
using Kronos.Core.Services;
using Kronos.Infrastructure.Connectors;
using Kronos.Infrastructure.Graph;
using Kronos.Infrastructure.Persistence;
using Kronos.Infrastructure.Teams;

namespace Kronos.App;

public partial class App : Application
{
    private const string MutexName = @"Local\Kronos.SingleInstance";
    private const string ShowEventName = @"Local\Kronos.Show";

    public static string DataFolder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kronos");

    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private TrayIcon? _tray;
    private BackgroundAgent? _agent;
    private MainWindow? _window;
    private MainViewModel? _vm;
    private TimerService? _timer;
    private bool _exiting;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _mutex = new Mutex(true, MutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            // Une instance tourne déjà en arrière-plan : on lui demande d'afficher sa fenêtre.
            try { EventWaitHandle.OpenExisting(ShowEventName).Set(); } catch (WaitHandleCannotBeOpenedException) { }
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnUnhandledException;

        // ---- Composition ----
        IClock clock = new SystemClock();
        var store = new SqliteKronosStore(Path.Combine(DataFolder, "kronos.db"), new DpapiSecretProtector());
        var http = ConnectorFactory.CreateDefaultHttpClient();
        var factory = new ConnectorFactory(http);

        // Microsoft 365 en priorité, mode dégradé (micro + Outlook classique) en secours.
        var graphAuth = new GraphAuthService(DataFolder);
        try { await graphAuth.ConfigureAsync((await store.GetSettingsAsync()).Graph); }
        catch (Exception ex) { File.AppendAllText(Path.Combine(DataFolder, "errors.log"), $"[{DateTime.Now:O}] Graph init: {ex}\n\n"); }
        var graph = new GraphClient(http, graphAuth);
        var localDetector = new TeamsCallDetector();
        var detector = new HybridMeetingDetector(new GraphPresenceSource(graph), graphAuth, localDetector);
        var calendar = new FallbackCalendarReader(new GraphCalendarReader(graph, graphAuth), new OutlookCalendarReader());
        var callHistory = new GraphCallHistorySource(graph, graphAuth);
        var entries = new TimeEntryService(store, clock);
        _timer = new TimerService(store, entries, clock);
        var workItems = new WorkItemService(store, factory, clock);
        var sync = new SyncService(store, factory, clock);
        var meetings = new MeetingService(store, entries, calendar);
        var microsoft365 = new MicrosoftGraphViewModel(store, graphAuth, new GraphDiagnostics(graph, graphAuth));

        _vm = new MainViewModel(store, sync,
            new TodayViewModel(store, entries, _timer, new WorkItemPickerViewModel(workItems, store), clock),
            new HistoryViewModel(store, entries, clock),
            new MeetingsViewModel(store, meetings, new WorkItemPickerViewModel(workItems, store), clock),
            new ConnectorsViewModel(store, factory, sync, http),
            microsoft365,
            new SettingsViewModel(store));

        _tray = new TrayIcon();
        _tray.OpenRequested += ShowMain;
        _tray.StopTimerRequested += async () => await _timer.StopAsync();
        _tray.SyncRequested += () => _vm.SyncNowCommand.Execute(null);
        _tray.ExitRequested += async () => await ExitAsync();
        _timer.StateChanged += (_, _) => TodayViewModel.OnUi(() => _tray.SetTimerState(_timer.Current?.Label));

        await _timer.LoadAsync();
        await _vm.LoadAsync();

        _agent = new BackgroundAgent(store, _timer, sync, entries, new MeetingTracker(clock), detector, callHistory,
            meetings, _tray, clock, _vm);
        microsoft365.ConfigurationChanged += (_, _) => _agent.RequestCallHistorySync();
        _agent.Start();

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        ThreadPool.RegisterWaitForSingleObject(_showEvent,
            (_, _) => Dispatcher.InvokeAsync(() => ShowMain(NotificationTarget.Today)), null, Timeout.Infinite, false);

        if (e.Args.Contains(StartupRegistration.BackgroundArgument))
            _tray.Notify("Kronos est actif", "Kronos suit votre temps en arrière-plan.");
        else
            ShowMain(NotificationTarget.Today);
    }

    private void ShowMain(NotificationTarget target)
    {
        if (_vm is null || _tray is null) return;
        if (_window is null)
        {
            _window = new MainWindow { DataContext = _vm, Icon = _tray.WindowIcon };
            _window.Closing += (_, args) =>
            {
                if (_exiting) return;
                args.Cancel = true; // fermer = réduire dans la zone de notification
                _window.Hide();
            };
        }
        _vm.Navigate(target);
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    private async Task ExitAsync()
    {
        if (_timer?.IsRunning == true)
        {
            var answer = MessageBox.Show(
                $"Le chronomètre tourne sur « {_timer.Current!.Label} ».\n\nL'arrêter et enregistrer le temps avant de quitter ?\n" +
                "(Non = il continuera au prochain démarrage)",
                "Quitter Kronos", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Cancel) return;
            if (answer == MessageBoxResult.Yes) await _timer.StopAsync();
        }
        _exiting = true;
        _window?.Close();
        Shutdown();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        // Arrêt / déconnexion de Windows : on clôt le chronomètre pour ne pas compter la nuit.
        try { _timer?.StopAsync().Wait(TimeSpan.FromSeconds(3)); } catch { /* best effort */ }
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _agent?.Dispose();
        _tray?.Dispose();
        _showEvent?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        File.AppendAllText(Path.Combine(DataFolder, "errors.log"), $"[{DateTime.Now:O}] {e.Exception}\n\n");
        MessageBox.Show($"Une erreur inattendue s'est produite :\n{e.Exception.Message}", "Kronos",
            MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
