using System.Net;
using System.Text.Json.Nodes;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;
using Kronos.Core.Services;
using Kronos.Infrastructure.Graph;
using Kronos.Infrastructure.Teams;

namespace Kronos.Tests;

internal sealed class FakeGraphState : IGraphState, IGraphTokenProvider
{
    public GraphSettings Settings { get; set; } = new() { Enabled = true, ClientId = Guid.NewGuid().ToString() };
    public bool IsSignedIn { get; set; } = true;
    public Exception? TokenError { get; set; }

    public Task<string> GetTokenAsync(CancellationToken ct) =>
        TokenError is null ? Task.FromResult("token") : Task.FromException<string>(TokenError);
}

internal sealed class FakeLocalDetector(CallSnapshot snapshot, string? title = null) : ILocalCallDetector
{
    public int Probes { get; private set; }
    public CallSnapshot Probe() { Probes++; return snapshot; }
    public string? ReadCallTitle() => title;
}

public class GraphClientTests
{
    private readonly ScriptedHandler _handler = new();
    private readonly FakeGraphState _state = new();
    private GraphClient Client => new(new HttpClient(_handler), _state);

    [Fact]
    public async Task Sends_bearer_token_to_graph_v1()
    {
        _handler.Respond(HttpStatusCode.OK, """{"availability":"Busy","activity":"InACall"}""");

        var presence = await new GraphPresenceSource(Client).GetAsync(CancellationToken.None);

        Assert.True(presence.InCall);
        var request = _handler.Requests.Single().Request;
        Assert.Equal("https://graph.microsoft.com/v1.0/me/presence", request.RequestUri!.ToString());
        Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, typeof(GraphAuthRequiredException))]
    [InlineData(HttpStatusCode.Forbidden, typeof(GraphPermissionDeniedException))]
    [InlineData(HttpStatusCode.TooManyRequests, typeof(GraphUnavailableException))]
    [InlineData(HttpStatusCode.BadGateway, typeof(GraphUnavailableException))]
    [InlineData(HttpStatusCode.BadRequest, typeof(GraphException))]
    public async Task Maps_http_errors(HttpStatusCode code, Type expected)
    {
        _handler.Respond(code, """{"error":{"code":"x","message":"détail"}}""");
        Exception ex = await Assert.ThrowsAnyAsync<Microsoft365Exception>(() => Client.GetAsync("/me", CancellationToken.None));
        Assert.Equal(expected, ex.GetType());
    }

    [Fact]
    public async Task Network_failure_is_transient()
    {
        _handler.Throw(new HttpRequestException("proxy"));
        await Assert.ThrowsAsync<GraphUnavailableException>(() => Client.GetAsync("/me", CancellationToken.None));
    }

    [Fact]
    public async Task Follows_next_links()
    {
        _handler
            .Respond(HttpStatusCode.OK, """{"value":[{"id":"1"}],"@odata.nextLink":"https://graph.microsoft.com/v1.0/me/chats?$skiptoken=abc"}""")
            .Respond(HttpStatusCode.OK, """{"value":[{"id":"2"}]}""");

        var items = await Client.GetPagedAsync("/me/chats", 5, CancellationToken.None);

        Assert.Equal(["1", "2"], items.Select(i => i["id"]!.GetValue<string>()));
        Assert.Contains("skiptoken=abc", _handler.Requests[1].Request.RequestUri!.ToString());
    }

    [Theory]
    [InlineData("InACall", true)]
    [InlineData("InAConferenceCall", true)]
    [InlineData("InAMeeting", true)]
    [InlineData("Presenting", true)]
    [InlineData("Available", false)]
    [InlineData("Away", false)]
    [InlineData("Busy", false)]
    public void Presence_activity_mapping(string activity, bool inCall) => Assert.Equal(inCall, GraphPresenceSource.IsInCall(activity));
}

