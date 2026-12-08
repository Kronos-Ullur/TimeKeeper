using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;
using Kronos.Core.Services;

namespace Kronos.Infrastructure.Connectors;

/// <summary>
/// Azure DevOps Boards (API REST 7.1), authentification par PAT.
/// Azure DevOps n'a pas de journal de temps natif : le temps est ajouté au champ « Completed Work »
/// (et retiré de « Remaining Work »), avec un commentaire dans l'historique du ticket.
/// Si le processus n'a pas ces champs (ex. Basic, Scrum), seul le commentaire est ajouté.
/// </summary>
public sealed class AzureDevOpsConnector(HttpClient http, ConnectorConfig config) : ConnectorBase(http, config)
{
    private const string Api = "api-version=7.1";
    private const string CompletedWork = "Microsoft.VSTS.Scheduling.CompletedWork";
    private const string RemainingWork = "Microsoft.VSTS.Scheduling.RemainingWork";

    protected override AuthenticationHeaderValue Authorization => Basic("", Config.Secret);

    private string ProjectSegment => Uri.EscapeDataString(ProjectName);

    /// <summary>Nom du projet, même s'il a été saisi encodé (« Orano%20Audit5S »).</summary>
    private string ProjectName => Uri.UnescapeDataString(Config.Project.Trim());

    /// <summary>
    /// Les identifiants de work items sont uniques dans toute l'organisation : plusieurs connecteurs (un par projet) sur la
    /// même organisation verraient sinon chacun le même ticket, mis en cache une fois par connecteur.
    /// </summary>
    private bool BelongsToProject(RemoteWorkItem item) =>
        string.Equals(item.Project, ProjectName, StringComparison.OrdinalIgnoreCase);

    protected override async Task CheckAccessAsync(CancellationToken ct) =>
        await SendAsync(HttpMethod.Get, $"{BaseUrl}/_apis/projects/{ProjectSegment}?{Api}", null, ct);

    public override Task<IReadOnlyList<RemoteWorkItem>> FetchAssignedAsync(CancellationToken ct) =>
        WiqlAsync("""
            SELECT [System.Id] FROM WorkItems
            WHERE [System.TeamProject] = @project AND [System.AssignedTo] = @me
              AND [System.State] NOT IN ('Closed', 'Done', 'Removed', 'Resolved')
            ORDER BY [System.ChangedDate] DESC
            """, 50, ct);

    public override async Task<IReadOnlyList<RemoteWorkItem>> SearchAsync(string text, CancellationToken ct)
    {
        var trimmed = text.TrimStart('#');
        if (int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            try { return (await GetItemsAsync([id], ct)).Where(BelongsToProject).ToList(); }
            catch (ConnectorException) { return []; }
        }
        return await WiqlAsync($"""
            SELECT [System.Id] FROM WorkItems
            WHERE [System.TeamProject] = @project AND [System.Title] CONTAINS '{text.Replace("'", "''")}'
            ORDER BY [System.ChangedDate] DESC
            """, 20, ct);
    }

    private async Task<IReadOnlyList<RemoteWorkItem>> WiqlAsync(string query, int top, CancellationToken ct)
    {
        var json = await SendAsync(HttpMethod.Post, $"{BaseUrl}/{ProjectSegment}/_apis/wit/wiql?$top={top}&{Api}",
            Json(new { query }), ct);
        var ids = json?["workItems"]?.AsArray().Select(w => w!["id"]!.GetValue<int>()).ToList() ?? [];
        return ids.Count == 0 ? [] : await GetItemsAsync(ids, ct);
    }

    private async Task<IReadOnlyList<RemoteWorkItem>> GetItemsAsync(IReadOnlyList<int> ids, CancellationToken ct)
    {
        var json = await SendAsync(HttpMethod.Get,
            $"{BaseUrl}/_apis/wit/workitems?ids={string.Join(",", ids.Take(200))}" +
            $"&fields=System.Id,System.Title,System.State,System.TeamProject&{Api}", null, ct);
        return json?["value"]?.AsArray().Select(w => ToItem(w!)).ToList() ?? [];
    }

    public override Task<string> LogTimeAsync(string externalId, TimeEntry entry, CancellationToken ct) =>
        AdjustAsync(externalId, entry.Duration.TotalHours,
            $"Kronos : {DurationParser.Format(entry.Duration)} le {entry.Date:dd/MM/yyyy}" +
            (string.IsNullOrWhiteSpace(entry.Comment) ? "" : $" — {entry.Comment}"), ct);

