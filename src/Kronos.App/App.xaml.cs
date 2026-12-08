using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using Kronos.App.Services;
using Kronos.App.Shell;
using Kronos.App.ViewModels;
using Kronos.App.Views;
using Kronos.Core.Abstractions;
using Kronos.Core.Services;
using Kronos.Infrastructure.Ai;
using Kronos.Infrastructure.Connectors;
using Kronos.Infrastructure.Graph;
using Kronos.Infrastructure.Persistence;
using Kronos.Infrastructure.Teams;
using Microsoft.Extensions.DependencyInjection;

namespace Kronos.App;

public partial class App : Application
{
    private const string MutexName = @"Local\Kronos.SingleInstance";
    private const string ShowEventName = @"Local\Kronos.Show";

    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private ServiceProvider? _services;
    private MainWindow? _window;
    private bool _exiting;

    /// <summary>
    /// Composition Root : seul endroit qui connaît les implémentations concrètes.
    /// Tout le reste dépend d'abstractions (Core) ou de services d'interface (App.Services).
    /// </summary>
    public static ServiceProvider ConfigureServices(AppPaths paths)
    {
        var services = new ServiceCollection();

        // Socle
        services.AddSingleton(paths);
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton(_ => HttpClients.CreateDefault());

        // Persistance : une implémentation SQLite, exposée par agrégat
        services.AddSingleton<ISecretProtector, DpapiSecretProtector>();
        services.AddSingleton(sp => new SqliteKronosStore(paths.Database, sp.GetRequiredService<ISecretProtector>()));
        services.AddSingleton<ITimeEntryRepository>(sp => sp.GetRequiredService<SqliteKronosStore>());
        services.AddSingleton<IWorkItemRepository>(sp => sp.GetRequiredService<SqliteKronosStore>());
        services.AddSingleton<IConnectorRepository>(sp => sp.GetRequiredService<SqliteKronosStore>());
        services.AddSingleton<IMeetingRepository>(sp => sp.GetRequiredService<SqliteKronosStore>());
        services.AddSingleton<ISettingsStore>(sp => sp.GetRequiredService<SqliteKronosStore>());
        services.AddSingleton<IRuntimeStateStore>(sp => sp.GetRequiredService<SqliteKronosStore>());
        services.AddSingleton<IAlertLog>(sp => sp.GetRequiredService<SqliteKronosStore>());
        services.AddSingleton<IAiSessionRepository>(sp => sp.GetRequiredService<SqliteKronosStore>());
        services.AddSingleton<IWorkloadRepository>(sp => sp.GetRequiredService<SqliteKronosStore>());

        // Outils de gestion de projet : registre de descripteurs
        services.AddSingleton<IConnectorRegistry>(sp => new ConnectorRegistry(ConnectorRegistry.BuiltIn(sp.GetRequiredService<HttpClient>())));
        services.AddSingleton<IConnectorFactory>(sp => sp.GetRequiredService<IConnectorRegistry>());

        // Microsoft 365 (Graph) avec mode dégradé local
        services.AddSingleton(sp => new GraphAuthService(paths.DataFolder, sp.GetRequiredService<HttpClient>()));
        services.AddSingleton<IMicrosoft365Session>(sp => sp.GetRequiredService<GraphAuthService>());
        services.AddSingleton<IGraphState>(sp => sp.GetRequiredService<GraphAuthService>());
        services.AddSingleton<IGraphTokenProvider>(sp => sp.GetRequiredService<GraphAuthService>());
        services.AddSingleton<GraphClient>();
        services.AddSingleton<GraphPresenceSource>();
        services.AddSingleton<ILocalCallDetector, TeamsCallDetector>();
        services.AddSingleton<HybridMeetingDetector>();
        services.AddSingleton<IMeetingDetector>(sp => sp.GetRequiredService<HybridMeetingDetector>());
        services.AddSingleton<IDetectionModeProvider>(sp => sp.GetRequiredService<HybridMeetingDetector>());
        services.AddSingleton<ICalendarReader>(sp => new FallbackCalendarReader(
            new GraphCalendarReader(sp.GetRequiredService<GraphClient>(), sp.GetRequiredService<IGraphState>()),
            new OutlookCalendarReader()));
        services.AddSingleton<ICallHistorySource, GraphCallHistorySource>();

        // Agents d'IA : historique local de Claude Code (les autres agents passent par kronos-cli)
        services.AddSingleton<IAiActivitySource>(_ => new ClaudeCodeActivitySource(Path.Combine(paths.DataFolder, "claude-code-cursor.json")));

        // Métier
        services.AddSingleton<TimeEntryService>();
        services.AddSingleton<TimerService>();
        services.AddSingleton<WorkItemService>();
        services.AddSingleton<SyncService>();
        services.AddSingleton<MeetingService>();
        services.AddSingleton<MeetingTracker>();
        services.AddSingleton<AiSessionService>();
        services.AddSingleton<WorkloadService>();
        services.AddSingleton<DayBalanceService>();

        // Interface
        services.AddSingleton<IDialogService, WpfDialogService>();
        services.AddSingleton<IUiDispatcher, WpfUiDispatcher>();
        services.AddSingleton<IStartupRegistration, StartupRegistration>();
        services.AddSingleton<TrayIcon>();
        services.AddSingleton<INotifier>(sp => sp.GetRequiredService<TrayIcon>());
        services.AddTransient<WorkItemPickerViewModel>(); // une instance par écran
        services.AddSingleton<TodayViewModel>();
        services.AddSingleton<HistoryViewModel>();
        services.AddSingleton<WorkloadViewModel>();
        services.AddSingleton<MeetingsViewModel>();
        services.AddSingleton<AiSessionsViewModel>();
        services.AddSingleton<ConnectorsViewModel>();
        services.AddSingleton<MicrosoftGraphViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<BackgroundAgent>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
    }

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
        var sp = _services = ConfigureServices(AppPaths.Default);

