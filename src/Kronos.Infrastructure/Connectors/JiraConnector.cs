using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;

namespace Kronos.Infrastructure.Connectors;

public enum JiraEdition
{
    /// <summary>Jira Cloud : API v3, e-mail + jeton d'API, texte au format ADF.</summary>
    Cloud,
    /// <summary>Jira Server / Data Center : API v2, Personal Access Token (Bearer) ou identifiant + mot de passe, texte brut.</summary>
    DataCenter,
}

/// <summary>Jira Cloud (API REST v3) ou Jira Server / Data Center (API REST v2).</summary>
public sealed partial class JiraConnector(HttpClient http, ConnectorConfig config, JiraEdition edition = JiraEdition.Cloud)
    : ConnectorBase(http, config)
{
    private const string Fields = "summary,status,project";

    private bool IsCloud => edition == JiraEdition.Cloud;
    private string Api => $"{BaseUrl}/rest/api/{(IsCloud ? 3 : 2)}";

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]+-\d+$")]
    private static partial Regex IssueKey();

    /// <summary>Data Center : sans identifiant, le secret est un Personal Access Token envoyé en Bearer.</summary>
    protected override AuthenticationHeaderValue Authorization =>
        IsCloud || !string.IsNullOrWhiteSpace(Config.UserName)
            ? Basic(Config.UserName.Trim(), Config.Secret)
            : new AuthenticationHeaderValue("Bearer", Config.Secret.Trim());

    private string ProjectClause
    {
        get
        {
            var keys = Config.Project.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return keys.Length == 0 ? "" : $" AND project in ({string.Join(",", keys.Select(Quote))})";
        }
    }

    protected override async Task CheckAccessAsync(CancellationToken ct) =>
        await SendAsync(HttpMethod.Get, $"{Api}/myself", null, ct);

    /// <summary>Tickets proposés : affectés à l'utilisateur et non terminés (catégorie de statut « Terminé » : Closed, Done, Resolved…).</summary>
    private const string OpenAndMine = "assignee = currentUser() AND statusCategory != Done";

    /// <summary>Seuls les tickets ouverts et affectés sont proposés : le cache est aligné sur cette liste.</summary>
    public override bool OffersOnlyAssigned => true;

    public override Task<IReadOnlyList<RemoteWorkItem>> FetchAssignedAsync(CancellationToken ct) =>
        SearchJqlAsync($"{OpenAndMine}{ProjectClause} ORDER BY updated DESC", 100, ct);

    /// <summary>
    /// Recherche limitée aux tickets ouverts et affectés. Une clé exacte (ABC-123) trouve aussi le ticket ouvert
    /// d'un collègue, pour imputer ponctuellement dessus.
    /// </summary>
    public override Task<IReadOnlyList<RemoteWorkItem>> SearchAsync(string text, CancellationToken ct)
    {
        var jql = IssueKey().IsMatch(text)
            ? $"key = {Quote(text.ToUpperInvariant())} AND statusCategory != Done"
            : $"{OpenAndMine} AND text ~ {Quote(text)}{ProjectClause} ORDER BY updated DESC";
        return SearchJqlAsync(jql, 20, ct);
    }

    private async Task<IReadOnlyList<RemoteWorkItem>> SearchJqlAsync(string jql, int max, CancellationToken ct)
    {
        var search = IsCloud ? "search/jql" : "search";
        var url = $"{Api}/{search}?jql={Uri.EscapeDataString(jql)}&fields={Fields}&maxResults={max}";
        JsonNode? json;
        try
        {
            json = await SendAsync(HttpMethod.Get, url, null, ct);
        }
        catch (ConnectorException ex) when (ex.InnerException is HttpRequestException { StatusCode: System.Net.HttpStatusCode.BadRequest })
        {
            return []; // JQL invalide (ex. clé de ticket inexistante) : aucun résultat
        }
        return json?["issues"]?.AsArray().Select(i => ToItem(i!)).ToList() ?? [];
    }

    public override async Task<string> LogTimeAsync(string externalId, TimeEntry entry, CancellationToken ct)
    {
        var json = await SendAsync(HttpMethod.Post,
            $"{Api}/issue/{Uri.EscapeDataString(externalId)}/worklog", Json(WorklogBody(entry)), ct);
        return json?["id"]?.GetValue<string>() ?? "";
    }

    /// <summary>Modifie le worklog en place (l'estimation restante est ajustée par Jira).</summary>
    public override async Task<string> UpdateTimeAsync(SentTime sent, TimeEntry entry, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(sent.RemoteId)) return await base.UpdateTimeAsync(sent, entry, ct);
        try
        {
            var json = await SendAsync(HttpMethod.Put, WorklogUrl(sent), Json(WorklogBody(entry, sent.Comment)), ct);
            return Str(json?["id"]) ?? sent.RemoteId;
        }
        catch (ConnectorException ex) when (IsStatus(ex, System.Net.HttpStatusCode.NotFound))
        {
            // Worklog supprimé à la main dans Jira : on le recrée.
            return await LogTimeAsync(sent.ExternalId, entry, ct);
        }
    }

    public override Task DeleteTimeAsync(SentTime sent, CancellationToken ct) =>
        string.IsNullOrEmpty(sent.RemoteId)
            ? throw new ConnectorException($"Worklog Jira de {sent.ExternalId} sans identifiant : retirez-le à la main dans Jira.")
            : IgnoreNotFoundAsync(() => SendAsync(HttpMethod.Delete, WorklogUrl(sent), null, ct));

    private string WorklogUrl(SentTime sent) =>
        $"{Api}/issue/{Uri.EscapeDataString(sent.ExternalId)}/worklog/{Uri.EscapeDataString(sent.RemoteId)}";

    private Dictionary<string, object> WorklogBody(TimeEntry entry, string? previousComment = null)
    {
        var started = entry.Start ?? entry.Date.ToDateTime(new TimeOnly(9, 0));
        var body = new Dictionary<string, object>
        {
            ["started"] = FormatJiraDate(started),
            ["timeSpentSeconds"] = Math.Max(60, (int)entry.Duration.TotalSeconds),
        };
        // Un commentaire vidé doit être effacé côté Jira, pas simplement omis.
        if (!string.IsNullOrWhiteSpace(entry.Comment) || !string.IsNullOrWhiteSpace(previousComment))
            body["comment"] = Text(entry.Comment);
        return body;
    }

    public override async Task<RemoteWorkItem> CreateWorkItemAsync(string title, string? description, CancellationToken ct)
    {
        var project = Config.Project.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? throw new ConnectorException("Renseignez une clé de projet Jira pour créer des tickets.");

        var fields = new Dictionary<string, object>
        {
            ["project"] = new { key = project },
            ["summary"] = title,
            ["issuetype"] = new { name = Config.DefaultWorkItemType },
        };
        if (!string.IsNullOrWhiteSpace(description)) fields["description"] = Text(description);

        var json = await SendAsync(HttpMethod.Post, $"{Api}/issue", Json(new { fields }), ct);
        var key = json?["key"]?.GetValue<string>() ?? throw new ConnectorException("Réponse Jira sans clé de ticket.");

        // Le ticket existe : la suite est faite au mieux, un échec est signalé sans annuler la création.
        var warnings = new List<string>();
        async Task<T?> Try<T>(string step, Func<Task<T?>> action)
        {
            try
            {
                return await action();
            }
            catch (Exception ex) when (ex is ConnectorException or ConnectorUnavailableException)
            {
                warnings.Add($"{step} : {ex.Message}");
                return default;
            }
        }

        await Try("affectation", async () => { await AssignToMeAsync(key, ct); return true; });
        var sprint = await Try("sprint", () => AddToActiveSprintAsync(project, key, ct));
        if (sprint == "") warnings.Add("aucun sprint actif trouvé pour le projet " + project);
        var status = await Try("passage en cours", () => StartProgressAsync(key, ct));

        var notice = warnings.Count == 0 ? null : "Ticket créé, mais " + string.Join(" ; ", warnings);
        return new RemoteWorkItem(key, title, project, status ?? "", $"{BaseUrl}/browse/{key}", Notice: notice);
    }

    private string? _myself;

    /// <summary>Identifiant de l'utilisateur connecté : accountId (Cloud) ou nom d'utilisateur (Data Center).</summary>
    private async Task<string> MyselfAsync(CancellationToken ct)
    {
        if (_myself is not null) return _myself;
        var me = await SendAsync(HttpMethod.Get, $"{Api}/myself", null, ct);
        return _myself = Str(me?[IsCloud ? "accountId" : "name"])
                         ?? throw new ConnectorException("utilisateur Jira introuvable.");
    }

    private async Task AssignToMeAsync(string key, CancellationToken ct)
    {
        var me = await MyselfAsync(ct);
        object body = IsCloud ? new { accountId = me } : new { name = me };
        await SendAsync(HttpMethod.Put, $"{Api}/issue/{Uri.EscapeDataString(key)}/assignee", Json(body), ct);
    }

    private string Agile => $"{BaseUrl}/rest/agile/1.0";

    /// <summary>Ajoute le ticket au sprint actif d'un tableau Scrum du projet ; "" si aucun sprint n'est actif.</summary>
    private async Task<string?> AddToActiveSprintAsync(string project, string key, CancellationToken ct)
    {
        var boards = await SendAsync(HttpMethod.Get,
            $"{Agile}/board?projectKeyOrId={Uri.EscapeDataString(project)}&type=scrum", null, ct);
        foreach (var board in boards?["values"]?.AsArray() ?? [])
        {
            var sprints = await SendAsync(HttpMethod.Get, $"{Agile}/board/{Str(board?["id"])}/sprint?state=active", null, ct);
            if (sprints?["values"]?.AsArray().FirstOrDefault() is not { } sprint) continue;
            await SendAsync(HttpMethod.Post, $"{Agile}/sprint/{Str(sprint["id"])}/issue", Json(new { issues = new[] { key } }), ct);
            return Str(sprint["name"]) ?? "";
        }
        return "";
    }

    [GeneratedRegex(@"progress|en cours", RegexOptions.IgnoreCase)]
    private static partial Regex InProgressName();

    /// <summary>
    /// Applique la transition vers « In Progress » : de préférence un statut nommé ainsi, sinon le premier
    /// statut de la catégorie « En cours » (indeterminate). Renvoie le nouveau statut.
    /// </summary>
    private async Task<string?> StartProgressAsync(string key, CancellationToken ct)
    {
        var url = $"{Api}/issue/{Uri.EscapeDataString(key)}/transitions";
        var transitions = (await SendAsync(HttpMethod.Get, url, null, ct))?["transitions"]?.AsArray()
            .OfType<JsonNode>()
            .Where(t => Str(t["to"]?["statusCategory"]?["key"]) == "indeterminate")
            .ToList() ?? [];
        var transition = transitions.FirstOrDefault(t => InProgressName().IsMatch(Str(t["to"]?["name"]) ?? ""))
                         ?? transitions.FirstOrDefault()
                         ?? throw new ConnectorException("aucune transition vers « In Progress » disponible.");
        await SendAsync(HttpMethod.Post, url, Json(new { transition = new { id = Str(transition["id"]) } }), ct);
        return Str(transition["to"]?["name"]);
    }

    private RemoteWorkItem ToItem(JsonNode issue)
    {
        var key = issue["key"]!.GetValue<string>();
        var f = issue["fields"];
        return new RemoteWorkItem(
            key,
            f?["summary"]?.GetValue<string>() ?? "",
            f?["project"]?["name"]?.GetValue<string>() ?? "",
            f?["status"]?["name"]?.GetValue<string>() ?? "",
            $"{BaseUrl}/browse/{key}");
    }

    /// <summary>Format attendu par Jira : 2026-11-27T09:00:00.000+0100.</summary>
    public static string FormatJiraDate(DateTime local)
    {
        var offset = TimeZoneInfo.Local.GetUtcOffset(local);
        var sign = offset < TimeSpan.Zero ? "-" : "+";
        offset = offset.Duration();
        return local.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture) + $"{sign}{offset.Hours:00}{offset.Minutes:00}";
    }

    /// <summary>Cloud attend l'Atlassian Document Format ; Server / Data Center, du texte brut.</summary>
    private object Text(string text) => IsCloud ? Adf(text) : text;

    /// <summary>Texte brut → Atlassian Document Format.</summary>
    private static object Adf(string text) => new
    {
        type = "doc",
        version = 1,
        content = text.Split('\n').Select(line => new
        {
            type = "paragraph",
            content = string.IsNullOrEmpty(line) ? Array.Empty<object>() : new object[] { new { type = "text", text = line } },
        }).ToArray(),
    };

    private static string Quote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
