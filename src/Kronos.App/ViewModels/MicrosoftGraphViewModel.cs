using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kronos.App.Services;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;

namespace Kronos.App.ViewModels;

/// <summary>Connexion Microsoft 365 ; ne dépend que de l'abstraction <see cref="IMicrosoft365Session"/>.</summary>
public sealed partial class MicrosoftGraphViewModel : ObservableObject
{
    private readonly ISettingsStore _store;
    private readonly IMicrosoft365Session _session;

    public MicrosoftGraphViewModel(ISettingsStore store, IMicrosoft365Session session, IUiDispatcher ui)
    {
        _store = store;
        _session = session;
        session.StateChanged += (_, _) => ui.Post(RefreshState);
    }

    public ObservableCollection<FeatureCheck> Checks { get; } = [];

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

    /// <summary>Déclenché après connexion / déconnexion / changement de configuration.</summary>
    public event EventHandler? ConfigurationChanged;

    public string Scopes => string.Join(", ", BuildSettings().Scopes);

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
        IsSignedIn = _session.IsSignedIn;
        AccountText = !_session.IsConfigured
            ? "Non configuré — Kronos fonctionne en mode dégradé (micro + Outlook classique)."
            : _session.IsSignedIn
                ? $"Connecté en tant que {_session.AccountName}"
                : "Non connecté — mode dégradé en attendant la connexion.";
    }

    private GraphSettings BuildSettings() => new()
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
        settings.Graph = BuildSettings();
        await _store.SaveSettingsAsync(settings);
        await _session.ConfigureAsync(settings.Graph);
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
        var user = await _session.SignInAsync(CancellationToken.None);
        Message = $"Connecté ({user}). Vérification des permissions…";
        await CheckCoreAsync();
        ConfigurationChanged?.Invoke(this, EventArgs.Empty);
    });

    [RelayCommand]
    private Task SignOutAsync() => RunAsync(async () =>
    {
        await _session.SignOutAsync();
        Checks.Clear();
        Message = "Déconnecté : mode dégradé.";
        ConfigurationChanged?.Invoke(this, EventArgs.Empty);
    });

    [RelayCommand]
    private Task CheckAsync() => RunAsync(CheckCoreAsync);

    private async Task CheckCoreAsync()
    {
        Checks.Clear();
        foreach (var check in await _session.CheckFeaturesAsync(CancellationToken.None)) Checks.Add(check);
        var failed = Checks.Count(c => !c.Ok);
        Message = failed == 0
            ? "Toutes les fonctions Microsoft 365 sont opérationnelles ✓"
            : $"{failed} fonction(s) refusée(s) : Kronos utilisera le mode dégradé pour celles-ci.";
    }

    private async Task RunAsync(Func<Task> action)
    {
        IsBusy = true;
        try { await action(); }
        catch (Microsoft365Exception ex) { Message = ex.Message; }
        finally
        {
            IsBusy = false;
            RefreshState();
        }
    }
}
