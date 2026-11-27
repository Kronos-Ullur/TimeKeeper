using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;

namespace Kronos.Infrastructure.Connectors;

/// <summary>Jira Cloud (API REST v3), authentification e-mail + jeton d'API.</summary>
public sealed partial class JiraConnector(HttpClient http, ConnectorConfig config) : ConnectorBase(http, config)
{
    private const string Fields = "summary,status,project";

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]+-\d+$")]
    private static partial Regex IssueKey();

    protected override AuthenticationHeaderValue Authorization => Basic(Config.UserName, Config.Secret);

    private string ProjectClause
    {
        get
        {
            var keys = Config.Project.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return keys.Length == 0 ? "" : $" AND project in ({string.Join(",", keys.Select(Quote))})";
        }
    }

    protected override async Task CheckAccessAsync(CancellationToken ct) =>
        await SendAsync(HttpMethod.Get, $"{BaseUrl}/rest/api/3/myself", null, ct);

    public override Task<IReadOnlyList<RemoteWorkItem>> FetchAssignedAsync(CancellationToken ct) =>
        SearchJqlAsync($"assignee = currentUser() AND statusCategory != Done{ProjectClause} ORDER BY updated DESC", 50, ct);

    public override Task<IReadOnlyList<RemoteWorkItem>> SearchAsync(string text, CancellationToken ct)
    {
        var jql = IssueKey().IsMatch(text)
            ? $"key = {Quote(text.ToUpperInvariant())}"
            : $"text ~ {Quote(text)}{ProjectClause} ORDER BY updated DESC";
        return SearchJqlAsync(jql, 20, ct);
    }

    private async Task<IReadOnlyList<RemoteWorkItem>> SearchJqlAsync(string jql, int max, CancellationToken ct)
    {
        var url = $"{BaseUrl}/rest/api/3/search/jql?jql={Uri.EscapeDataString(jql)}&fields={Fields}&maxResults={max}";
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
        var started = entry.Start ?? entry.Date.ToDateTime(new TimeOnly(9, 0));
        var body = new Dictionary<string, object>
        {
            ["started"] = FormatJiraDate(started),
            ["timeSpentSeconds"] = Math.Max(60, (int)entry.Duration.TotalSeconds),
        };
        if (!string.IsNullOrWhiteSpace(entry.Comment)) body["comment"] = Adf(entry.Comment);

        var json = await SendAsync(HttpMethod.Post,
            $"{BaseUrl}/rest/api/3/issue/{Uri.EscapeDataString(externalId)}/worklog", Json(body), ct);
        return json?["id"]?.GetValue<string>() ?? "";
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
        if (!string.IsNullOrWhiteSpace(description)) fields["description"] = Adf(description);

        var json = await SendAsync(HttpMethod.Post, $"{BaseUrl}/rest/api/3/issue", Json(new { fields }), ct);
        var key = json?["key"]?.GetValue<string>() ?? throw new ConnectorException("Réponse Jira sans clé de ticket.");
        return new RemoteWorkItem(key, title, project, "", $"{BaseUrl}/browse/{key}");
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
