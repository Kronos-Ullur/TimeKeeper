using System.Globalization;
using System.Text.Json.Nodes;
using System.Xml;
using Kronos.Core.Abstractions;

namespace Kronos.Infrastructure.Graph;

public sealed record PresenceInfo(string Availability, string Activity)
{
    public bool InCall => GraphPresenceSource.IsInCall(Activity);
}

/// <summary>Présence Teams en direct (Presence.Read).</summary>
public sealed class GraphPresenceSource(GraphClient graph)
{
    private static readonly HashSet<string> CallActivities = new(StringComparer.OrdinalIgnoreCase)
    {
        "InACall", "InAConferenceCall", "InAMeeting", "Presenting",
    };

    public static bool IsInCall(string activity) => CallActivities.Contains(activity);

    public async Task<PresenceInfo> GetAsync(CancellationToken ct)
    {
        var json = await graph.GetAsync("/me/presence", ct);
        return new PresenceInfo(
            json?["availability"]?.GetValue<string>() ?? "",
            json?["activity"]?.GetValue<string>() ?? "");
    }
}

/// <summary>Calendrier Exchange Online (Calendars.Read) : sujet et participants des réunions planifiées.</summary>
public sealed class GraphCalendarReader(GraphClient graph, IGraphState state) : ICalendarReader
{
    public async Task<CalendarEvent?> FindOverlappingAsync(DateTime start, DateTime end, CancellationToken ct)
    {
        if (!state.Settings.IsConfigured || !state.Settings.UseCalendar || !state.IsSignedIn) return null;

        var url = "/me/calendarView" +
                  $"?startDateTime={Uri.EscapeDataString(Utc(start))}&endDateTime={Uri.EscapeDataString(Utc(end))}" +
                  "&$select=subject,start,end,attendees,isAllDay,isCancelled&$top=25";
        var json = await graph.GetAsync(url, ct, prefer: "outlook.timezone=\"UTC\"");
        return PickBest(json?["value"] as JsonArray, start, end);
    }

    public static CalendarEvent? PickBest(JsonArray? events, DateTime start, DateTime end)
    {
        CalendarEvent? best = null;
        var bestOverlap = TimeSpan.Zero;
        foreach (var e in events ?? [])
        {
            if (e is null || e["isAllDay"]?.GetValue<bool>() == true || e["isCancelled"]?.GetValue<bool>() == true) continue;
            var s = ParseUtc(e["start"]?["dateTime"]?.GetValue<string>());
            var f = ParseUtc(e["end"]?["dateTime"]?.GetValue<string>());
            if (s is null || f is null) continue;
            var overlap = (f.Value < end ? f.Value : end) - (s.Value > start ? s.Value : start);
            if (overlap <= bestOverlap) continue;
            bestOverlap = overlap;
            var attendees = (e["attendees"] as JsonArray ?? [])
                .Select(a => a?["emailAddress"]?["name"]?.GetValue<string>() ?? a?["emailAddress"]?["address"]?.GetValue<string>())
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n!)
                .ToList();
            best = new CalendarEvent(e["subject"]?.GetValue<string>() ?? "", s.Value, f.Value, attendees);
        }
        return best;
    }

    private static string Utc(DateTime local) => local.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>Graph renvoie "2026-11-25T09:00:00.0000000" (UTC demandé via Prefer) → heure locale.</summary>
    internal static DateTime? ParseUtc(string? value) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc)
            ? utc.ToLocalTime()
            : null;
}

/// <summary>
/// Historique des appels et réunions (Chat.Read, sans droit administrateur) : Teams publie dans chaque conversation
/// un message système « appel terminé » avec la durée exacte et la liste des participants.
/// Permet de retrouver les appels passés pendant que Kronos était fermé.
/// </summary>
public sealed class GraphCallHistorySource(GraphClient graph, IGraphState state) : ICallHistorySource
{
    private const string CallEndedType = "#microsoft.graph.callEndedEventMessageDetail";
    private string? _myId;

    public bool IsAvailable => state.Settings.IsConfigured && state.Settings.UseCallHistory && state.IsSignedIn;

