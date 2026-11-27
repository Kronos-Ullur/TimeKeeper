using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kronos.Core.Abstractions;
using Kronos.Infrastructure.Graph;

namespace Kronos.App.ViewModels;

public sealed partial class MicrosoftGraphViewModel : ObservableObject
{
    private readonly IKronosStore _store;
    private readonly GraphAuthService _auth;
    private readonly GraphDiagnostics _diagnostics;

    public MicrosoftGraphViewModel(IKronosStore store, GraphAuthService auth, GraphDiagnostics diagnostics)
    {
        _store = store;
        _auth = auth;
        _diagnostics = diagnostics;
        auth.StateChanged += (_, _) => TodayViewModel.OnUi(RefreshState);
    }

    public ObservableCollection<GraphFeatureCheck> Checks { get; } = [];

    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private string _clientId = "";
    [ObservableProperty] private string _tenantId = "organizations";
    [ObservableProperty] private bool _usePresence = true;
    [ObservableProperty] private bool _useCalendar = true;
    [ObservableProperty] private bool _useCallHistory = true;
    [ObservableProperty] private bool _isSignedIn;
    [ObservableProperty] private string _accountText = "";
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private bool _isBusy;

    /// <summary>Déclenché après connexion / déconnexion / changement de configuration (relance de la détection).</summary>
    public event EventHandler? ConfigurationChanged;

    public string Scopes => string.Join(", ", BuildSettingsPreview().Scopes);

    partial void OnUsePresenceChanged(bool value) => OnPropertyChanged(nameof(Scopes));
    partial void OnUseCalendarChanged(bool value) => OnPropertyChanged(nameof(Scopes));
    partial void OnUseCallHistoryChanged(bool value) => OnPropertyChanged(nameof(Scopes));

    public async Task LoadAsync()
    {
        var g = (await _store.GetSettingsAsync()).Graph;
        Enabled = g.Enabled;
        ClientId = g.ClientId;
        TenantId = g.TenantId;
        UsePresence = g.UsePresence;
        UseCalendar = g.UseCalendar;
        UseCallHistory = g.UseCallHistory;
        RefreshState();
    }

    private void RefreshState()
    {
        IsSignedIn = _auth.IsSignedIn;
        AccountText = !_auth.Settings.IsConfigured
            ? "Non configuré — Kronos fonctionne en mode dégradé (micro + Outlook classique)."
            : _auth.IsSignedIn
                ? $"Connecté en tant que {_auth.AccountName}"
                : "Non connecté — mode dégradé en attendant la connexion.";
    }

    private Core.Models.GraphSettings BuildSettingsPreview() => new()
    {
        Enabled = Enabled,
        ClientId = ClientId.Trim(),
        TenantId = string.IsNullOrWhiteSpace(TenantId) ? "organizations" : TenantId.Trim(),
        UsePresence = UsePresence,
        UseCalendar = UseCalendar,
        UseCallHistory = UseCallHistory,
    };

    private async Task<bool> SaveSettingsAsync()
    {
        if (Enabled && !Guid.TryParse(ClientId.Trim(), out _))
        {
            Message = "Le Client ID doit être un GUID (Entra ID → Inscriptions d'applications → ID d'application).";
            return false;
        }
        var settings = await _store.GetSettingsAsync();
        var preview = BuildSettingsPreview();
        preview.LastCallSync = settings.Graph.LastCallSync;
        settings.Graph = preview;
        await _store.SaveSettingsAsync(settings);
        await _auth.ConfigureAsync(preview);
        ConfigurationChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    [RelayCommand]
    private Task SaveAsync() => RunAsync(async () =>
    {
        if (await SaveSettingsAsync()) Message = "Configuration enregistrée.";
    });

    [RelayCommand]
    private Task SignInAsync() => RunAsync(async () =>
    {
        Enabled = true;
        if (!await SaveSettingsAsync()) return;
        Message = "Connexion dans votre navigateur…";
        var user = await _auth.SignInAsync(CancellationToken.None);
        Message = $"Connecté ({user}). Vérification des permissions…";
        await CheckCoreAsync();
        ConfigurationChanged?.Invoke(this, EventArgs.Empty);
    });

    [RelayCommand]
    private Task SignOutAsync() => RunAsync(async () =>
    {
        await _auth.SignOutAsync();
        Checks.Clear();
        Message = "Déconnecté : mode dégradé.";
        ConfigurationChanged?.Invoke(this, EventArgs.Empty);
    });

    [RelayCommand]
    private Task CheckAsync() => RunAsync(CheckCoreAsync);

    private async Task CheckCoreAsync()
    {
        Checks.Clear();
        foreach (var check in await _diagnostics.RunAsync(CancellationToken.None)) Checks.Add(check);
        var failed = Checks.Count(c => !c.Ok);
        Message = failed == 0
            ? "Toutes les fonctions Microsoft 365 sont opérationnelles ✓"
            : $"{failed} fonction(s) refusée(s) : Kronos utilisera le mode dégradé pour celles-ci.";
    }

    private async Task RunAsync(Func<Task> action)
    {
        IsBusy = true;
        try { await action(); }
        catch (GraphException ex) { Message = ex.Message; }
        finally
        {
            IsBusy = false;
            RefreshState();
        }
    }
}
