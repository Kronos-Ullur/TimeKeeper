using Kronos.Core.Abstractions;
using Kronos.Core.Models;

namespace Kronos.Infrastructure.Connectors;

/// <summary>Registre des types d'outils : ajouter un outil revient à y enregistrer un descripteur.</summary>
public sealed class ConnectorRegistry(IEnumerable<IConnectorDescriptor> descriptors) : IConnectorRegistry
{
    private readonly IReadOnlyList<IConnectorDescriptor> _descriptors = descriptors.ToList();

    public IReadOnlyList<IConnectorDescriptor> Descriptors => _descriptors;

    public IConnectorDescriptor? Find(string type) =>
        _descriptors.FirstOrDefault(d => string.Equals(d.Type, type, StringComparison.OrdinalIgnoreCase));

    public IProjectConnector Create(ConnectorConfig config) =>
        (Find(config.Type) ?? throw new ConnectorException($"Type d'outil inconnu : « {config.Type} ».")).Create(config);

    /// <summary>Descripteurs fournis avec Kronos.</summary>
    public static IReadOnlyList<IConnectorDescriptor> BuiltIn(HttpClient http) =>
    [
        new JiraDescriptor(http),
        new JiraDataCenterDescriptor(http),
        new AzureDevOpsDescriptor(http),
        new KantreeDescriptor(http),
        new ZohoProjectsDescriptor(http, new ZohoTokenCache()),
    ];
}

public static class HttpClients
{
    public static HttpClient CreateDefault() => new() { Timeout = TimeSpan.FromSeconds(20) };
}

/// <summary>Comportements communs : validation des champs obligatoires et de l'URL https.</summary>
public abstract class ConnectorDescriptorBase : IConnectorDescriptor
{
    public abstract string Type { get; }
    public abstract string DisplayName { get; }
    public abstract string Help { get; }
    public abstract IReadOnlyList<ConnectorField> Fields { get; }
    public abstract IProjectConnector Create(ConnectorConfig config);