        try
        {
            var graph = (await sp.GetRequiredService<ISettingsStore>().GetSettingsAsync()).Graph;
            await sp.GetRequiredService<IMicrosoft365Session>().ConfigureAsync(graph);
        }
        catch (Exception ex)
        {
            LogError("Microsoft 365 init", ex);
        }

        var tray = sp.GetRequiredService<TrayIcon>();
        var timer = sp.GetRequiredService<TimerService>();
        var vm = sp.GetRequiredService<MainViewModel>();
        var ui = sp.GetRequiredService<IUiDispatcher>();

        tray.OpenRequested += ShowMain;
        tray.StopTimerRequested += async () => await timer.StopAsync();
        tray.SyncRequested += () => vm.SyncNowCommand.Execute(null);
        tray.ExitRequested += async () => await ExitAsync();
        timer.StateChanged += (_, _) => ui.Post(() => tray.SetTimerState(timer.Current?.Label));

        await timer.LoadAsync();
        await vm.LoadAsync();

        var agent = sp.GetRequiredService<BackgroundAgent>();
        sp.GetRequiredService<MicrosoftGraphViewModel>().ConfigurationChanged += (_, _) => agent.RequestCallHistorySync();
        agent.Start();

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        ThreadPool.RegisterWaitForSingleObject(_showEvent,
            (_, _) => Dispatcher.InvokeAsync(() => ShowMain(NotificationTarget.Today)), null, Timeout.Infinite, false);

        if (e.Args.Contains(StartupRegistration.BackgroundArgument))
            tray.Notify("Kronos est actif", "Kronos suit votre temps en arrière-plan.");
        else
            ShowMain(NotificationTarget.Today);
    }

    private void ShowMain(NotificationTarget target)
    {
        if (_services is null) return;
        var vm = _services.GetRequiredService<MainViewModel>();
        if (_window is null)
        {
            _window = new MainWindow { DataContext = vm, Icon = _services.GetRequiredService<TrayIcon>().WindowIcon };
            _window.Closing += (_, args) =>
            {
                if (_exiting) return;
                args.Cancel = true; // fermer = réduire dans la zone de notification
                _window.Hide();
            };
        }
        vm.Navigate(target);
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    private async Task ExitAsync()
    {
        if (_services is null) return;
        var timer = _services.GetRequiredService<TimerService>();
        if (timer.Current is { } running)
        {
            var answer = _services.GetRequiredService<IDialogService>().AskYesNoCancel(
                $"Le chronomètre tourne sur « {running.Label} ».\n\nL'arrêter et enregistrer le temps avant de quitter ?\n" +
                "(Non = il continuera au prochain démarrage)", "Quitter Kronos");
            if (answer is null) return;
            if (answer == true) await timer.StopAsync();
        }
        _exiting = true;
        _window?.Close();
        Shutdown();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        // Arrêt / déconnexion de Windows : on clôt le chronomètre pour ne pas compter la nuit.
        try { _services?.GetRequiredService<TimerService>().StopAsync().Wait(TimeSpan.FromSeconds(3)); }
        catch { /* best effort */ }
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _services?.Dispose(); // libère l'agent de fond, l'icône et le client HTTP
        _showEvent?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogError("Non gérée", e.Exception);
        (_services?.GetService<IDialogService>() ?? new WpfDialogService())
            .ShowError($"Une erreur inattendue s'est produite :\n{e.Exception.Message}");
        e.Handled = true;
    }

    private static void LogError(string context, Exception ex)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.Default.DataFolder);
            File.AppendAllText(AppPaths.Default.ErrorLog, $"[{DateTime.Now:O}] {context} : {ex}\n\n");
        }
        catch (IOException) { }
    }
}
