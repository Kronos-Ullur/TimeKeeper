using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;
using Kronos.Core.Services;

namespace Kronos.Infrastructure.Connectors;

/// <summary>
/// Kantree (API 1.0, clé d'API personnelle). L'API publique n'expose pas de saisie de temps :
/// Kronos ajoute un commentaire horodaté sur la carte et, si un champ numérique est configuré
/// (option « TimeField », en heures), l'incrémente.
/// Configuration : URL = https://kantree.io (ou votre domaine Enterprise), Projet = ID(s) d'espace(s) séparés par des virgules.
/// </summary>
public sealed class KantreeConnector(HttpClient http, ConnectorConfig config) : ConnectorBase(http, config)
{
    public const string TimeFieldOption = "TimeField";
    private const int PageSize = 100;

    private static readonly HashSet<string> ClosedStates = new(StringComparer.OrdinalIgnoreCase) { "completed", "closed", "dropped" };

    private readonly Dictionary<string, JsonNode?> _projects = [];

    protected override AuthenticationHeaderValue Authorization => Basic(Config.Secret, "");

    private string Root => (string.IsNullOrWhiteSpace(Config.BaseUrl) ? "https://kantree.io" : BaseUrl) + "/api/1.0";

    private IEnumerable<string> ProjectIds =>
        Config.Project.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    protected override async Task CheckAccessAsync(CancellationToken ct)
    {
        await SendAsync(HttpMethod.Get, $"{Root}/me", null, ct);
        foreach (var id in ProjectIds) await GetProjectAsync(id, ct);
    }

    public override async Task<IReadOnlyList<RemoteWorkItem>> FetchAssignedAsync(CancellationToken ct)
    {
        var items = new List<RemoteWorkItem>();
        foreach (var projectId in ProjectIds)
        {
            var project = await GetProjectAsync(projectId, ct);
            var projectName = Str(project?["name"]) ?? projectId;
            var json = await SendAsync(HttpMethod.Get,
                $"{Root}/projects/{Uri.EscapeDataString(projectId)}/cards?with_archived=false&per_page={PageSize}&page=1", null, ct);
            items.AddRange(Cards(json)
                .Where(c => !ClosedStates.Contains(Str(c["state"]) ?? ""))
                .Select(c => ToItem(c, projectName)));
        }
        return items;
    }

    public override async Task<IReadOnlyList<RemoteWorkItem>> SearchAsync(string text, CancellationToken ct)
    {
        var term = text.Trim().TrimStart('#');
        return (await FetchAssignedAsync(ct))
            .Where(i => i.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(i.Reference?.TrimStart('#'), term, StringComparison.OrdinalIgnoreCase) ||
                        i.ExternalId == term)
            .ToList();
    }

    public override Task<string> LogTimeAsync(string externalId, TimeEntry entry, CancellationToken ct) =>
        AdjustAsync(externalId, entry.Duration.TotalHours,
            $"⏱ Kronos : {DurationParser.Format(entry.Duration)} le {entry.Date:dd/MM/yyyy}", entry.Comment, ct);

    /// <summary>Corrige le champ de temps de la différence et laisse un commentaire de correction.</summary>
    public override Task<string> UpdateTimeAsync(SentTime sent, TimeEntry entry, CancellationToken ct) =>
        AdjustAsync(sent.ExternalId, entry.Duration.TotalHours - sent.Duration.TotalHours,
            $"⏱ Kronos : correction — {DurationParser.Format(sent.Duration)} le {sent.Date:dd/MM/yyyy} → " +
            $"{DurationParser.Format(entry.Duration)} le {entry.Date:dd/MM/yyyy}", entry.Comment, ct);

    public override Task DeleteTimeAsync(SentTime sent, CancellationToken ct) =>
        IgnoreNotFoundAsync(() => AdjustAsync(sent.ExternalId, -sent.Duration.TotalHours,
            $"⏱ Kronos : annulation de {DurationParser.Format(sent.Duration)} saisies le {sent.Date:dd/MM/yyyy}", "", ct));

