namespace Kronos.Core.Models;

public enum AiSessionStatus
{
    New = 0,
    Assigned = 1,
    Ignored = 2,
}

/// <summary>
/// Temps de travail d'un agent d'IA sur un dossier / une branche, pour une journée.
/// Les sessions lues automatiquement (Claude Code) sont découpées par jour et par branche ;
/// celles déclarées en ligne de commande (Copilot, autres agents) sont reprises telles quelles.
/// </summary>
public sealed class AiSession
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Nom affiché de l'outil (« Claude Code », « GitHub Copilot »…).</summary>
    public string Tool { get; set; } = "";

    /// <summary>Identifiant stable de ce morceau de session : évite les doublons entre deux lectures.</summary>
    public string ExternalId { get; set; } = "";

    /// <summary>Session d'origine (outil + identifiant), commune à tous ses morceaux.</summary>
    public string SessionKey { get; set; } = "";

    public DateTime Start { get; set; }
    public DateTime End { get; set; }

    /// <summary>Temps actif : écarts entre deux échanges, hors pauses plus longues que le seuil d'inactivité.</summary>
    public TimeSpan Active { get; set; }

    public string Folder { get; set; } = "";
    public string Branch { get; set; } = "";
    public string Title { get; set; } = "";

    /// <summary>Référence de ticket reconnue (branche, titre ou déclarée), à confirmer par l'utilisateur.</summary>
    public string? TicketHint { get; set; }

    public AiSessionStatus Status { get; set; }
    public Guid? TimeEntryId { get; set; }

    public string FolderName => string.IsNullOrWhiteSpace(Folder)
        ? ""
        : Path.GetFileName(Folder.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : Folder;
}

/// <summary>Un échange observé dans l'historique d'un agent (message, réponse, appel d'outil).</summary>
public sealed record AiActivityEvent(string Tool, string SessionKey, DateTime At, string? Folder, string? Branch);

/// <summary>Résultat d'une lecture incrémentale : nouveaux échanges et titres de session connus.</summary>
public sealed record AiActivityBatch(IReadOnlyList<AiActivityEvent> Events, IReadOnlyDictionary<string, string> Titles)
{
    public static AiActivityBatch Empty { get; } = new([], new Dictionary<string, string>());
}

/// <summary>Temps déclaré par un agent ou un script (commande kronos-cli).</summary>
public sealed record AiWorkReport(
    string Tool,
    DateTime Start,
    TimeSpan Duration,
    string? Ticket = null,
    string? Branch = null,
    string? Folder = null,
    string? Summary = null,
    string? SessionId = null);

public sealed class AiTrackingSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>Lecture automatique de l'historique local de Claude Code.</summary>
    public bool ClaudeCode { get; set; } = true;

    /// <summary>Dossier des projets Claude Code ; vide = %USERPROFILE%\.claude\projects (ou CLAUDE_CONFIG_DIR).</summary>
    public string ClaudeProjectsFolder { get; set; } = "";

    /// <summary>Au-delà de cet écart entre deux échanges, on considère que l'agent ne travaillait plus.</summary>
    public int IdleGapMinutes { get; set; } = 5;

    /// <summary>Les sessions plus courtes ne sont pas proposées à l'imputation.</summary>
    public int MinimumMinutes { get; set; } = 2;
}
