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

    public abstract Task TestConnectionAsync(CancellationToken ct);
    public abstract Task<IReadOnlyList<RemoteWorkItem>> FetchAssignedAsync(CancellationToken ct);
    public abstract Task<IReadOnlyList<RemoteWorkItem>> SearchAsync(string text, CancellationToken ct);
    public abstract Task<string> LogTimeAsync(string externalId, TimeEntry entry, CancellationToken ct);
    public abstract Task<RemoteWorkItem> CreateWorkItemAsync(string title, string? description, CancellationToken ct);

    protected abstract AuthenticationHeaderValue Authorization { get; }

    protected static AuthenticationHeaderValue Basic(string user, string secret) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{secret}")));

    protected static StringContent Json(object body, string mediaType = "application/json") =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, mediaType);

    /// <summary>Envoie la requête et traduit les erreurs en exceptions transitoires ou définitives.</summary>
    protected async Task<JsonNode?> SendAsync(HttpMethod method, string url, HttpContent? content, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, url) { Content = content };
        request.Headers.Authorization = Authorization;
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
                throw new ConnectorException($"{Config.Name} : authentification refusée (HTTP {code}). Vérifiez le jeton.");
            if (response.StatusCode == HttpStatusCode.NonAuthoritativeInformation || body.TrimStart().StartsWith('<'))
                throw new ConnectorException($"{Config.Name} : réponse inattendue, vérifiez l'URL et le jeton.");
            throw new ConnectorException($"{Config.Name} a refusé la requête (HTTP {code}) : {Truncate(body, 300)}",
                new HttpRequestException(body, null, response.StatusCode));
        }
    }

    protected static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}

public sealed class ConnectorFactory(HttpClient http) : IConnectorFactory
{
    public IProjectConnector Create(ConnectorConfig config) => config.Kind switch
    {
        ConnectorKind.Jira => new JiraConnector(http, config),
        ConnectorKind.AzureDevOps => new AzureDevOpsConnector(http, config),
        _ => throw new NotSupportedException($"Pas de connecteur distant pour {config.Kind}."),
    };

    public static HttpClient CreateDefaultHttpClient() => new() { Timeout = TimeSpan.FromSeconds(20) };
}
