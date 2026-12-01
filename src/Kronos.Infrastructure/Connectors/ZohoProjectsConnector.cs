using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;

namespace Kronos.Infrastructure.Connectors;

/// <summary>
/// Zoho Projects (API REST « restapi »), OAuth 2.0 avec jeton de rafraîchissement.
/// Configuration : URL = hôte API du centre de données (https://projectsapi.zoho.eu…), Projet = ID du portail,
/// Utilisateur = Client ID, Jeton = Client Secret ; options RefreshToken, DefaultProjectId, BillStatus.
/// Le temps est enregistré comme « time log » de la tâche.
/// </summary>
/// <summary>Jetons d'accès Zoho en mémoire (durée de vie 1 h), partagés par les instances d'un même connecteur.</summary>
public sealed class ZohoTokenCache
{
    private readonly ConcurrentDictionary<Guid, (string Token, DateTime Expires)> _tokens = new();

    public bool TryGet(Guid connectorId, out string token)
    {
        token = "";
        if (!_tokens.TryGetValue(connectorId, out var entry) || entry.Expires <= DateTime.UtcNow) return false;
        token = entry.Token;
        return true;
    }

    public void Set(Guid connectorId, string token, DateTime expiresUtc) => _tokens[connectorId] = (token, expiresUtc);
    public void Invalidate(Guid connectorId) => _tokens.TryRemove(connectorId, out _);
}

