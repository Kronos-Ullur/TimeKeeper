using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kronos.App.Services;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;
using Kronos.Core.Services;

namespace Kronos.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly ITimeEntryRepository _store;
    private readonly IConnectorRepository _connectors;
    private readonly SyncService _sync;

    public MainViewModel(ITimeEntryRepository store, IConnectorRepository connectorStore, SyncService sync, IUiDispatcher ui,
        TodayViewModel today, HistoryViewModel history, WorkloadViewModel workload, MeetingsViewModel meetings, AiSessionsViewModel aiSessions, ConnectorsViewModel connectors,
        MicrosoftGraphViewModel microsoft365, SettingsViewModel settings)
    {
        _store = store;
        _connectors = connectorStore;
        _sync = sync;
        Today = today;
        History = history;
        Workload = workload;
        Meetings = meetings;
        AiSessions = aiSessions;
        Connectors = connectors;
        Microsoft365 = microsoft365;
        Settings = settings;
        sync.StatusChanged += (_, _) => ui.Post(() => _ = RefreshStatusAsync());
        connectors.ConnectorsChanged += async (_, _) =>
        {
            await Today.Picker.LoadAsync();
            await Meetings.Picker.LoadAsync();
            await AiSessions.Picker.LoadAsync();
        };
    }

    public TodayViewModel Today { get; }
    public HistoryViewModel History { get; }
    public WorkloadViewModel Workload { get; }
    public MeetingsViewModel Meetings { get; }
    public AiSessionsViewModel AiSessions { get; }
    public ConnectorsViewModel Connectors { get; }
    public MicrosoftGraphViewModel Microsoft365 { get; }
    public SettingsViewModel Settings { get; }

    [ObservableProperty] private int _selectedTab;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _isOffline;

    public async Task LoadAsync()
    {
        await Today.Picker.LoadAsync();
        await Meetings.Picker.LoadAsync();
        await AiSessions.Picker.LoadAsync();
        await Today.LoadAsync();
        await History.LoadAsync();
        await Workload.LoadAsync();
        await Meetings.LoadAsync();
        await AiSessions.LoadAsync();
        await Connectors.LoadAsync();
        await Microsoft365.LoadAsync();
        await Settings.LoadAsync();
        await RefreshStatusAsync();
    }

    public async Task RefreshStatusAsync()
    {
        var pending = (await _store.GetEntriesBySyncStatusAsync(SyncStatus.Pending)).Count;
        var failed = (await _store.GetEntriesBySyncStatusAsync(SyncStatus.Failed)).Count;
        var connectors = (await _connectors.GetConnectorsAsync()).Count(c => c.Enabled);
        IsOffline = _sync.IsOffline;

        var parts = new List<string>
        {
            connectors == 0 ? "Mode autonome (aucun outil connecté)" : _sync.IsOffline ? "Hors ligne" : "En ligne",
        };
        if (pending > 0) parts.Add($"{pending} saisie(s) en attente d'envoi");
        if (failed > 0) parts.Add($"{failed} en échec");
        if (_sync.LastSync is { } last) parts.Add($"dernière synchro {last:HH:mm}");
        Status = string.Join(" · ", parts);
    }

    [RelayCommand]
    private async Task SyncNowAsync()
    {
        Status = "Synchronisation…";
        var result = await _sync.SyncPendingAsync(CancellationToken.None);
        await _sync.RefreshWorkItemsAsync(CancellationToken.None);
        await RefreshStatusAsync();
        if (result.Synced > 0 || result.Failed > 0) await Today.LoadAsync();
    }

    /// <summary>Index des onglets de la fenêtre principale (ordre de MainWindow.xaml).</summary>
    public void Navigate(NotificationTarget target) => SelectedTab = target switch
    {
        NotificationTarget.History => 1,
        NotificationTarget.Meetings => 3,
        NotificationTarget.AiSessions => 4,
        _ => 0,
    };
}
