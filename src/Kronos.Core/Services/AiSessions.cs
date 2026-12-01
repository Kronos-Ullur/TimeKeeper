using System.Text.RegularExpressions;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;

namespace Kronos.Core.Services;

/// <summary>Repère des références de ticket dans un nom de branche ou un titre.</summary>
public static partial class TicketReferences
{
    // Jira / Zoho : ABC-123, DC-T12
    [GeneratedRegex(@"(?<![A-Za-z0-9])([A-Za-z][A-Za-z0-9]+-[A-Za-z]?\d+)(?![A-Za-z0-9])")]
    private static partial Regex KeyPattern();

    // Azure DevOps / Kantree : AB#123, #482
    [GeneratedRegex(@"(?:AB)?#(\d+)")]
    private static partial Regex HashPattern();

    // Branche du type feature/12345-login ou users/dev/12345
    [GeneratedRegex(@"(?:^|[/_-])(\d{2,})(?=$|[/_-])")]
    private static partial Regex NumberSegment();

    /// <summary>Références candidates, de la plus spécifique à la plus vague.</summary>
    public static IReadOnlyList<string> Extract(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text is "HEAD") return [];
        var found = new List<string>();
        foreach (Match m in KeyPattern().Matches(text)) found.Add(m.Groups[1].Value.ToUpperInvariant());
        foreach (Match m in HashPattern().Matches(text)) found.Add(m.Groups[1].Value);
        foreach (Match m in NumberSegment().Matches(text)) found.Add(m.Groups[1].Value);
        return found.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}

/// <summary>
/// Temps de travail des agents d'IA : agrège l'historique lu (Claude Code) ou déclaré (commande),
/// reconnaît le ticket à partir de la branche, puis l'impute après validation comme une saisie normale.
/// </summary>
public sealed class AiSessionService(IAiSessionRepository store, IWorkItemRepository workItems, TimeEntryService entries, IClock clock)
{
    public event EventHandler? SessionsChanged;

    /// <summary>Intègre de nouveaux échanges ; renvoie le nombre de sessions créées.</summary>
    public async Task<int> IngestAsync(AiActivityBatch batch, AiTrackingSettings settings, CancellationToken ct = default)
    {
        if (batch.Events.Count == 0 && batch.Titles.Count == 0) return 0;
        var idle = TimeSpan.FromMinutes(Math.Max(1, settings.IdleGapMinutes));

        var dates = batch.Events.Select(e => DateOnly.FromDateTime(e.At)).DefaultIfEmpty(DateOnly.FromDateTime(clock.Now)).ToList();
        var known = (await store.GetAiSessionsAsync(dates.Min().AddDays(-1), dates.Max().AddDays(1))).ToList();
        var dirty = new HashSet<AiSession>();
        int created = 0;

        foreach (var session in batch.Events.GroupBy(e => e.SessionKey))
        {
            ct.ThrowIfCancellationRequested();
            DateTime? last = known.Where(k => k.SessionKey == session.Key).Select(k => (DateTime?)k.End).Max();

            foreach (var e in session.OrderBy(e => e.At))
            {
                if (last is { } previous && e.At <= previous) continue; // déjà intégré

                // « HEAD » = pas de branche (HEAD détaché ou dépôt vide) : sans intérêt pour l'utilisateur.
                var branch = string.IsNullOrWhiteSpace(e.Branch) || e.Branch.Trim() == "HEAD" ? "" : e.Branch.Trim();
                var baseId = $"{session.Key}:{e.At:yyyyMMdd}:{branch}";
                var target = known.Where(k => k.ExternalId == baseId || k.ExternalId.StartsWith(baseId + "#", StringComparison.Ordinal))
                    .MaxBy(k => k.End);

                if (target is null || target.Status != AiSessionStatus.New)
                {
                    // Nouveau jour, nouvelle branche, ou suite d'une session déjà imputée.
                    var parts = known.Count(k => k.ExternalId == baseId || k.ExternalId.StartsWith(baseId + "#", StringComparison.Ordinal));
                    target = new AiSession
                    {
                        Tool = e.Tool,
                        SessionKey = session.Key,
                        ExternalId = parts == 0 ? baseId : $"{baseId}#{parts + 1}",
                        Start = e.At,
                        End = e.At,
                        Folder = e.Folder ?? "",
                        Branch = branch,
                        Title = batch.Titles.GetValueOrDefault(session.Key, ""),
                    };
                    known.Add(target);
                    created++;
                }

                var gap = last is { } l ? e.At - l : TimeSpan.Zero;
                if (gap > TimeSpan.Zero && gap <= idle) target.Active += gap;
                if (e.At > target.End) target.End = e.At;
                if (string.IsNullOrWhiteSpace(target.Folder) && !string.IsNullOrWhiteSpace(e.Folder)) target.Folder = e.Folder;
                last = e.At;
                dirty.Add(target);
            }
        }

        // Titres générés par l'agent : connus parfois après les échanges.
        foreach (var (key, title) in batch.Titles)
            foreach (var s in known.Where(k => k.SessionKey == key && k.Status == AiSessionStatus.New && k.Title != title))
            {
                s.Title = title;
                dirty.Add(s);
            }

        foreach (var s in dirty)
        {
            s.TicketHint ??= TicketReferences.Extract(s.Branch).Concat(TicketReferences.Extract(s.Title)).FirstOrDefault();
            await store.SaveAiSessionAsync(s);
        }
        if (dirty.Count > 0) SessionsChanged?.Invoke(this, EventArgs.Empty);
        return created;
    }

