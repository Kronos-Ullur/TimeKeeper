using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;

namespace Kronos.Infrastructure.Connectors;

public abstract class ConnectorBase(HttpClient http, ConnectorConfig config) : IProjectConnector
{
    protected HttpClient Http { get; } = http;
    protected ConnectorConfig Config { get; } = config;
    protected string BaseUrl => Config.BaseUrl.Trim().TrimEnd('/');

    /// <summary>Vérifie l'accès (authentification, projet) sans rien modifier.</summary>
    protected abstract Task CheckAccessAsync(CancellationToken ct);

    public virtual async Task<string> TestConnectionAsync(CancellationToken ct)
    {
        await CheckAccessAsync(ct);
        var items = await FetchAssignedAsync(ct);
        return $"Connexion réussie ✓ — {items.Count} ticket(s) ouvert(s) disponibles.";
    }
    public virtual bool OffersOnlyAssigned => false;
    public abstract Task<IReadOnlyList<RemoteWorkItem>> FetchAssignedAsync(CancellationToken ct);
    public abstract Task<IReadOnlyList<RemoteWorkItem>> SearchAsync(string text, CancellationToken ct);
    public abstract Task<string> LogTimeAsync(string externalId, TimeEntry entry, CancellationToken ct);
    public abstract Task DeleteTimeAsync(SentTime sent, CancellationToken ct);
    public abstract Task<RemoteWorkItem> CreateWorkItemAsync(string title, string? description, CancellationToken ct);

    /// <summary>Par défaut : retrait puis nouvel envoi. Surchargé quand l'outil sait modifier un temps en place.</summary>
    public virtual async Task<string> UpdateTimeAsync(SentTime sent, TimeEntry entry, CancellationToken ct)
    {
        await DeleteTimeAsync(sent, ct);
        return await LogTimeAsync(sent.ExternalId, entry, ct);
    }

    /// <summary>Exécute une suppression distante en tolérant une ressource déjà absente.</summary>
    protected static async Task IgnoreNotFoundAsync(Func<Task> delete)
    {
        try
        {
            await delete();
        }
        catch (ConnectorException ex) when (IsStatus(ex, HttpStatusCode.NotFound))
        {
        }
    }

    protected abstract AuthenticationHeaderValue Authorization { get; }

    /// <summary>Surchargé quand l'en-tête nécessite un appel (OAuth).</summary>
    protected virtual Task<AuthenticationHeaderValue> GetAuthorizationAsync(CancellationToken ct) => Task.FromResult(Authorization);

    /// <summary>Accès au client pour les connecteurs qui gèrent eux-mêmes un échange (jeton OAuth).</summary>
    protected HttpClient RawHttp => Http;

    protected static AuthenticationHeaderValue Basic(string user, string secret) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{secret}")));

    protected static StringContent Json(object body, string mediaType = "application/json") =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, mediaType);

    /// <summary>Envoie la requête et traduit les erreurs en exceptions transitoires ou définitives.</summary>
    protected async Task<JsonNode?> SendAsync(HttpMethod method, string url, HttpContent? content, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, url) { Content = content };
        request.Headers.Authorization = await GetAuthorizationAsync(ct);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new ConnectorUnavailableException($"{Config.Name} injoignable : {ex.Message}", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ConnectorUnavailableException($"{Config.Name} : délai dépassé.", ex);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (response.IsSuccessStatusCode)
                return string.IsNullOrWhiteSpace(body) ? null : JsonNode.Parse(body);

            var code = (int)response.StatusCode;
            if (code >= 500 || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests)
                throw new ConnectorUnavailableException($"{Config.Name} indisponible (HTTP {code}).");
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new ConnectorException($"{Config.Name} : authentification refusée (HTTP {code}). Vérifiez le jeton.",
                    new HttpRequestException(body, null, response.StatusCode));
            if (response.StatusCode == HttpStatusCode.NonAuthoritativeInformation || body.TrimStart().StartsWith('<'))
                throw new ConnectorException($"{Config.Name} : réponse inattendue, vérifiez l'URL et le jeton.");
            throw new ConnectorException($"{Config.Name} a refusé la requête (HTTP {code}) : {Truncate(body, 300)}",
                new HttpRequestException(body, null, response.StatusCode));
        }
    }

    protected static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    /// <summary>Lit une valeur JSON (nombre ou chaîne) en texte brut.</summary>
    protected static string? Str(JsonNode? node) => node is JsonValue v ? v.ToString() : null;

    protected static bool IsStatus(ConnectorException ex, HttpStatusCode code) =>
        ex.InnerException is HttpRequestException { StatusCode: var s } && s == code;
}