public sealed partial class ZohoProjectsConnector(HttpClient http, ConnectorConfig config, ZohoTokenCache? tokens = null)
    : ConnectorBase(http, config)
{
    private readonly ZohoTokenCache _tokens = tokens ?? new ZohoTokenCache();
    public const string RefreshTokenOption = "RefreshToken";
    public const string DefaultProjectOption = "DefaultProjectId";
    public const string BillStatusOption = "BillStatus";
    public const string AccountsUrlOption = "AccountsUrl";

    public const string Scopes =
        "ZohoProjects.portals.READ,ZohoProjects.projects.READ,ZohoProjects.tasks.READ,ZohoProjects.tasks.CREATE," +
        "ZohoProjects.timesheets.CREATE,ZohoProjects.timesheets.UPDATE,ZohoProjects.timesheets.DELETE";

    [GeneratedRegex(@"/projects/(?<p>\d+)/tasks/(?<t>\d+)")]
    private static partial Regex TaskLink();

    protected override AuthenticationHeaderValue Authorization =>
        throw new NotSupportedException("Zoho utilise GetAuthorizationAsync.");

    private string ApiRoot => string.IsNullOrWhiteSpace(Config.BaseUrl) ? "https://projectsapi.zoho.com" : BaseUrl;
    private string Portal => Uri.EscapeDataString(Config.Project.Trim());

    /// <summary>accounts.zoho.xx correspondant à l'hôte API projectsapi.zoho.xx (surchargeable par l'option AccountsUrl).</summary>
    public static string AccountsUrl(ConnectorConfig config)
    {
        var overridden = config.Option(AccountsUrlOption);
        if (overridden.Length > 0) return overridden.TrimEnd('/');
        var api = string.IsNullOrWhiteSpace(config.BaseUrl) ? "https://projectsapi.zoho.com" : config.BaseUrl.Trim().TrimEnd('/');
        var uri = new Uri(api);
        var host = uri.Host.StartsWith("projectsapi.", StringComparison.OrdinalIgnoreCase) ? "accounts." + uri.Host["projectsapi.".Length..] : "accounts.zoho.com";
        return $"https://{host}";
    }

    protected override async Task<AuthenticationHeaderValue> GetAuthorizationAsync(CancellationToken ct)
    {
        if (!_tokens.TryGet(Config.Id, out var token))
        {
            DateTime expires;
            (token, expires) = await RefreshAsync(ct);
            _tokens.Set(Config.Id, token, expires);
        }
        return new AuthenticationHeaderValue("Zoho-oauthtoken", token);
    }

    private async Task<(string, DateTime)> RefreshAsync(CancellationToken ct)
    {
        var refresh = Config.Option(RefreshTokenOption);
        if (refresh.Length == 0)
            throw new ConnectorException($"{Config.Name} : aucun jeton de rafraîchissement. Générez un code « Self Client » et enregistrez le connecteur.");

        var json = await PostTokenAsync(RawHttp, Config, new Dictionary<string, string>
        {
            ["refresh_token"] = refresh,
            ["client_id"] = Config.UserName,
            ["client_secret"] = Config.Secret,
            ["grant_type"] = "refresh_token",
        }, ct);
        var token = Str(json["access_token"]) ?? throw new ConnectorException($"{Config.Name} : jeton d'accès absent de la réponse Zoho.");
        var lifetime = int.TryParse(Str(json["expires_in"]), out var s) ? s : 3600;
        return (token, DateTime.UtcNow.AddSeconds(lifetime - 120));
    }

    /// <summary>Échange un code « Self Client » (console API Zoho) contre un jeton de rafraîchissement durable.</summary>
    public static async Task<string> ExchangeGrantCodeAsync(HttpClient http, ConnectorConfig config, string code, CancellationToken ct)
    {
        var json = await PostTokenAsync(http, config, new Dictionary<string, string>
        {
            ["code"] = code.Trim(),
            ["client_id"] = config.UserName.Trim(),
            ["client_secret"] = config.Secret.Trim(),
            ["grant_type"] = "authorization_code",
        }, ct);
        return Str(json["refresh_token"])
               ?? throw new ConnectorException("Zoho n'a pas renvoyé de jeton de rafraîchissement (code déjà utilisé ou expiré ?).");
    }

    private static async Task<JsonNode> PostTokenAsync(HttpClient http, ConnectorConfig config, Dictionary<string, string> form, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.PostAsync($"{AccountsUrl(config)}/oauth/v2/token", new FormUrlEncodedContent(form), ct);
        }
        catch (HttpRequestException ex)
        {
            throw new ConnectorUnavailableException($"{config.Name} : serveur d'authentification Zoho injoignable.", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ConnectorUnavailableException($"{config.Name} : délai dépassé (authentification Zoho).", ex);
        }

        using (response)
        {
            if ((int)response.StatusCode >= 500) throw new ConnectorUnavailableException($"{config.Name} : authentification Zoho indisponible.");
            var body = await response.Content.ReadAsStringAsync(ct);
            JsonNode? json;
            try { json = JsonNode.Parse(body); }
            catch { json = null; }
            // Zoho renvoie souvent HTTP 200 avec un champ « error » (invalid_code, invalid_client…).
            if (json is null || json["error"] is not null || !response.IsSuccessStatusCode)
                throw new ConnectorException($"{config.Name} : authentification Zoho refusée ({Str(json?["error"]) ?? (int)response.StatusCode + ""}).");
            return json;
        }
    }

    /// <summary>Requête API avec un nouvel essai si le jeton d'accès a été révoqué entre-temps.</summary>
    private async Task<JsonNode?> CallAsync(HttpMethod method, string path, Dictionary<string, string>? form, CancellationToken ct)
    {
        // Le contenu est libéré avec la requête : on le recrée à chaque tentative.
        HttpContent? Body() => form is null ? null : new FormUrlEncodedContent(form);
        try
        {
            return await SendAsync(method, ApiRoot + path, Body(), ct);
        }
        catch (ConnectorException ex) when (IsStatus(ex, HttpStatusCode.Unauthorized))
        {
            _tokens.Invalidate(Config.Id);
            return await SendAsync(method, ApiRoot + path, Body(), ct);
        }
    }

    protected override async Task CheckAccessAsync(CancellationToken ct) => await ListPortalsAsync(ct);

    /// <summary>Sans portail renseigné, liste les portails accessibles pour aider à configurer le connecteur.</summary>
    public override async Task<string> TestConnectionAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(Config.Project)) return await base.TestConnectionAsync(ct);
        var portals = await ListPortalsAsync(ct);
        return portals.Count == 0
            ? "Connexion réussie ✓ — aucun portail accessible avec ce compte."
            : "Connexion réussie ✓ — portails : " + string.Join(", ", portals.Select(p => $"{p.Name} (ID {p.Id})")) +
              ". Recopiez l'ID dans le champ du portail.";
    }

    public async Task<IReadOnlyList<(string Id, string Name)>> ListPortalsAsync(CancellationToken ct)
    {
        var json = await CallAsync(HttpMethod.Get, "/restapi/portals/", null, ct);
        return (json?["portals"] as JsonArray ?? [])
            .Where(p => p is not null)
            .Select(p => (Str(p!["id_string"]) ?? Str(p["id"]) ?? "", Str(p["name"]) ?? ""))
            .ToList();
    }

    public override async Task<IReadOnlyList<RemoteWorkItem>> FetchAssignedAsync(CancellationToken ct)
    {
        RequirePortal();
        var json = await CallAsync(HttpMethod.Get, $"/restapi/portal/{Portal}/mytasks/?index=1&range=200", null, ct);
        return (json?["tasks"] as JsonArray ?? [])
            .Where(t => t is not null && !string.Equals(Str(t["completed"]), "true", StringComparison.OrdinalIgnoreCase))
            .Select(t => ToItem(t!))
            .Where(i => i is not null)
            .Select(i => i!)
            .ToList();
    }

    public override async Task<IReadOnlyList<RemoteWorkItem>> SearchAsync(string text, CancellationToken ct)
    {
        var term = text.Trim();
        return (await FetchAssignedAsync(ct))
            .Where(i => i.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                        (i.Reference?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false))
            .ToList();
    }

    public override async Task<string> LogTimeAsync(string externalId, TimeEntry entry, CancellationToken ct)
    {
        RequirePortal();
        var json = await CallAsync(HttpMethod.Post, LogsPath(externalId), LogForm(entry), ct);
        return ReadLogId(json) ?? "";
    }

    /// <summary>Modifie le log en place (API « Update Task Log »).</summary>
    public override async Task<string> UpdateTimeAsync(SentTime sent, TimeEntry entry, CancellationToken ct)
    {
        RequirePortal();
        if (string.IsNullOrEmpty(sent.RemoteId)) return await base.UpdateTimeAsync(sent, entry, ct);
        try
        {
            var form = LogForm(entry);
            if (string.IsNullOrWhiteSpace(entry.Comment) && !string.IsNullOrWhiteSpace(sent.Comment)) form["notes"] = "";
            var json = await CallAsync(HttpMethod.Post, LogPath(sent), form, ct);
            return ReadLogId(json) ?? sent.RemoteId;
        }
        catch (ConnectorException ex) when (IsStatus(ex, HttpStatusCode.NotFound))
        {
            return await LogTimeAsync(sent.ExternalId, entry, ct);
        }
    }

    public override Task DeleteTimeAsync(SentTime sent, CancellationToken ct)
    {
        RequirePortal();
        return string.IsNullOrEmpty(sent.RemoteId)
            ? throw new ConnectorException($"Log Zoho de {sent.ExternalId} sans identifiant : retirez-le à la main dans Zoho.")
            : IgnoreNotFoundAsync(() => CallAsync(HttpMethod.Delete, LogPath(sent), null, ct));
    }

    private string LogsPath(string externalId)
    {
        var (projectId, taskId) = SplitId(externalId);
        return $"/restapi/portal/{Portal}/projects/{projectId}/tasks/{taskId}/logs/";
    }

    private string LogPath(SentTime sent) => $"{LogsPath(sent.ExternalId)}{Uri.EscapeDataString(sent.RemoteId)}/";

    private Dictionary<string, string> LogForm(TimeEntry entry)
    {
        var minutes = (int)Math.Round(entry.Duration.TotalMinutes);
        var form = new Dictionary<string, string>
        {
            ["date"] = entry.Date.ToString("MM-dd-yyyy", CultureInfo.InvariantCulture),
            ["bill_status"] = Config.Option(BillStatusOption, "Billable"),
            ["hours"] = $"{minutes / 60:00}:{minutes % 60:00}",
        };
        if (!string.IsNullOrWhiteSpace(entry.Comment)) form["notes"] = entry.Comment;
        return form;
    }

    private static string? ReadLogId(JsonNode? json)
    {
        var log = (json?["timelogs"]?["tasklogs"] as JsonArray)?.FirstOrDefault();
        return Str(log?["id_string"]) ?? Str(log?["id"]);
    }

    public override async Task<RemoteWorkItem> CreateWorkItemAsync(string title, string? description, CancellationToken ct)
    {
        RequirePortal();
        var projectId = Config.Option(DefaultProjectOption);
        if (projectId.Length == 0) throw new ConnectorException("Renseignez l'ID du projet Zoho où créer les tâches.");

        var form = new Dictionary<string, string> { ["name"] = title };
        if (!string.IsNullOrWhiteSpace(description)) form["description"] = description;
        var json = await CallAsync(HttpMethod.Post, $"/restapi/portal/{Portal}/projects/{Uri.EscapeDataString(projectId)}/tasks/",
            form, ct);
        var task = (json?["tasks"] as JsonArray)?.FirstOrDefault() ?? throw new ConnectorException("Réponse Zoho sans tâche.");
        return ToItem(task, projectId) ?? throw new ConnectorException("Tâche Zoho créée mais illisible.");
    }

    /// <summary>
    /// Tâche Zoho → ticket Kronos. ExternalId = « projectId:taskId » (les deux sont requis pour saisir du temps) ;
    /// la clé lisible (ex. DC-T12) sert de référence affichée.
    /// </summary>
    internal static RemoteWorkItem? ToItem(JsonNode task, string? knownProjectId = null)
    {
        var taskId = Str(task["id_string"]) ?? Str(task["id"]);
        var projectId = Str(task["project"]?["id_string"]) ?? Str(task["project"]?["id"]) ?? knownProjectId;
        if (TaskLink().Match(Str(task["link"]?["self"]?["url"]) ?? "") is { Success: true } m)
        {
            projectId ??= m.Groups["p"].Value;
            taskId ??= m.Groups["t"].Value;
        }
        if (taskId is null || projectId is null) return null;

        return new RemoteWorkItem(
            $"{projectId}:{taskId}",
            Str(task["name"]) ?? "",
            Str(task["project"]?["name"]) ?? "",
            Str(task["status"]?["name"]) ?? "",
            "",
            Str(task["key"]));
    }

    internal static (string ProjectId, string TaskId) SplitId(string externalId)
    {
        var parts = externalId.Split(':');
        if (parts.Length != 2) throw new ConnectorException($"Identifiant de tâche Zoho invalide : {externalId}");
        return (Uri.EscapeDataString(parts[0]), Uri.EscapeDataString(parts[1]));
    }

    private void RequirePortal()
    {
        if (string.IsNullOrWhiteSpace(Config.Project)) throw new ConnectorException("Renseignez l'ID du portail Zoho Projects.");
    }

}