    private async Task<string> AdjustAsync(string externalId, double deltaHours, string title, string comment, CancellationToken ct)
    {
        var card = Uri.EscapeDataString(externalId);
        var field = Config.Option(TimeFieldOption);
        var fieldNote = "";

        if (field.Length > 0 && Math.Round(deltaHours, 2) != 0)
        {
            try
            {
                var json = await SendAsync(HttpMethod.Get, $"{Root}/cards/{card}", null, ct);
                var current = ReadNumber(json, field);
                var total = Math.Max(0, Math.Round(current + deltaHours, 2));
                await SendAsync(HttpMethod.Post, $"{Root}/cards/{card}/attributes",
                    Json(new { attributes = new Dictionary<string, object> { [field] = total } }), ct);
                fieldNote = $" (total « {field} » : {total.ToString("0.##", CultureInfo.GetCultureInfo("fr-FR"))} h)";
            }
            catch (ConnectorException ex) when (IsStatus(ex, HttpStatusCode.BadRequest) || IsStatus(ex, HttpStatusCode.NotFound))
            {
                fieldNote = $" (champ « {field} » introuvable ou non numérique : non mis à jour)";
            }
        }

        var message = title + fieldNote + (string.IsNullOrWhiteSpace(comment) ? "" : "\n" + comment);
        var result = await SendAsync(HttpMethod.Post, $"{Root}/cards/{card}/comments", Json(new { message }), ct);
        return Str(result?["id"]) is { } id ? $"comment:{id}" : $"card:{externalId}";
    }

    public override async Task<RemoteWorkItem> CreateWorkItemAsync(string title, string? description, CancellationToken ct)
    {
        var projectId = ProjectIds.FirstOrDefault() ?? throw new ConnectorException("Renseignez l'ID de l'espace Kantree pour créer des cartes.");
        var project = await GetProjectAsync(projectId, ct);
        var parent = Str(project?["top_level_card_id"]) ?? throw new ConnectorException("Espace Kantree sans carte racine (top_level_card_id).");

        var card = await SendAsync(HttpMethod.Post, $"{Root}/cards/{Uri.EscapeDataString(parent)}/children", Json(new { title }), ct)
                   ?? throw new ConnectorException("Réponse Kantree vide.");
        if (!string.IsNullOrWhiteSpace(description) && Str(card["id"]) is { } id)
            await SendAsync(HttpMethod.Post, $"{Root}/cards/{id}/comments", Json(new { message = description }), ct);
        return ToItem(card, Str(project?["name"]) ?? projectId);
    }

    private async Task<JsonNode?> GetProjectAsync(string projectId, CancellationToken ct)
    {
        if (!_projects.TryGetValue(projectId, out var project))
            _projects[projectId] = project = await SendAsync(HttpMethod.Get, $"{Root}/projects/{Uri.EscapeDataString(projectId)}", null, ct);
        return project;
    }

    /// <summary>La liste peut être un tableau JSON ou un objet enveloppe selon les versions.</summary>
    internal static IEnumerable<JsonNode> Cards(JsonNode? json) =>
        (json as JsonArray ?? json?["cards"] as JsonArray ?? json?["items"] as JsonArray ?? [])
        .Where(c => c is not null)!;

    internal static RemoteWorkItem ToItem(JsonNode card, string projectName)
    {
        var id = Str(card["id"]) ?? throw new ConnectorException("Carte Kantree sans identifiant.");
        var reference = Str(card["ref"]);
        return new RemoteWorkItem(
            id,
            Str(card["title"]) ?? "",
            projectName,
            Str(card["state"]) ?? "",
            Str(card["url"]) ?? "",
            string.IsNullOrWhiteSpace(reference) ? null : $"#{reference.TrimStart('#')}");
    }

    /// <summary>Valeur numérique d'un champ (attributs = tableau {name, value} ou objet nom → valeur).</summary>
    internal static double ReadNumber(JsonNode? card, string field)
    {
        JsonNode? value = null;
        switch (card?["attributes"])
        {
            case JsonArray array:
                value = array.FirstOrDefault(a => string.Equals(Str(a?["name"]), field, StringComparison.OrdinalIgnoreCase))?["value"];
                break;
            case JsonObject obj:
                value = obj.FirstOrDefault(kv => string.Equals(kv.Key, field, StringComparison.OrdinalIgnoreCase)).Value;
                break;
        }
        return double.TryParse(Str(value)?.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
    }
}
