using System.Collections.ObjectModel;
using System.Net.Http;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;
using Kronos.Core.Services;
using Kronos.Infrastructure.Connectors;

namespace Kronos.App.ViewModels;

public sealed record KindOption(ConnectorKind Kind, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class ConnectorsViewModel(IKronosStore store, IConnectorFactory factory, SyncService sync, HttpClient http) : ObservableObject
{
    public event EventHandler? ConnectorsChanged;

    public ObservableCollection<ConnectorConfig> Items { get; } = [];

    public IReadOnlyList<KindOption> Kinds { get; } =
    [
        new(ConnectorKind.Jira, "Jira Cloud"),
        new(ConnectorKind.AzureDevOps, "Azure DevOps Boards"),
        new(ConnectorKind.Kantree, "Kantree"),
        new(ConnectorKind.ZohoProjects, "Zoho Projects"),
    ];

    public IReadOnlyList<string> BillStatuses { get; } = ["Billable", "Non Billable"];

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

    // Options propres à un type
    [ObservableProperty] private string _timeField = "";
    [ObservableProperty] private string _grantCode = "";
    [ObservableProperty] private string _defaultProjectId = "";
    [ObservableProperty] private string _billStatus = "Billable";
    [ObservableProperty] private bool _hasRefreshToken;

    private Dictionary<string, string> _options = new(StringComparer.OrdinalIgnoreCase);

    private ConnectorKind CurrentKind => Kind?.Kind ?? ConnectorKind.Jira;

    public bool IsJira => CurrentKind == ConnectorKind.Jira;
    public bool IsKantree => CurrentKind == ConnectorKind.Kantree;
    public bool IsZoho => CurrentKind == ConnectorKind.ZohoProjects;
    public bool ShowUserName => IsJira || IsZoho;
    public bool ShowWorkItemType => CurrentKind is ConnectorKind.Jira or ConnectorKind.AzureDevOps;

    public string UrlLabel => CurrentKind switch
    {
        ConnectorKind.Kantree => "URL (https://kantree.io ou votre domaine Enterprise)",
        ConnectorKind.ZohoProjects => "Hôte API du centre de données (https://projectsapi.zoho.com, .eu, .in…)",
        _ => "URL",
    };

    public string ProjectLabel => CurrentKind switch
    {
        ConnectorKind.Jira => "Clé(s) de projet, séparées par des virgules",
        ConnectorKind.AzureDevOps => "Nom du projet",
        ConnectorKind.Kantree => "ID d'espace(s) Kantree, séparés par des virgules",
        ConnectorKind.ZohoProjects => "ID du portail Zoho Projects (bouton « Tester » pour le trouver)",
        _ => "Projet",
    };

    public string UserNameLabel => IsZoho ? "Client ID (console API Zoho → Self Client)" : "E-mail du compte";

    public string SecretLabel => CurrentKind switch
    {
        ConnectorKind.Kantree => "Clé d'API personnelle (Compte → Développeur), chiffrée sur le poste",
        ConnectorKind.ZohoProjects => "Client Secret, chiffré sur le poste",
        ConnectorKind.AzureDevOps => "Personal Access Token, chiffré sur le poste",
        _ => "Jeton d'API, chiffré sur le poste",
    };

    public string Help => CurrentKind switch
    {
        ConnectorKind.Jira =>
            "Jeton : id.atlassian.com → Sécurité → Créer un jeton d'API. Le temps est envoyé en worklog.",
        ConnectorKind.AzureDevOps =>
            "PAT avec la portée « Work Items (Read & Write) ». Le temps est ajouté à « Completed Work » (déduit de « Remaining Work ») avec un commentaire dans l'historique.",
        ConnectorKind.Kantree =>
            "L'API Kantree n'expose pas de saisie de temps : Kronos commente la carte (durée, date, commentaire) et, si vous indiquez un champ numérique, y cumule les heures. Les cartes ouvertes des espaces indiqués sont proposées.",
        ConnectorKind.ZohoProjects =>
            "api-console.zoho.eu (ou .com…) → Self Client → copiez Client ID / Secret, puis « Generate Code » avec les scopes ci-dessous et collez le code ici avant d'enregistrer (valable quelques minutes). Le temps est envoyé en time log de la tâche.",
        _ => "",
    };

    public string ZohoScopes => ZohoProjectsConnector.Scopes;

    partial void OnKindChanged(KindOption? value)
    {
        foreach (var p in new[] { nameof(IsJira), nameof(IsKantree), nameof(IsZoho), nameof(ShowUserName), nameof(ShowWorkItemType),
                     nameof(UrlLabel), nameof(ProjectLabel), nameof(UserNameLabel), nameof(SecretLabel), nameof(Help) })
            OnPropertyChanged(p);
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
        _options = new Dictionary<string, string>(value.Options, StringComparer.OrdinalIgnoreCase);
        TimeField = value.Option(KantreeConnector.TimeFieldOption);
        DefaultProjectId = value.Option(ZohoProjectsConnector.DefaultProjectOption);
        BillStatus = value.Option(ZohoProjectsConnector.BillStatusOption, "Billable");
        HasRefreshToken = value.Option(ZohoProjectsConnector.RefreshTokenOption).Length > 0;
        GrantCode = "";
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
        BaseUrl = Project = UserName = Secret = TimeField = GrantCode = DefaultProjectId = "";
        BillStatus = "Billable";
        HasRefreshToken = false;
        _options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        WorkItemType = "Task";
        Enabled = true;
        IsEditing = true;
        Message = "";
    }

    private ConnectorConfig BuildConfig()
    {
        var kind = CurrentKind;
        var options = new Dictionary<string, string>(_options, StringComparer.OrdinalIgnoreCase);
        void Set(string key, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) options.Remove(key);
            else options[key] = value.Trim();
        }
        if (kind == ConnectorKind.Kantree) Set(KantreeConnector.TimeFieldOption, TimeField);
        if (kind == ConnectorKind.ZohoProjects)
        {
            Set(ZohoProjectsConnector.DefaultProjectOption, DefaultProjectId);
            Set(ZohoProjectsConnector.BillStatusOption, BillStatus);
        }

        var url = BaseUrl.Trim().TrimEnd('/');
        if (url.Length == 0)
            url = kind switch
            {
                ConnectorKind.Kantree => "https://kantree.io",
                ConnectorKind.ZohoProjects => "https://projectsapi.zoho.com",
                _ => url,
            };

        return new ConnectorConfig
        {
            Id = Selected?.Id ?? Guid.NewGuid(),
            Name = string.IsNullOrWhiteSpace(Name) ? Kind?.Label ?? "Connecteur" : Name.Trim(),
            Kind = kind,
            BaseUrl = url,
            Project = Project.Trim(),
            UserName = UserName.Trim(),
            Secret = Secret.Trim(),
            DefaultWorkItemType = WorkItemType.Trim(),
            Enabled = Enabled,
            Options = options,
        };
    }

    private static string? Validate(ConnectorConfig c)
    {
        if (!Uri.TryCreate(c.BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return "L'URL doit être une adresse https valide.";
        if (string.IsNullOrWhiteSpace(c.Secret)) return "Le jeton / secret est obligatoire.";
        return c.Kind switch
        {
            ConnectorKind.Jira when string.IsNullOrWhiteSpace(c.UserName) => "L'e-mail du compte Jira est obligatoire.",
            ConnectorKind.AzureDevOps when string.IsNullOrWhiteSpace(c.Project) => "Le projet Azure DevOps est obligatoire.",
            ConnectorKind.Kantree when string.IsNullOrWhiteSpace(c.Project) => "Indiquez au moins un ID d'espace Kantree.",
            ConnectorKind.ZohoProjects when string.IsNullOrWhiteSpace(c.UserName) => "Le Client ID Zoho est obligatoire.",
            _ => null,
        };
    }

    /// <summary>Zoho : échange le code Self Client contre un jeton de rafraîchissement, conservé dans les options.</summary>
    private async Task ExchangeZohoCodeAsync(ConnectorConfig config)
    {
        if (config.Kind != ConnectorKind.ZohoProjects || string.IsNullOrWhiteSpace(GrantCode)) return;
        var refresh = await ZohoProjectsConnector.ExchangeGrantCodeAsync(http, config, GrantCode, CancellationToken.None);
        config.Options[ZohoProjectsConnector.RefreshTokenOption] = refresh;
        _options[ZohoProjectsConnector.RefreshTokenOption] = refresh;
        GrantCode = "";
        HasRefreshToken = true;
    }

    [RelayCommand]
    private async Task TestAsync()
    {
        var config = BuildConfig();
        if (Validate(config) is { } error) { Message = error; return; }
        await RunAsync(async () =>
        {
            await ExchangeZohoCodeAsync(config);
            var connector = factory.Create(config);
            await connector.TestConnectionAsync(CancellationToken.None);

            if (connector is ZohoProjectsConnector zoho && string.IsNullOrWhiteSpace(config.Project))
            {
                var portals = await zoho.ListPortalsAsync(CancellationToken.None);
                Message = "Connexion réussie ✓ — portails : " + string.Join(", ", portals.Select(p => $"{p.Name} (ID {p.Id})")) +
                          ". Recopiez l'ID dans le champ portail.";
                return;
            }
            var items = await connector.FetchAssignedAsync(CancellationToken.None);
            Message = $"Connexion réussie ✓ — {items.Count} ticket(s) ouvert(s) disponibles.";
        });
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var config = BuildConfig();
        if (Validate(config) is { } error) { Message = error; return; }
        await RunAsync(async () =>
        {
            await ExchangeZohoCodeAsync(config);
            if (config.Kind == ConnectorKind.ZohoProjects && config.Option(ZohoProjectsConnector.RefreshTokenOption).Length == 0)
                Message = "Enregistré, mais aucun jeton Zoho : générez un code Self Client et enregistrez à nouveau.";

            await store.SaveConnectorAsync(config);
            await LoadAsync();
            Selected = Items.FirstOrDefault(i => i.Id == config.Id);
            ConnectorsChanged?.Invoke(this, EventArgs.Empty);
            var count = await sync.RefreshWorkItemsAsync(CancellationToken.None);
            if (string.IsNullOrEmpty(Message) || Message.StartsWith("Enregistré ✓"))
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
        Message = $"{count} ticket(s) importés.";
    });

    private async Task RunAsync(Func<Task> action)
    {
        IsBusy = true;
        Message = "";
        try { await action(); }
        catch (ConnectorUnavailableException ex) { Message = $"Injoignable : {ex.Message}"; }
        catch (ConnectorException ex) { Message = ex.Message; }
        finally { IsBusy = false; }
    }
}