    /// <summary>Pas de worklog dans Azure DevOps : on corrige les compteurs de la différence et on trace la correction.</summary>
    public override Task<string> UpdateTimeAsync(SentTime sent, TimeEntry entry, CancellationToken ct) =>
        AdjustAsync(sent.ExternalId, entry.Duration.TotalHours - sent.Duration.TotalHours,
            $"Kronos : correction — {DurationParser.Format(sent.Duration)} le {sent.Date:dd/MM/yyyy} → " +
            $"{DurationParser.Format(entry.Duration)} le {entry.Date:dd/MM/yyyy}" +
            (string.IsNullOrWhiteSpace(entry.Comment) ? "" : $" — {entry.Comment}"), ct);

    public override async Task DeleteTimeAsync(SentTime sent, CancellationToken ct)
    {
        try
        {
            await AdjustAsync(sent.ExternalId, -sent.Duration.TotalHours,
                $"Kronos : annulation de {DurationParser.Format(sent.Duration)} saisies le {sent.Date:dd/MM/yyyy}", ct);
        }
        catch (ConnectorException ex) when (IsStatus(ex, HttpStatusCode.NotFound))
        {
            // Work item supprimé : plus rien à retirer.
        }
    }

    /// <summary>Ajoute (ou retire) des heures au travail effectué, l'inverse au reste à faire, et commente.</summary>
    private async Task<string> AdjustAsync(string externalId, double deltaHours, string note, CancellationToken ct)
    {
        var item = await SendAsync(HttpMethod.Get, $"{BaseUrl}/_apis/wit/workitems/{externalId}?{Api}", null, ct);
        var fields = item?["fields"];
        var hours = Math.Round(deltaHours, 2);
        var history = WebUtility.HtmlEncode(note);

        var ops = new List<object>();
        if (hours != 0)
        {
            ops.Add(new { op = "add", path = $"/fields/{CompletedWork}", value = Math.Max(0, Math.Round(ReadDouble(fields, CompletedWork) + hours, 2)) });
            if (fields?[RemainingWork] is not null)
                ops.Add(new { op = "add", path = $"/fields/{RemainingWork}", value = Math.Max(0, Math.Round(ReadDouble(fields, RemainingWork) - hours, 2)) });
        }
        ops.Add(new { op = "add", path = "/fields/System.History", value = history });

        JsonNode? result;
        try
        {
            result = await PatchAsync(externalId, ops, ct);
        }
        catch (ConnectorException ex) when (ex.InnerException is HttpRequestException { StatusCode: HttpStatusCode.BadRequest })
        {
            // Champ de temps absent de ce type de ticket : on se limite au commentaire.
            result = await PatchAsync(externalId, [new { op = "add", path = "/fields/System.History", value = history }], ct);
        }
        return $"{externalId}@rev{result?["rev"]?.GetValue<int>()}";
    }

    public override async Task<RemoteWorkItem> CreateWorkItemAsync(string title, string? description, CancellationToken ct)
    {
        var ops = new List<object> { new { op = "add", path = "/fields/System.Title", value = title } };
        if (!string.IsNullOrWhiteSpace(description))
            ops.Add(new { op = "add", path = "/fields/System.Description", value = WebUtility.HtmlEncode(description) });

        var type = Uri.EscapeDataString(Config.DefaultWorkItemType);
        var json = await SendAsync(HttpMethod.Post, $"{BaseUrl}/{ProjectSegment}/_apis/wit/workitems/${type}?{Api}",
            Json(ops, "application/json-patch+json"), ct);
        return ToItem(json ?? throw new ConnectorException("Réponse Azure DevOps vide."));
    }

    private Task<JsonNode?> PatchAsync(string id, List<object> ops, CancellationToken ct) =>
        SendAsync(HttpMethod.Patch, $"{BaseUrl}/_apis/wit/workitems/{id}?{Api}", Json(ops, "application/json-patch+json"), ct);

    private RemoteWorkItem ToItem(JsonNode w)
    {
        var id = w["id"]!.GetValue<int>().ToString(CultureInfo.InvariantCulture);
        var f = w["fields"];
        var project = f?["System.TeamProject"]?.GetValue<string>() ?? ProjectName;
        return new RemoteWorkItem(
            id,
            f?["System.Title"]?.GetValue<string>() ?? "",
            project,
            f?["System.State"]?.GetValue<string>() ?? "",
            $"{BaseUrl}/{Uri.EscapeDataString(project)}/_workitems/edit/{id}");
    }

    private static double ReadDouble(JsonNode? fields, string name) =>
        fields?[name] is JsonValue v && v.TryGetValue<double>(out var d) ? d : 0;
}
