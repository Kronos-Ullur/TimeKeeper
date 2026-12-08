using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;
using Kronos.Core.Services;

namespace Kronos.App.ViewModels;

public sealed record ConnectorOption(Guid Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>Recherche / sélection / création de ticket, partagée entre la saisie et les réunions.</summary>
public sealed partial class WorkItemPickerViewModel(WorkItemService workItems, IConnectorRepository connectors) : ObservableObject
{
    private CancellationTokenSource? _searchCts;

    public ObservableCollection<WorkItem> Results { get; } = [];
    public ObservableCollection<ConnectorOption> Targets { get; } = [];

    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private WorkItem? _selected;
    [ObservableProperty] private bool _isSearching;
    [ObservableProperty] private string _newTitle = "";
    [ObservableProperty] private ConnectorOption? _selectedTarget;
    [ObservableProperty] private string _message = "";

    public async Task LoadAsync()
    {
        var current = SelectedTarget?.Id;
        Targets.Clear();
        Targets.Add(new ConnectorOption(ConnectorConfig.LocalId, "Local (mode autonome)"));
        foreach (var c in (await connectors.GetConnectorsAsync()).Where(c => c.Enabled))
            Targets.Add(new ConnectorOption(c.Id, c.Name));
        SelectedTarget = Targets.FirstOrDefault(t => t.Id == current) ?? Targets[0];
        await SearchAsync(false);
    }

    partial void OnSearchTextChanged(string value) => _ = SearchAsync(true);

    private async Task SearchAsync(bool debounce)
    {
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        try
        {
            // Résultats locaux immédiats, puis distants après une courte pause de frappe.
            Apply(await workItems.SearchAsync(SearchText, includeRemote: false, cts.Token));
            if (!debounce || SearchText.Trim().Length < 2) return;
            await Task.Delay(400, cts.Token);
            IsSearching = true;
            var all = await workItems.SearchAsync(SearchText, includeRemote: true, cts.Token);
            if (!cts.IsCancellationRequested) Apply(all);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (_searchCts == cts) IsSearching = false;
        }
    }

    private void Apply(IReadOnlyList<WorkItem> items)
    {
        // Vider la liste désélectionne (liaison SelectedItem) : le ticket choisi est conservé même absent des résultats.
        var previous = Selected;
        Results.Clear();
        foreach (var i in items) Results.Add(i);
        if (previous is not null && Results.All(r => r.Key != previous.Key)) Results.Insert(0, previous);
        Selected = previous is null ? null : Results.First(r => r.Key == previous.Key);
    }

    [RelayCommand]
    private async Task CreateAsync()
    {
        if (string.IsNullOrWhiteSpace(NewTitle) || SelectedTarget is null) return;
        Selected = await CreateAsync(SelectedTarget.Id, NewTitle);
        NewTitle = "";
    }

    public async Task<WorkItem?> CreateAsync(Guid target, string title, string? description = null)
    {
        try
        {
            Message = "";
            var item = await workItems.CreateAsync(target, title, description, CancellationToken.None);
            if (Results.All(r => r.Key != item.Key)) Results.Insert(0, item);
            Message = item.Notice is null
                ? $"Ticket {item.DisplayId} créé" + (string.IsNullOrEmpty(item.Status) ? "." : $" ({item.Status}).")
                : $"{item.DisplayId} : {item.Notice}";
            return item;
        }
        catch (Exception ex) when (ex is ConnectorException or ConnectorUnavailableException or InvalidOperationException)
        {
            Message = ex is ConnectorUnavailableException
                ? "Outil injoignable : créez un ticket local, vous pourrez le rattacher plus tard."
                : ex.Message;
            return null;
        }
    }

    public Task RefreshAsync() => SearchAsync(false);

    /// <summary>Présélectionne un ticket (ou aucun), même s'il ne figure pas dans les résultats affichés.</summary>
    public async Task SelectAsync(string? key)
    {
        var item = key is null ? null : Results.FirstOrDefault(r => r.Key == key) ?? await workItems.GetAsync(key);
        if (item is not null && Results.All(r => r.Key != item.Key)) Results.Insert(0, item);
        Selected = item;
    }
}
