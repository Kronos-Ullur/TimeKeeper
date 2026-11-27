using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Kronos.Core.Abstractions;

namespace Kronos.Infrastructure.Graph;

public class GraphException(string message, Exception? inner = null) : Microsoft365Exception(message, inner);

/// <summary>Pas de session valide : l'utilisateur doit se (re)connecter.</summary>
public sealed class GraphAuthRequiredException(string message, Exception? inner = null) : Microsoft365AuthRequiredException(message, inner);

/// <summary>Permission refusée (403) : fonction indisponible tant qu'un administrateur ne l'a pas accordée.</summary>
public sealed class GraphPermissionDeniedException(string message) : GraphException(message);

/// <summary>Réseau absent, limitation (429) ou erreur serveur : transitoire.</summary>
public sealed class GraphUnavailableException(string message, Exception? inner = null) : GraphException(message, inner);

/// <summary>Client REST minimal pour Microsoft Graph v1.0.</summary>
public sealed class GraphClient(HttpClient http, IGraphTokenProvider tokens)
{
    public const string Root = "https://graph.microsoft.com/v1.0";

    public async Task<JsonNode?> GetAsync(string pathOrUrl, CancellationToken ct, string? prefer = null)
    {
        var url = pathOrUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? pathOrUrl : Root + pathOrUrl;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.GetTokenAsync(ct));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (prefer is not null) request.Headers.TryAddWithoutValidation("Prefer", prefer);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new GraphUnavailableException($"Microsoft Graph injoignable : {ex.Message}", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new GraphUnavailableException("Microsoft Graph : délai dépassé.", ex);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (response.IsSuccessStatusCode) return string.IsNullOrWhiteSpace(body) ? null : JsonNode.Parse(body);

            var code = (int)response.StatusCode;
            var detail = ErrorMessage(body);
            throw response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => new GraphAuthRequiredException($"Session Microsoft 365 refusée : {detail}"),
                HttpStatusCode.Forbidden => new GraphPermissionDeniedException($"Permission refusée par Microsoft 365 : {detail}"),
                HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout => new GraphUnavailableException($"Microsoft Graph limite les appels (HTTP {code})."),
                _ when code >= 500 => new GraphUnavailableException($"Microsoft Graph indisponible (HTTP {code})."),
                _ => new GraphException($"Microsoft Graph a refusé la requête (HTTP {code}) : {detail}"),
            };
        }
    }

    /// <summary>Parcourt les pages (@odata.nextLink) d'une collection.</summary>
    public async Task<List<JsonNode>> GetPagedAsync(string pathOrUrl, int maxPages, CancellationToken ct, string? prefer = null)
    {
        var items = new List<JsonNode>();
        string? next = pathOrUrl;
        for (int page = 0; next is not null && page < maxPages; page++)
        {
            var json = await GetAsync(next, ct, prefer);
            if (json?["value"] is JsonArray values) items.AddRange(values.Where(v => v is not null)!);
            next = json?["@odata.nextLink"]?.GetValue<string>();
        }
        return items;
    }

    private static string ErrorMessage(string body)
    {
        try { return JsonNode.Parse(body)?["error"]?["message"]?.GetValue<string>() ?? body; }
        catch { return body.Length > 200 ? body[..200] : body; }
    }
}