public class GraphCalendarTests
{
    [Fact]
    public void Picks_event_with_largest_overlap_and_skips_all_day()
    {
        var start = new DateTime(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc).ToLocalTime();
        var end = start.AddMinutes(45);
        var events = JsonNode.Parse("""
            [
              {"subject":"Journée off-site","isAllDay":true,"start":{"dateTime":"2026-11-25T00:00:00.0000000"},"end":{"dateTime":"2026-11-26T00:00:00.0000000"}},
              {"subject":"Daily","start":{"dateTime":"2026-11-25T09:45:00.0000000"},"end":{"dateTime":"2026-11-25T10:00:00.0000000"}},
              {"subject":"Revue d'archi","start":{"dateTime":"2026-11-25T10:00:00.0000000"},"end":{"dateTime":"2026-11-25T11:00:00.0000000"},
               "attendees":[{"emailAddress":{"name":"Marie Dupont","address":"marie@acme.io"}},{"emailAddress":{"address":"paul@acme.io"}}]}
            ]
            """)!.AsArray();

        var best = GraphCalendarReader.PickBest(events, start, end);

        Assert.NotNull(best);
        Assert.Equal("Revue d'archi", best.Subject);
        Assert.Equal(["Marie Dupont", "paul@acme.io"], best.Attendees);
        Assert.Equal(start, best.Start);
    }

    [Fact]
    public async Task Returns_nothing_without_session_or_when_disabled()
    {
        var state = new FakeGraphState { IsSignedIn = false };
        var reader = new GraphCalendarReader(new GraphClient(new HttpClient(new ScriptedHandler()), state), state);
        Assert.Null(await reader.FindOverlappingAsync(DateTime.Now, DateTime.Now.AddHours(1), CancellationToken.None));
    }
}

public class GraphCallHistoryTests
{
    private const string Me = "user-me";

    private static string Participant((string Id, string Name) p) =>
        new JsonObject { ["participant"] = new JsonObject { ["user"] = new JsonObject { ["id"] = p.Id, ["displayName"] = p.Name } } }.ToJsonString();

    private static JsonNode CallEnded(string callId, string end, string duration, string kind = "call", params (string Id, string Name)[] people) =>
        JsonNode.Parse($$"""
            {
              "id": "msg-{{callId}}",
              "messageType": "systemEventMessage",
              "createdDateTime": "{{end}}",
              "eventDetail": {
                "@odata.type": "#microsoft.graph.callEndedEventMessageDetail",
                "callId": "{{callId}}",
                "callDuration": "{{duration}}",
                "callEventType": "{{kind}}",
                "callParticipants": [{{string.Join(",", people.Select(Participant))}}]
              }
            }
            """)!;

    [Fact]
    public void Parses_call_ended_event_with_exact_duration_and_participants()
    {
        var msg = CallEnded("c1", "2026-11-25T10:42:00Z", "PT42M", "call", (Me, "Moi"), ("u2", "Marie Dupont"));

        var call = GraphCallHistorySource.ParseCallEnded(msg, null, Me);

        Assert.NotNull(call);
        Assert.Equal("c1", call.Id);
        Assert.Equal(TimeSpan.FromMinutes(42), call.End - call.Start);
        Assert.Equal(new DateTime(2026, 11, 25, 10, 42, 0, DateTimeKind.Utc).ToLocalTime(), call.End);
        Assert.Equal(["Marie Dupont"], call.Participants);
        Assert.Equal("Appel avec Marie Dupont", call.Title);
    }

    [Fact]
    public void Uses_chat_topic_for_meetings()
    {
        var msg = CallEnded("c2", "2026-11-25T11:00:00Z", "PT1H5M30S", "meeting", (Me, "Moi"), ("u2", "Marie"), ("u3", "Paul"));
        var call = GraphCallHistorySource.ParseCallEnded(msg, "Comité projet Alpha", Me);
        Assert.Equal("Comité projet Alpha", call!.Title);
        Assert.Equal("meeting", call.Kind);
    }

    [Fact]
    public void Ignores_calls_without_me_screen_shares_and_regular_messages()
    {
        Assert.Null(GraphCallHistorySource.ParseCallEnded(CallEnded("c3", "2026-11-25T11:00:00Z", "PT10M", "call", ("u2", "Marie")), null, Me));
        Assert.Null(GraphCallHistorySource.ParseCallEnded(CallEnded("c4", "2026-11-25T11:00:00Z", "PT10M", "screenShare", (Me, "Moi")), null, Me));
        Assert.Null(GraphCallHistorySource.ParseCallEnded(JsonNode.Parse("""{"id":"m","messageType":"message","createdDateTime":"2026-11-25T11:00:00Z"}""")!, null, Me));
    }