    public async Task<IReadOnlyList<CallRecordInfo>> GetCallsAsync(DateTime since, CancellationToken ct)
    {
        _myId ??= (await graph.GetAsync("/me?$select=id", ct))?["id"]?.GetValue<string>();
        var sinceUtc = since.ToUniversalTime();

        var chats = await graph.GetPagedAsync(
            "/me/chats?$expand=lastMessagePreview&$orderby=lastMessagePreview/createdDateTime desc&$top=50", 2, ct);

        var calls = new Dictionary<string, CallRecordInfo>();
        foreach (var chat in chats)
        {
            var last = GraphCalendarReader.ParseUtc(chat["lastMessagePreview"]?["createdDateTime"]?.GetValue<string>());
            if (last is null || last.Value.ToUniversalTime() < sinceUtc) continue;

            var chatId = chat["id"]!.GetValue<string>();
            var topic = chat["topic"]?.GetValue<string>();
            var filter = Uri.EscapeDataString($"lastModifiedDateTime gt {sinceUtc:yyyy-MM-ddTHH:mm:ss}Z");
            var messages = await graph.GetPagedAsync(
                $"/chats/{Uri.EscapeDataString(chatId)}/messages?$top=50&$orderby=lastModifiedDateTime desc&$filter={filter}", 3, ct);

            foreach (var message in messages)
            {
                if (ParseCallEnded(message, topic, _myId) is { } call && call.End.ToUniversalTime() >= sinceUtc)
                    calls.TryAdd(call.Id, call);
            }
        }
        return calls.Values.OrderBy(c => c.Start).ToList();
    }

    /// <summary>Extrait un appel terminé d'un message de conversation, ou null s'il ne s'agit pas d'un appel auquel on a participé.</summary>
    public static CallRecordInfo? ParseCallEnded(JsonNode message, string? chatTopic, string? myUserId)
    {
        var detail = message["eventDetail"];
        if (detail?["@odata.type"]?.GetValue<string>() != CallEndedType) return null;

        var kind = detail["callEventType"]?.GetValue<string>() ?? "call";
        if (kind.Equals("screenShare", StringComparison.OrdinalIgnoreCase)) return null;

        var end = GraphCalendarReader.ParseUtc(message["createdDateTime"]?.GetValue<string>());
        var rawDuration = detail["callDuration"]?.GetValue<string>();
        if (end is null || string.IsNullOrEmpty(rawDuration)) return null;

        TimeSpan duration;
        try { duration = XmlConvert.ToTimeSpan(rawDuration); }
        catch (FormatException) { return null; }
        if (duration <= TimeSpan.Zero) return null;

        var participants = (detail["callParticipants"] as JsonArray ?? [])
            .Select(p => p?["participant"]?["user"])
            .Where(u => u is not null)
            .Select(u => (Id: u!["id"]?.GetValue<string>(), Name: u["displayName"]?.GetValue<string>()))
            .ToList();

        // Appel de la conversation sans nous (on ne l'a pas rejoint) : ignoré.
        if (myUserId is not null && participants.Count > 0 && participants.All(p => p.Id != myUserId)) return null;

        var others = participants
            .Where(p => p.Id != myUserId && !string.IsNullOrWhiteSpace(p.Name))
            .Select(p => p.Name!)
            .Distinct()
            .ToList();

        var title = !string.IsNullOrWhiteSpace(chatTopic)
            ? chatTopic
            : others.Count > 0 ? $"Appel avec {string.Join(", ", others.Take(3))}{(others.Count > 3 ? "…" : "")}" : "Appel Teams";

        var id = detail["callId"]?.GetValue<string>() ?? message["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString();
        return new CallRecordInfo(id, end.Value - duration, end.Value, title, others, kind);
    }
}

public sealed record GraphFeatureCheck(string Feature, bool Ok, string Message);

/// <summary>Vérifie chaque permission demandée, pour expliquer précisément ce qui marche et ce qui est refusé.</summary>
public sealed class GraphDiagnostics(GraphClient graph, IGraphState state)
{
    public async Task<IReadOnlyList<GraphFeatureCheck>> RunAsync(CancellationToken ct)
    {
        var s = state.Settings;
        var checks = new List<GraphFeatureCheck> { await CheckAsync("Profil", "/me?$select=displayName", ct) };
        if (s.UsePresence) checks.Add(await CheckAsync("Présence Teams", "/me/presence", ct));
        if (s.UseCalendar)
        {
            var now = DateTime.UtcNow;
            checks.Add(await CheckAsync("Calendrier",
                $"/me/calendarView?startDateTime={now:yyyy-MM-ddT00:00:00Z}&endDateTime={now.AddDays(1):yyyy-MM-ddT00:00:00Z}&$top=1&$select=subject", ct));
        }
        if (s.UseCallHistory) checks.Add(await CheckAsync("Historique d'appels (conversations)", "/me/chats?$top=1", ct));
        return checks;
    }

    private async Task<GraphFeatureCheck> CheckAsync(string feature, string url, CancellationToken ct)
    {
        try
        {
            await graph.GetAsync(url, ct);
            return new GraphFeatureCheck(feature, true, "OK");
        }
        catch (GraphException ex)
        {
            return new GraphFeatureCheck(feature, false, ex.Message);
        }
    }
}
