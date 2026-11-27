using Kronos.Core.Abstractions;
using Kronos.Core.Models;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensions.Msal;

namespace Kronos.Infrastructure.Graph;

public interface IGraphTokenProvider
{
    Task<string> GetTokenAsync(CancellationToken ct);
}

/// <summary>État de la connexion Microsoft 365, consulté par les sources Graph pour décider du mode dégradé.</summary>
public interface IGraphState
{
    GraphSettings Settings { get; }
    bool IsSignedIn { get; }
}

/// <summary>
/// Authentification Microsoft 365 en permissions déléguées (MSAL, application publique, navigateur système).
/// Le cache de jetons est chiffré par DPAPI dans le dossier de données de Kronos.
/// </summary>
public sealed class GraphAuthService : IMicrosoft365Session, IGraphTokenProvider, IGraphState
{
    private readonly string _cacheDirectory;
    private readonly GraphDiagnostics _diagnostics;

    public GraphAuthService(string cacheDirectory, HttpClient http)
    {
        _cacheDirectory = cacheDirectory;
        _diagnostics = new GraphDiagnostics(new GraphClient(http, this), this);
    }

    private IPublicClientApplication? _app;
    private string _appKey = "";
    private IAccount? _account;

    public GraphSettings Settings { get; private set; } = new();
    public bool IsSignedIn => _account is not null;
    public bool IsConfigured => Settings.IsConfigured;
    public string? AccountName => _account?.Username;

    public event EventHandler? StateChanged;

    /// <summary>Applique la configuration et restaure la session mémorisée (sans interaction).</summary>
    public async Task ConfigureAsync(GraphSettings settings)
    {
        Settings = settings;
        if (!settings.IsConfigured)
        {
            _account = null;
            StateChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        var tenant = string.IsNullOrWhiteSpace(settings.TenantId) ? "organizations" : settings.TenantId.Trim();
        var key = $"{settings.ClientId.Trim()}|{tenant}";
        if (_app is null || key != _appKey)
        {
            _app = PublicClientApplicationBuilder.Create(settings.ClientId.Trim())
                .WithAuthority(AzureCloudInstance.AzurePublic, tenant)
                .WithRedirectUri("http://localhost")
                .WithClientName("Kronos")
                .Build();
            var storage = new StorageCreationPropertiesBuilder("msal.cache", _cacheDirectory).Build();
            (await MsalCacheHelper.CreateAsync(storage)).RegisterCache(_app.UserTokenCache);
            _appKey = key;
        }
        _account = (await _app.GetAccountsAsync()).FirstOrDefault();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Connexion interactive dans le navigateur (consentement aux permissions demandées).</summary>
    public async Task<string> SignInAsync(CancellationToken ct)
    {
        if (_app is null) throw new GraphException("Renseignez d'abord l'identifiant d'application (Client ID).");
        try
        {
            var result = await _app.AcquireTokenInteractive(Settings.Scopes)
                .WithUseEmbeddedWebView(false)
                .WithPrompt(_account is null ? Prompt.SelectAccount : Prompt.NoPrompt)
                .ExecuteAsync(ct);
            _account = result.Account;
            StateChanged?.Invoke(this, EventArgs.Empty);
            return result.Account.Username;
        }
        catch (MsalException ex)
        {
            throw new GraphException(Explain(ex), ex);
        }
    }

    public async Task SignOutAsync()
    {
        if (_app is not null)
            foreach (var account in await _app.GetAccountsAsync())
                await _app.RemoveAsync(account);
        _account = null;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task<IReadOnlyList<FeatureCheck>> CheckFeaturesAsync(CancellationToken ct) => _diagnostics.RunAsync(ct);

    public async Task<string> GetTokenAsync(CancellationToken ct)
    {
        if (_app is null || !Settings.IsConfigured) throw new GraphAuthRequiredException("Microsoft 365 n'est pas configuré.");
        if (_account is null) throw new GraphAuthRequiredException("Non connecté à Microsoft 365.");
        try
        {
            return (await _app.AcquireTokenSilent(Settings.Scopes, _account).ExecuteAsync(ct)).AccessToken;
        }
        catch (MsalUiRequiredException ex)
        {
            throw new GraphAuthRequiredException("Session Microsoft 365 expirée ou permissions modifiées : reconnectez-vous.", ex);
        }
        catch (MsalException ex)
        {
            throw new GraphUnavailableException($"Microsoft 365 injoignable : {ex.Message}", ex);
        }
    }

    internal static string Explain(MsalException ex) => ex.Message switch
    {
        var m when m.Contains("AADSTS90094") || m.Contains("AADSTS90008") || m.Contains("AADSTS65001") =>
            "Votre organisation exige l'accord d'un administrateur pour ces permissions. " +
            "Décochez les fonctions concernées ou demandez l'accord ; en attendant, Kronos reste en mode dégradé.",
        var m when m.Contains("AADSTS700016") =>
            "Application introuvable dans ce tenant : vérifiez le Client ID et le tenant.",
        var m when m.Contains("AADSTS50011") =>
            "URI de redirection non déclarée : ajoutez « http://localhost » (plateforme Mobile et bureau) dans l'inscription.",
        _ when ex.ErrorCode == MsalError.AuthenticationCanceledError => "Connexion annulée.",
        _ => ex.Message,
    };
}