    public virtual string? Validate(ConnectorConfig config)
    {
        foreach (var field in Fields.Where(f => f.Required && f.Kind != ConnectorFieldKind.Transient))
            if (string.IsNullOrWhiteSpace(config.GetValue(field.Key)))
                return $"« {field.Label} » est obligatoire.";

        if (!Uri.TryCreate(config.BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return "L'URL doit être une adresse https valide.";
        return null;
    }

    public virtual Task PrepareAsync(ConnectorConfig config, IReadOnlyDictionary<string, string> transientValues, CancellationToken ct) =>
        Task.CompletedTask;

    public virtual string? Status(ConnectorConfig config) => null;

    public override string ToString() => DisplayName;

    protected static ConnectorField WorkItemTypeField =>
        new(ConnectorConfig.WorkItemTypeKey, "Type de ticket créé depuis Kronos", DefaultValue: "Task", Hint: "Ex. Task, Tâche, Bug, User Story");
}

public sealed class JiraDescriptor(HttpClient http) : ConnectorDescriptorBase
{
    public const string TypeId = "jira";
    public override string Type => TypeId;
    public override string DisplayName => "Jira Cloud";
    public override string Help =>
        "Jeton : id.atlassian.com → Sécurité → Créer un jeton d'API. Le temps est envoyé en worklog sur le ticket.";

    public override IReadOnlyList<ConnectorField> Fields { get; } =
    [
        new(ConnectorConfig.BaseUrlKey, "URL du site", Required: true, Hint: "https://votre-site.atlassian.net"),
        new(ConnectorConfig.UserNameKey, "E-mail du compte", Required: true),
        new(ConnectorConfig.SecretKey, "Jeton d'API", ConnectorFieldKind.Secret, Required: true),
        new(ConnectorConfig.ProjectKey, "Clé(s) de projet, séparées par des virgules", Hint: "Vide = tous les projets"),
        WorkItemTypeField,
    ];

    public override IProjectConnector Create(ConnectorConfig config) => new JiraConnector(http, config);
}

public sealed class JiraDataCenterDescriptor(HttpClient http) : ConnectorDescriptorBase
{
    public const string TypeId = "jira-datacenter";
    public override string Type => TypeId;
    public override string DisplayName => "Jira Server / Data Center (interne)";
    public override string Help =>
        "Pour un Jira hébergé par l'entreprise. Jeton : avatar → Profil → Personal Access Tokens → Créer un jeton " +
        "(laissez l'identifiant vide). Si les jetons ne sont pas activés, indiquez votre identifiant et votre mot de passe. " +
        "Le temps est envoyé en worklog sur le ticket.";

    public override IReadOnlyList<ConnectorField> Fields { get; } =
    [
        new(ConnectorConfig.BaseUrlKey, "URL du Jira", Required: true, Hint: "https://jira.mon-entreprise.com"),
        new(ConnectorConfig.SecretKey, "Personal Access Token (ou mot de passe)", ConnectorFieldKind.Secret, Required: true),
        new(ConnectorConfig.UserNameKey, "Identifiant", Hint: "Vide avec un Personal Access Token ; requis avec un mot de passe"),
        new(ConnectorConfig.ProjectKey, "Clé(s) de projet, séparées par des virgules", Hint: "Vide = tous les projets"),
        WorkItemTypeField,
    ];

    public override IProjectConnector Create(ConnectorConfig config) => new JiraConnector(http, config, JiraEdition.DataCenter);
}

public sealed class AzureDevOpsDescriptor(HttpClient http) : ConnectorDescriptorBase
{
    public const string TypeId = "azure-devops";
    public override string Type => TypeId;
    public override string DisplayName => "Azure DevOps Boards";
    public override string Help =>
        "PAT avec la portée « Work Items (Read & Write) ». Le temps est ajouté à « Completed Work » (déduit de « Remaining Work ») " +
        "avec un commentaire dans l'historique ; sans ces champs, seul le commentaire est ajouté.";

    public override IReadOnlyList<ConnectorField> Fields { get; } =
    [
        new(ConnectorConfig.BaseUrlKey, "URL de l'organisation", Required: true, Hint: "https://dev.azure.com/organisation"),
        new(ConnectorConfig.ProjectKey, "Nom du projet", Required: true),
        new(ConnectorConfig.SecretKey, "Personal Access Token", ConnectorFieldKind.Secret, Required: true),
        WorkItemTypeField,
    ];

    public override IProjectConnector Create(ConnectorConfig config) => new AzureDevOpsConnector(http, config);
}

public sealed class KantreeDescriptor(HttpClient http) : ConnectorDescriptorBase
{
    public const string TypeId = "kantree";
    public override string Type => TypeId;
    public override string DisplayName => "Kantree";
    public override string Help =>
        "L'API Kantree n'expose pas de saisie de temps : Kronos commente la carte (durée, date, commentaire) et, si vous indiquez " +
        "un champ numérique, y cumule les heures. Les cartes ouvertes des espaces indiqués sont proposées.";

    public override IReadOnlyList<ConnectorField> Fields { get; } =
    [
        new(ConnectorConfig.BaseUrlKey, "URL (kantree.io ou votre domaine Enterprise)", Required: true, DefaultValue: "https://kantree.io"),
        new(ConnectorConfig.SecretKey, "Clé d'API personnelle (Compte → Développeur)", ConnectorFieldKind.Secret, Required: true),
        new(ConnectorConfig.ProjectKey, "ID d'espace(s), séparés par des virgules", Required: true),
        new(KantreeConnector.TimeFieldOption, "Champ numérique où cumuler les heures (facultatif)", Hint: "Ex. « Temps passé »"),
    ];

    public override IProjectConnector Create(ConnectorConfig config) => new KantreeConnector(http, config);
}

public sealed class ZohoProjectsDescriptor(HttpClient http, ZohoTokenCache tokens) : ConnectorDescriptorBase
{
    public const string TypeId = "zoho-projects";
    public const string GrantCodeField = "GrantCode";

    public override string Type => TypeId;
    public override string DisplayName => "Zoho Projects";
    public override string Help =>
        "Console API Zoho de votre centre de données (api-console.zoho.eu, .com…) → Self Client : copiez Client ID et Secret, " +
        $"puis « Generate Code » avec les scopes {ZohoProjectsConnector.Scopes} et collez le code avant d'enregistrer " +
        "(valable quelques minutes). Le temps est envoyé en time log de la tâche.";

    public override IReadOnlyList<ConnectorField> Fields { get; } =
    [
        new(ConnectorConfig.BaseUrlKey, "Hôte API du centre de données", Required: true, DefaultValue: "https://projectsapi.zoho.com",
            Hint: "https://projectsapi.zoho.eu, .in, .com.au…"),
        new(ConnectorConfig.UserNameKey, "Client ID (Self Client)", Required: true),
        new(ConnectorConfig.SecretKey, "Client Secret", ConnectorFieldKind.Secret, Required: true),
        new(GrantCodeField, "Code « Self Client » (à générer pour la première connexion)", ConnectorFieldKind.Transient),
        new(ConnectorConfig.ProjectKey, "ID du portail", Hint: "Laissez vide puis « Tester » pour lister vos portails"),
        new(ZohoProjectsConnector.DefaultProjectOption, "ID du projet où créer les tâches (facultatif)"),
        new(ZohoProjectsConnector.BillStatusOption, "Statut de facturation des temps", ConnectorFieldKind.Choice,
            DefaultValue: "Billable", Choices: ["Billable", "Non Billable"]),
    ];

    public override async Task PrepareAsync(ConnectorConfig config, IReadOnlyDictionary<string, string> transientValues, CancellationToken ct)
    {
        if (!transientValues.TryGetValue(GrantCodeField, out var code) || string.IsNullOrWhiteSpace(code)) return;
        var refresh = await ZohoProjectsConnector.ExchangeGrantCodeAsync(http, config, code, ct);
        config.Options[ZohoProjectsConnector.RefreshTokenOption] = refresh;
        tokens.Invalidate(config.Id);
    }

    public override string? Status(ConnectorConfig config) =>
        config.Option(ZohoProjectsConnector.RefreshTokenOption).Length > 0
            ? "✓ Jeton de rafraîchissement enregistré (un nouveau code n'est nécessaire qu'en cas de révocation)."
            : "⚠ Aucun jeton : générez un code « Self Client » et collez-le avant d'enregistrer.";

    public override IProjectConnector Create(ConnectorConfig config) => new ZohoProjectsConnector(http, config, tokens);
}
