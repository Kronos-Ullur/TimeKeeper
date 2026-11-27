using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;
using Kronos.Core.Services;

namespace Kronos.App.ViewModels;

public sealed record KindOption(ConnectorKind Kind, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class ConnectorsViewModel(IKronosStore store, IConnectorFactory factory, SyncService sync) : ObservableObject
{
    public event EventHandler? ConnectorsChanged;

    public ObservableCollection<ConnectorConfig> Items { get; } = [];

    public IReadOnlyList<KindOption> Kinds { get; } =
    [
        new(ConnectorKind.Jira, "Jira Cloud"),
        new(ConnectorKind.AzureDevOps, "Azure DevOps Boards"),
    ];

    [ObservableProperty] private ConnectorConfig? _selected;
    [ObservableProperty] private bool _isEditing;
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private KindOption? _kind;
    [ObservableProperty] private string _baseUrl = "";
    [ObservableProperty] private string _project = "";
    [ObservableProperty] private string _userName = "";
    [ObservableProperty] private string _secret = "";
    [ObservableProperty] private string _workItemType = "Task";
    [ObservableProperty] private bool _enabled = true;
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private bool _isBusy;

    public bool IsJira => Kind?.Kind == ConnectorKind.Jira;

    public string Help => Kind?.Kind switch
    {
        ConnectorKind.Jira =>
            "URL : https://votre-site.atlassian.net · Projet : clé(s) séparées par des virgules (ex. ABC,OPS) · " +
            "Jeton : id.atlassian.com → Sécurité → Créer un jeton d'API. Le temps est envoyé en worklog.",
        ConnectorKind.AzureDevOps =>
            "URL : https://dev.azure.com/organisation · Projet : nom exact · PAT avec la portée « Work Items (Read & Write) ». " +
            "Le temps est ajouté à « Completed Work » (déduit de « Remaining Work ») avec un commentaire dans l'historique.",
        _ => "",
    };

    partial void OnKindChanged(KindOption? value)
    {
        OnPropertyChanged(nameof(IsJira));
        OnPropertyChanged(nameof(Help));
    }

    partial void OnSelectedChanged(ConnectorConfig? value)
    {
        if (value is null) return;
        Name = value.Name;
        Kind = Kinds.FirstOrDefault(k => k.Kind == value.Kind);
        BaseUrl = value.BaseUrl;
        Project = value.Project;
        UserName = value.UserName;
        Secret = value.Secret;
        WorkItemType = value.DefaultWorkItemType;
        Enabled = value.Enabled;
        IsEditing = true;
        Message = "";
    }

    public async Task LoadAsync()
    {
        Items.Clear();
        foreach (var c in await store.GetConnectorsAsync()) Items.Add(c);
    }

    [RelayCommand]
    private void New()
    {
        Selected = null;
        Name = "";
        Kind = Kinds[0];
        BaseUrl = Project = UserName = Secret = "";
        WorkItemType = "Task";
        Enabled = true;
        IsEditing = true;
        Message = "";
    }

    private ConnectorConfig BuildConfig() => new()
    {
        Id = Selected?.Id ?? Guid.NewGuid(),
        Name = string.IsNullOrWhiteSpace(Name) ? Kind?.Label ?? "Connecteur" : Name.Trim(),
        Kind = Kind?.Kind ?? ConnectorKind.Jira,
        BaseUrl = BaseUrl.Trim().TrimEnd('/'),
        Project = Project.Trim(),
        UserName = UserName.Trim(),
        Secret = Secret.Trim(),
        DefaultWorkItemType = WorkItemType.Trim(),
        Enabled = Enabled,
    };

    private string? Validate(ConnectorConfig c)
    {
        if (!Uri.TryCreate(c.BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return "L'URL doit être une adresse https valide.";
        if (string.IsNullOrWhiteSpace(c.Secret)) return "Le jeton d'accès est obligatoire.";
        if (c.Kind == ConnectorKind.Jira && string.IsNullOrWhiteSpace(c.UserName)) return "L'e-mail du compte Jira est obligatoire.";
        if (c.Kind == ConnectorKind.AzureDevOps && string.IsNullOrWhiteSpace(c.Project)) return "Le projet Azure DevOps est obligatoire.";
        return null;
    }

    [RelayCommand]
    private async Task TestAsync()
    {
        var config = BuildConfig();
        if (Validate(config) is { } error) { Message = error; return; }
        await RunAsync(async () =>
        {
            await factory.Create(config).TestConnectionAsync(CancellationToken.None);
            var items = await factory.Create(config).FetchAssignedAsync(CancellationToken.None);
            Message = $"Connexion réussie ✓ — {items.Count} ticket(s) ouvert(s) vous sont assignés.";
        });
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var config = BuildConfig();
        if (Validate(config) is { } error) { Message = error; return; }
        await store.SaveConnectorAsync(config);
        await LoadAsync();
        Selected = Items.FirstOrDefault(i => i.Id == config.Id);
        Message = "Enregistré. Import des tickets assignés…";
        ConnectorsChanged?.Invoke(this, EventArgs.Empty);
        await RunAsync(async () =>
        {
            var count = await sync.RefreshWorkItemsAsync(CancellationToken.None);
            Message = $"Enregistré ✓ — {count} ticket(s) disponibles hors ligne.";
        });
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (Selected is null) return;
        if (MessageBox.Show($"Supprimer le connecteur « {Selected.Name} » ? Les saisies déjà faites sont conservées.",
                "Kronos", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        await store.DeleteConnectorAsync(Selected.Id);
        IsEditing = false;
        Selected = null;
        await LoadAsync();
        ConnectorsChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private Task RefreshTicketsAsync() => RunAsync(async () =>
    {
        var count = await sync.RefreshWorkItemsAsync(CancellationToken.None);
        Message = $"{count} ticket(s) assignés importés.";
    });

    private async Task RunAsync(Func<Task> action)
    {
        IsBusy = true;
        try { await action(); }
        catch (ConnectorUnavailableException ex) { Message = $"Injoignable : {ex.Message}"; }
        catch (ConnectorException ex) { Message = ex.Message; }
        finally { IsBusy = false; }
    }
}