    /// <summary>Temps déclaré par un agent : une session par identifiant (une nouvelle déclaration la met à jour).</summary>
    public async Task<AiSession> ReportAsync(AiWorkReport report)
    {
        if (report.Duration <= TimeSpan.Zero) throw new ArgumentException("La durée doit être positive.", nameof(report));
        var tool = string.IsNullOrWhiteSpace(report.Tool) ? "IA" : report.Tool.Trim();
        var key = $"{Slug(tool)}:{(string.IsNullOrWhiteSpace(report.SessionId) ? Guid.NewGuid().ToString("N") : report.SessionId.Trim())}";
        var date = DateOnly.FromDateTime(report.Start);

        var session = (await store.GetAiSessionsAsync(date.AddDays(-7), date.AddDays(1))).FirstOrDefault(s => s.ExternalId == key)
                      ?? new AiSession { Tool = tool, ExternalId = key, SessionKey = key };
        if (session.Status != AiSessionStatus.New)
            throw new InvalidOperationException("Cette session a déjà été imputée ou ignorée dans Kronos.");

        session.Start = report.Start;
        session.End = report.Start + report.Duration;
        session.Active = report.Duration;
        session.Folder = report.Folder ?? session.Folder;
        session.Branch = report.Branch?.Trim() ?? session.Branch;
        session.Title = report.Summary?.Trim() ?? session.Title;
        session.TicketHint = string.IsNullOrWhiteSpace(report.Ticket)
            ? TicketReferences.Extract(session.Branch).Concat(TicketReferences.Extract(session.Title)).FirstOrDefault()
            : report.Ticket.Trim();

        await store.SaveAiSessionAsync(session);
        SessionsChanged?.Invoke(this, EventArgs.Empty);
        return session;
    }

    /// <summary>Retrouve dans le cache local le ticket correspondant à la référence reconnue.</summary>
    public async Task<WorkItem?> ResolveTicketAsync(AiSession session)
    {
        var candidates = session.TicketHint is { Length: > 0 } hint
            ? [hint, .. TicketReferences.Extract(session.Branch)]
            : TicketReferences.Extract(session.Branch).Concat(TicketReferences.Extract(session.Title)).ToList();

        foreach (var reference in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var matches = await workItems.SearchWorkItemsAsync(reference, 20);
            var item = matches.FirstOrDefault(w =>
                string.Equals(w.DisplayId, reference, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(w.ExternalId, reference, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(w.DisplayId, "#" + reference, StringComparison.OrdinalIgnoreCase));
            if (item is not null) return item;
        }
        return null;
    }

    /// <summary>Sessions à proposer : assez longues, et terminées (pas d'échange depuis le seuil d'inactivité).</summary>
    public bool IsReady(AiSession s, AiTrackingSettings settings) =>
        s.Status == AiSessionStatus.New &&
        s.Active >= TimeSpan.FromMinutes(Math.Max(0, settings.MinimumMinutes)) &&
        clock.Now - s.End >= TimeSpan.FromMinutes(Math.Max(1, settings.IdleGapMinutes));

    public bool IsOngoing(AiSession s, AiTrackingSettings settings) =>
        clock.Now - s.End < TimeSpan.FromMinutes(Math.Max(1, settings.IdleGapMinutes));

    public static string DefaultComment(AiSession s) =>
        !string.IsNullOrWhiteSpace(s.Title) ? s.Title
        : !string.IsNullOrWhiteSpace(s.Branch) ? $"{s.FolderName} ({s.Branch})"
        : s.FolderName is { Length: > 0 } f ? f : s.Tool;

    /// <summary>Impute la session comme une saisie normale (envoyée en worklog si un ticket est choisi).</summary>
    public async Task<TimeEntry> AssignAsync(AiSession session, WorkItem? workItem, string? comment = null)
    {
        var entry = await entries.AddAsync(new TimeEntry
        {
            Date = DateOnly.FromDateTime(session.Start),
            Start = session.Start,
            Duration = TimeSpan.FromMinutes(Math.Max(1, Math.Round(session.Active.TotalMinutes))),
            Comment = string.IsNullOrWhiteSpace(comment) ? DefaultComment(session) : comment.Trim(),
            Source = EntrySource.Ai,
            WorkItemLabel = workItem?.Display ?? DefaultComment(session),
            Project = workItem?.Project ?? session.FolderName,
        }, workItem);

        session.Status = AiSessionStatus.Assigned;
        session.TimeEntryId = entry.Id;
        await store.SaveAiSessionAsync(session);
        SessionsChanged?.Invoke(this, EventArgs.Empty);
        return entry;
    }

    public async Task IgnoreAsync(AiSession session)
    {
        session.Status = AiSessionStatus.Ignored;
        await store.SaveAiSessionAsync(session);
        SessionsChanged?.Invoke(this, EventArgs.Empty);
    }

    private static string Slug(string tool) => new string(tool.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray());
}
