using Kronos.Core.Abstractions;
using Kronos.Infrastructure.Graph;

namespace Kronos.Infrastructure.Teams;

/// <summary>
/// Détection d'appel : présence Microsoft Graph en priorité ; en cas d'absence de configuration,
/// de session ou de permission, bascule sur le mode dégradé (usage du micro par Teams).
/// </summary>
public sealed class HybridMeetingDetector(GraphPresenceSource presence, IGraphState graph, ILocalCallDetector local)
    : IMeetingDetector, IDetectionModeProvider
{
    public bool UsingGraph { get; private set; }
    public bool UsingPrimarySource => UsingGraph;

    /// <summary>Raison du mode dégradé (null si Graph est utilisé).</summary>
    public string? DegradedReason { get; private set; }

    public string Mode => UsingGraph
        ? "Microsoft Graph — présence Teams en direct"
        : $"Mode dégradé — détection locale par le micro ({DegradedReason})";

    public async Task<CallSnapshot> ProbeAsync(CancellationToken ct)
    {
        var s = graph.Settings;
        string? reason = !s.IsConfigured ? "Microsoft 365 non configuré"
            : !graph.IsSignedIn ? "non connecté à Microsoft 365"
            : !s.UsePresence ? "présence Graph désactivée"
            : null;

        if (reason is null)
        {
            try
            {
                var p = await presence.GetAsync(ct);
                UsingGraph = true;
                DegradedReason = null;
                return new CallSnapshot(p.InCall, null, p.InCall ? SafeTitle() : null);
            }
            catch (Microsoft365Exception ex)
            {
                reason = ex.Message;
            }
        }

        UsingGraph = false;
        DegradedReason = reason;
        return local.Probe();
    }

    private string? SafeTitle()
    {
        try { return local.ReadCallTitle(); }
        catch { return null; }
    }
}

/// <summary>Essaie chaque calendrier dans l'ordre (Graph puis Outlook classique) ; le premier résultat l'emporte.</summary>
public sealed class FallbackCalendarReader(params ICalendarReader[] readers) : ICalendarReader
{
    public async Task<CalendarEvent?> FindOverlappingAsync(DateTime start, DateTime end, CancellationToken ct)
    {
        foreach (var reader in readers)
        {
            try
            {
                if (await reader.FindOverlappingAsync(start, end, ct) is { } evt) return evt;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // source suivante
            }
        }
        return null;
    }
}