    [Fact]
    public async Task Reads_recent_chats_and_their_call_events()
    {
        var handler = new ScriptedHandler()
            .Respond(HttpStatusCode.OK, $$"""{"id":"{{Me}}"}""")
            .Respond(HttpStatusCode.OK, """
                {"value":[
                  {"id":"chat-1","topic":null,"lastMessagePreview":{"createdDateTime":"2026-11-25T10:42:00Z"}},
                  {"id":"chat-old","topic":"Vieux","lastMessagePreview":{"createdDateTime":"2026-10-01T10:00:00Z"}}
                ]}
                """)
            .Respond(HttpStatusCode.OK, new JsonObject
            {
                ["value"] = new JsonArray(
                    CallEnded("c1", "2026-11-25T10:42:00Z", "PT42M", "call", (Me, "Moi"), ("u2", "Marie Dupont")),
                    JsonNode.Parse("""{"id":"m2","messageType":"message","createdDateTime":"2026-11-25T10:00:00Z"}"""))
            }.ToJsonString());
        var state = new FakeGraphState();
        var source = new GraphCallHistorySource(new GraphClient(new HttpClient(handler), state), state);

        var calls = await source.GetCallsAsync(new DateTime(2026, 11, 24, 0, 0, 0, DateTimeKind.Utc).ToLocalTime(), CancellationToken.None);

        Assert.Equal("c1", calls.Single().Id);
        Assert.Equal(3, handler.Requests.Count); // la conversation ancienne n'est pas lue
        var messagesUrl = Uri.UnescapeDataString(handler.Requests[2].Request.RequestUri!.ToString());
        Assert.Contains("/chats/chat-1/messages", messagesUrl);
        Assert.Contains("lastModifiedDateTime gt 2026-11-24T00:00:00Z", messagesUrl);
    }

    [Fact]
    public void Availability_depends_on_session_and_option()
    {
        var state = new FakeGraphState();
        var source = new GraphCallHistorySource(new GraphClient(new HttpClient(new ScriptedHandler()), state), state);
        Assert.True(source.IsAvailable);
        state.Settings.UseCallHistory = false;
        Assert.False(source.IsAvailable);
        state.Settings.UseCallHistory = true;
        state.IsSignedIn = false;
        Assert.False(source.IsAvailable);
    }
}

public class HybridDetectorTests
{
    [Fact]
    public async Task Uses_graph_presence_when_signed_in()
    {
        var state = new FakeGraphState();
        var handler = new ScriptedHandler().Respond(HttpStatusCode.OK, """{"availability":"Busy","activity":"InAConferenceCall"}""");
        var local = new FakeLocalDetector(new CallSnapshot(false, null, null), "Daily");
        var detector = new HybridMeetingDetector(new GraphPresenceSource(new GraphClient(new HttpClient(handler), state)), state, local);

        var snapshot = await detector.ProbeAsync(CancellationToken.None);

        Assert.True(snapshot.InCall);
        Assert.Equal("Daily", snapshot.Title);
        Assert.True(detector.UsingGraph);
        Assert.Equal(0, local.Probes); // le micro n'est pas utilisé
    }

    [Fact]
    public async Task Falls_back_to_microphone_when_permission_is_denied()
    {
        var state = new FakeGraphState();
        var handler = new ScriptedHandler().Respond(HttpStatusCode.Forbidden, """{"error":{"message":"Presence.Read non accordé"}}""");
        var local = new FakeLocalDetector(new CallSnapshot(true, new DateTime(2026, 11, 25, 10, 0, 0), "Point"));
        var detector = new HybridMeetingDetector(new GraphPresenceSource(new GraphClient(new HttpClient(handler), state)), state, local);

        var snapshot = await detector.ProbeAsync(CancellationToken.None);

        Assert.True(snapshot.InCall);
        Assert.False(detector.UsingGraph);
        Assert.Contains("Presence.Read", detector.DegradedReason);
        Assert.StartsWith("Mode dégradé", detector.Mode);
    }

    [Theory]
    [InlineData(false, true, true, "non configuré")]
    [InlineData(true, false, true, "non connecté")]
    [InlineData(true, true, false, "désactivée")]
    public async Task Degraded_mode_reasons(bool enabled, bool signedIn, bool usePresence, string reason)
    {
        var state = new FakeGraphState { IsSignedIn = signedIn };
        state.Settings.Enabled = enabled;
        state.Settings.UsePresence = usePresence;
        var local = new FakeLocalDetector(new CallSnapshot(false, null, null));
        var detector = new HybridMeetingDetector(new GraphPresenceSource(new GraphClient(new HttpClient(new ScriptedHandler()), state)), state, local);

        await detector.ProbeAsync(CancellationToken.None);

        Assert.Equal(1, local.Probes);
        Assert.Contains(reason, detector.DegradedReason);
    }

    [Fact]
    public async Task Fallback_calendar_tries_next_source_on_failure()
    {
        var evt = new CalendarEvent("Point", DateTime.Now, DateTime.Now, []);
        var reader = new FallbackCalendarReader(new FailingCalendar(), new StaticCalendar(evt));
        Assert.Same(evt, await reader.FindOverlappingAsync(DateTime.Now, DateTime.Now, CancellationToken.None));
    }

    private sealed class FailingCalendar : ICalendarReader
    {
        public Task<CalendarEvent?> FindOverlappingAsync(DateTime s, DateTime e, CancellationToken ct) =>
            Task.FromException<CalendarEvent?>(new GraphPermissionDeniedException("403"));
    }

    private sealed class StaticCalendar(CalendarEvent evt) : ICalendarReader
    {
        public Task<CalendarEvent?> FindOverlappingAsync(DateTime s, DateTime e, CancellationToken ct) => Task.FromResult<CalendarEvent?>(evt);
    }
}

public sealed class MeetingReconciliationTests : IDisposable
{
    private readonly TempStore _db = new();
    private readonly FakeClock _clock = new(new DateTime(2026, 11, 25, 12, 0, 0));
    public void Dispose() => _db.Dispose();

    private MeetingService Service => new(_db.Store, new TimeEntryService(_db.Store, _db.Store, _clock), null);

    [Fact]
    public async Task Completes_live_meeting_with_exact_graph_data()
    {
        var live = new DetectedMeeting { Start = new(2026, 11, 25, 10, 1, 0), End = new(2026, 11, 25, 10, 40, 0), Title = "Appel Teams" };
        await _db.Store.SaveMeetingAsync(live);

        var added = await Service.ReconcileAsync([new CallRecordInfo("c1", new(2026, 11, 25, 10, 0, 0), new(2026, 11, 25, 10, 42, 0), "Appel avec Marie", ["Marie"], "call")]);

        Assert.Equal(0, added);
        var stored = (await _db.Store.GetMeetingsAsync(new(2026, 11, 25), new(2026, 11, 25))).Single();
        Assert.Equal("c1", stored.ExternalId);
        Assert.Equal(TimeSpan.FromMinutes(42), stored.Duration);
        Assert.Equal("Appel avec Marie", stored.Title);
        Assert.Equal("Marie", stored.Participants);
    }

    [Fact]
    public async Task Keeps_duration_of_already_assigned_meeting()
    {
        var live = new DetectedMeeting { Start = new(2026, 11, 25, 10, 0, 0), End = new(2026, 11, 25, 10, 30, 0), Title = "Daily", Status = MeetingStatus.Assigned };
        await _db.Store.SaveMeetingAsync(live);

        await Service.ReconcileAsync([new CallRecordInfo("c1", new(2026, 11, 25, 10, 0, 0), new(2026, 11, 25, 10, 35, 0), "X", [], "meeting")]);

        var stored = (await _db.Store.GetMeetingsAsync(new(2026, 11, 25), new(2026, 11, 25))).Single();
        Assert.Equal(TimeSpan.FromMinutes(30), stored.Duration);
        Assert.Equal("Daily", stored.Title);
    }

    [Fact]
    public async Task Creates_missed_calls_once()
    {
        var call = new CallRecordInfo("c9", new(2026, 11, 24, 16, 0, 0), new(2026, 11, 24, 16, 20, 0), "Appel avec Paul", ["Paul"], "call");

        Assert.Equal(1, await Service.ReconcileAsync([call]));
        Assert.Equal(0, await Service.ReconcileAsync([call])); // déjà connu

        var stored = (await _db.Store.GetMeetingsAsync(new(2026, 11, 24), new(2026, 11, 24))).Single();
        Assert.Equal(MeetingSource.GraphHistory, stored.Source);
        Assert.Equal(MeetingStatus.New, stored.Status);
    }

    [Theory]
    [InlineData(10, 40, 10, 40, 1.0)]
    [InlineData(10, 20, 10, 40, 1.0)]  // la plus courte entièrement couverte
    [InlineData(10, 20, 15, 25, 0.5)]
    [InlineData(10, 20, 30, 40, 0.0)]
    public void Overlap_ratio(int aStart, int aEnd, int bStart, int bEnd, double expected)
    {
        DateTime T(int m) => new DateTime(2026, 11, 25, 10, 0, 0).AddMinutes(m);
        Assert.Equal(expected, MeetingService.Overlap(T(aStart), T(aEnd), T(bStart), T(bEnd)), 3);
    }
}
