using System.Net;
using System.Text.Json.Nodes;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;
using Kronos.Infrastructure.Connectors;
using Kronos.Infrastructure.Persistence;

namespace Kronos.Tests;

public class JiraConnectorTests
{
    private readonly ScriptedHandler _handler = new();
    private readonly ConnectorConfig _config = new()
    {
        Name = "Jira", Type = "jira", BaseUrl = "https://acme.atlassian.net", Project = "ABC",
        UserName = "dev@acme.io", Secret = "token",
    };

    private JiraConnector Connector => new(new HttpClient(_handler), _config);

    private static SentTime Sent(string comment = "Correctif") =>
        new(Guid.NewGuid(), "ABC-1", "10042", new DateOnly(2026, 11, 25), null, TimeSpan.FromHours(1), comment);

    [Fact]
    public async Task Updates_worklog_in_place()
    {
        _handler.Respond(HttpStatusCode.OK, """{"id":"10042"}""");

        var id = await Connector.UpdateTimeAsync(Sent(), Entry(), CancellationToken.None);

        Assert.Equal("10042", id);
        var (request, body) = _handler.Requests.Single();
        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.Equal("https://acme.atlassian.net/rest/api/3/issue/ABC-1/worklog/10042", request.RequestUri!.ToString());
        Assert.Equal(5400, JsonNode.Parse(body)!["timeSpentSeconds"]!.GetValue<int>());
    }

    [Fact]
    public async Task Recreates_worklog_deleted_in_jira()
    {
        _handler.Respond(HttpStatusCode.NotFound, """{"errorMessages":["Worklog introuvable"]}""")
                .Respond(HttpStatusCode.Created, """{"id":"10050"}""");

        Assert.Equal("10050", await Connector.UpdateTimeAsync(Sent(), Entry(), CancellationToken.None));
        Assert.Equal(HttpMethod.Post, _handler.Requests[1].Request.Method);
    }

    [Fact]
    public async Task Deletes_worklog_and_tolerates_already_removed()
    {
        _handler.Respond(HttpStatusCode.NoContent, "").Respond(HttpStatusCode.NotFound, "{}");

        await Connector.DeleteTimeAsync(Sent(), CancellationToken.None);
        await Connector.DeleteTimeAsync(Sent(), CancellationToken.None);

        Assert.All(_handler.Requests, r => Assert.Equal(HttpMethod.Delete, r.Request.Method));
        Assert.Equal("https://acme.atlassian.net/rest/api/3/issue/ABC-1/worklog/10042", _handler.Requests[0].Request.RequestUri!.ToString());
    }

    [Fact]
    public async Task Created_issue_is_assigned_to_me_added_to_active_sprint_and_started()
    {
        _handler.Respond(HttpStatusCode.Created, """{"key":"ABC-9"}""")
                .Respond(HttpStatusCode.OK, """{"accountId":"acc-1"}""")
                .Respond(HttpStatusCode.NoContent, "")
                .Respond(HttpStatusCode.OK, """{"values":[{"id":3},{"id":7}]}""")
                .Respond(HttpStatusCode.OK, """{"values":[]}""")
                .Respond(HttpStatusCode.OK, """{"values":[{"id":42,"name":"Sprint 12"}]}""")
                .Respond(HttpStatusCode.NoContent, "")
                .Respond(HttpStatusCode.OK, """
                    {"transitions":[
                      {"id":"11","to":{"name":"Done","statusCategory":{"key":"done"}}},
                      {"id":"5","to":{"name":"Review","statusCategory":{"key":"indeterminate"}}},
                      {"id":"21","to":{"name":"In Progress","statusCategory":{"key":"indeterminate"}}}]}
                    """)
                .Respond(HttpStatusCode.NoContent, "");

        var item = await Connector.CreateWorkItemAsync("Réunion", null, CancellationToken.None);

        Assert.Null(item.Notice);
        Assert.Equal("In Progress", item.Status);
        var r = _handler.Requests;
        Assert.Equal((HttpMethod.Put, "https://acme.atlassian.net/rest/api/3/issue/ABC-9/assignee"), (r[2].Request.Method, r[2].Request.RequestUri!.ToString()));
        Assert.Equal("acc-1", JsonNode.Parse(r[2].Body)!["accountId"]!.GetValue<string>());
        Assert.Equal("https://acme.atlassian.net/rest/agile/1.0/board?projectKeyOrId=ABC&type=scrum", r[3].Request.RequestUri!.ToString());
        Assert.Equal("https://acme.atlassian.net/rest/agile/1.0/board/7/sprint?state=active", r[5].Request.RequestUri!.ToString());
        Assert.Equal("https://acme.atlassian.net/rest/agile/1.0/sprint/42/issue", r[6].Request.RequestUri!.ToString());
        Assert.Equal("ABC-9", JsonNode.Parse(r[6].Body)!["issues"]![0]!.GetValue<string>());
        Assert.Equal("21", JsonNode.Parse(r[8].Body)!["transition"]!["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Issue_creation_survives_a_failed_follow_up_step()
    {
        _handler.Respond(HttpStatusCode.Created, """{"key":"ABC-9"}""")
                .Respond(HttpStatusCode.OK, """{"accountId":"acc-1"}""")
                .Respond(HttpStatusCode.NoContent, "")
                .Respond(HttpStatusCode.NotFound, """{"errorMessages":["Jira Software absent"]}""")
                .Respond(HttpStatusCode.OK, """{"transitions":[]}""");

        var item = await Connector.CreateWorkItemAsync("Réunion", null, CancellationToken.None);

        Assert.Equal("ABC-9", item.ExternalId);
        Assert.Contains("sprint", item.Notice);
        Assert.Contains("passage en cours", item.Notice);
    }

    private static TimeEntry Entry() => new()
    {
        Date = new DateOnly(2026, 11, 25),
        Start = new DateTime(2026, 11, 25, 9, 30, 0),
        Duration = TimeSpan.FromMinutes(90),
        Comment = "Correctif",
    };

    [Fact]
    public async Task Logs_worklog_with_seconds_start_and_adf_comment()
    {
        _handler.Respond(HttpStatusCode.Created, """{"id":"10042"}""");

        var id = await Connector.LogTimeAsync("ABC-1", Entry(), CancellationToken.None);

        Assert.Equal("10042", id);
        var (request, body) = _handler.Requests.Single();
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://acme.atlassian.net/rest/api/3/issue/ABC-1/worklog", request.RequestUri!.ToString());
        Assert.Equal("Basic", request.Headers.Authorization!.Scheme);
        var json = JsonNode.Parse(body)!;
        Assert.Equal(5400, json["timeSpentSeconds"]!.GetValue<int>());
        Assert.StartsWith("2026-11-25T09:30:00.000", json["started"]!.GetValue<string>());
        Assert.Equal("doc", json["comment"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task Text_search_is_limited_to_open_tickets_assigned_to_me()
    {
        _handler.Respond(HttpStatusCode.OK, """{"issues":[]}""");

        await Connector.SearchAsync("export", CancellationToken.None);

        var url = Uri.UnescapeDataString(_handler.Requests[0].Request.RequestUri!.ToString());
        Assert.Contains("assignee = currentUser() AND statusCategory != Done AND text ~ \"export\"", url);
        Assert.True(Connector.OffersOnlyAssigned);
    }

    [Fact]
    public async Task Key_search_finds_open_ticket_of_a_colleague_but_not_closed_ones()
    {
        _handler.Respond(HttpStatusCode.OK, """{"issues":[]}""");

        await Connector.SearchAsync("abc-12", CancellationToken.None);

        var url = Uri.UnescapeDataString(_handler.Requests[0].Request.RequestUri!.ToString());
        Assert.Contains("key = \"ABC-12\" AND statusCategory != Done", url);
        Assert.DoesNotContain("assignee", url);
    }

    [Fact]
    public async Task Fetch_assigned_uses_jql_with_project_filter()
    {
        _handler.Respond(HttpStatusCode.OK, """
            {"issues":[{"key":"ABC-1","fields":{"summary":"Login","status":{"name":"En cours"},"project":{"name":"Alpha"}}}]}
            """);

        var items = await Connector.FetchAssignedAsync(CancellationToken.None);

        var item = items.Single();
        Assert.Equal("ABC-1", item.ExternalId);
        Assert.Equal("https://acme.atlassian.net/browse/ABC-1", item.Url);
        var url = Uri.UnescapeDataString(_handler.Requests[0].Request.RequestUri!.ToString());
        Assert.Contains("assignee = currentUser()", url);
        Assert.Contains("project in (\"ABC\")", url);
    }

    [Fact]
    public async Task Unauthorized_is_a_permanent_error()
    {
        _handler.Respond(HttpStatusCode.Unauthorized);
        await Assert.ThrowsAsync<ConnectorException>(() => Connector.LogTimeAsync("ABC-1", Entry(), CancellationToken.None));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Server_errors_are_transient(HttpStatusCode code)
    {
        _handler.Respond(code);
        await Assert.ThrowsAsync<ConnectorUnavailableException>(() => Connector.LogTimeAsync("ABC-1", Entry(), CancellationToken.None));
    }

    [Fact]
    public async Task Network_failure_is_transient()
    {
        _handler.Throw(new HttpRequestException("DNS"));
        await Assert.ThrowsAsync<ConnectorUnavailableException>(() => Connector.LogTimeAsync("ABC-1", Entry(), CancellationToken.None));
    }

    [Fact]
    public async Task Search_by_unknown_key_returns_empty()
    {
        _handler.Respond(HttpStatusCode.BadRequest, """{"errorMessages":["Issue does not exist"]}""");
        Assert.Empty(await Connector.SearchAsync("ABC-999", CancellationToken.None));
    }

    [Fact]
    public void Jira_date_has_compact_offset()
    {
        Assert.Matches(@"^2026-11-25T09:30:00\.000[+-]\d{4}$", JiraConnector.FormatJiraDate(new DateTime(2026, 11, 25, 9, 30, 0)));
    }
}

public class AzureDevOpsConnectorTests
{
    private readonly ScriptedHandler _handler = new();
    private readonly ConnectorConfig _config = new()
    {
        Name = "ADO", Type = "azure-devops", BaseUrl = "https://dev.azure.com/acme", Project = "Mon Projet", Secret = "pat",
    };

    private AzureDevOpsConnector Connector => new(new HttpClient(_handler), _config);

    private static SentTime Sent() =>
        new(Guid.NewGuid(), "42", "42@rev7", new DateOnly(2026, 11, 25), null, TimeSpan.FromMinutes(90), "Revue");

    private static double Op(string body, string field) =>
        JsonNode.Parse(body)!.AsArray().Single(o => o!["path"]!.GetValue<string>().EndsWith(field))!["value"]!.GetValue<double>();

    [Fact]
    public async Task Correction_applies_only_the_difference()
    {
        _handler
            .Respond(HttpStatusCode.OK, """{"id":42,"fields":{"Microsoft.VSTS.Scheduling.CompletedWork":3.5,"Microsoft.VSTS.Scheduling.RemainingWork":2}}""")
            .Respond(HttpStatusCode.OK, """{"id":42,"rev":8}""");
        var entry = new TimeEntry { Date = new DateOnly(2026, 11, 25), Duration = TimeSpan.FromHours(2), Comment = "Revue" };

        var id = await Connector.UpdateTimeAsync(Sent(), entry, CancellationToken.None);

        Assert.Equal("42@rev8", id);
        var body = _handler.Requests[1].Body;
        Assert.Equal(4.0, Op(body, "CompletedWork"));
        Assert.Equal(1.5, Op(body, "RemainingWork"));
        Assert.Contains("correction", Op2(body));
    }

    [Fact]
    public async Task Removal_subtracts_hours_and_gives_back_remaining()
    {
        _handler
            .Respond(HttpStatusCode.OK, """{"id":42,"fields":{"Microsoft.VSTS.Scheduling.CompletedWork":3.5,"Microsoft.VSTS.Scheduling.RemainingWork":0}}""")
            .Respond(HttpStatusCode.OK, """{"id":42,"rev":9}""");

        await Connector.DeleteTimeAsync(Sent(), CancellationToken.None);

        var body = _handler.Requests[1].Body;
        Assert.Equal(2.0, Op(body, "CompletedWork"));
        Assert.Equal(1.5, Op(body, "RemainingWork"));
        Assert.Contains("annulation", Op2(body));
    }

    private static string Op2(string body) =>
        JsonNode.Parse(body)!.AsArray().Single(o => o!["path"]!.GetValue<string>() == "/fields/System.History")!["value"]!.GetValue<string>();

    private static TimeEntry Entry() => new() { Date = new DateOnly(2026, 11, 25), Duration = TimeSpan.FromMinutes(90), Comment = "Revue" };

    [Fact]
    public async Task Adds_to_completed_work_and_decrements_remaining()
    {
        _handler
            .Respond(HttpStatusCode.OK, """{"id":42,"fields":{"Microsoft.VSTS.Scheduling.CompletedWork":2,"Microsoft.VSTS.Scheduling.RemainingWork":1}}""")
            .Respond(HttpStatusCode.OK, """{"id":42,"rev":7}""");

        var id = await Connector.LogTimeAsync("42", Entry(), CancellationToken.None);

        Assert.Equal("42@rev7", id);
        var (patch, body) = _handler.Requests[1];
        Assert.Equal(HttpMethod.Patch, patch.Method);
        Assert.Equal("application/json-patch+json", patch.Content!.Headers.ContentType!.MediaType);
        var ops = JsonNode.Parse(body)!.AsArray();
        Assert.Equal(3.5, ops.Single(o => o!["path"]!.GetValue<string>().EndsWith("CompletedWork"))!["value"]!.GetValue<double>());
        Assert.Equal(0, ops.Single(o => o!["path"]!.GetValue<string>().EndsWith("RemainingWork"))!["value"]!.GetValue<double>());
        Assert.Contains(ops, o => o!["path"]!.GetValue<string>() == "/fields/System.History");
    }

    [Fact]
    public async Task Falls_back_to_comment_when_process_has_no_time_fields()
    {
        _handler
            .Respond(HttpStatusCode.OK, """{"id":42,"fields":{}}""")
            .Respond(HttpStatusCode.BadRequest, """{"message":"TF51535: Cannot find field Microsoft.VSTS.Scheduling.CompletedWork."}""")
            .Respond(HttpStatusCode.OK, """{"id":42,"rev":3}""");

        var id = await Connector.LogTimeAsync("42", Entry(), CancellationToken.None);

        Assert.Equal("42@rev3", id);
        var ops = JsonNode.Parse(_handler.Requests[2].Body)!.AsArray();
        Assert.Equal("/fields/System.History", ops.Single()!["path"]!.GetValue<string>());
    }

    [Fact]
    public async Task Search_by_number_ignores_items_of_other_projects()
    {
        _handler
            .Respond(HttpStatusCode.OK, """{"value":[{"id":670,"fields":{"System.Title":"Plage réseau","System.State":"Active","System.TeamProject":"Autre projet"}}]}""")
            .Respond(HttpStatusCode.OK, """{"value":[{"id":671,"fields":{"System.Title":"Recette","System.State":"Active","System.TeamProject":"mon projet"}}]}""");

        Assert.Empty(await Connector.SearchAsync("670", CancellationToken.None));
        var found = Assert.Single(await Connector.SearchAsync("#671", CancellationToken.None));
        Assert.Equal("671", found.ExternalId);
    }

    [Fact]
    public async Task Fetch_assigned_runs_wiql_then_loads_items()
    {
        _handler
            .Respond(HttpStatusCode.OK, """{"workItems":[{"id":42},{"id":43}]}""")
            .Respond(HttpStatusCode.OK, """
                {"value":[{"id":42,"fields":{"System.Title":"API","System.State":"Active","System.TeamProject":"Mon Projet"}},
                          {"id":43,"fields":{"System.Title":"UI","System.State":"New","System.TeamProject":"Mon Projet"}}]}
                """);

        var items = await Connector.FetchAssignedAsync(CancellationToken.None);

        Assert.Equal(["42", "43"], items.Select(i => i.ExternalId));
        Assert.Equal("https://dev.azure.com/acme/Mon%20Projet/_workitems/edit/42", items[0].Url);
        Assert.Contains("@me", _handler.Requests[0].Body);
        Assert.Contains("ids=42,43", _handler.Requests[1].Request.RequestUri!.ToString());
    }

    [Fact]
    public async Task Pat_is_sent_as_basic_auth_with_empty_user()
    {
        _handler.Respond(HttpStatusCode.OK, """{"id":"p"}""").Respond(HttpStatusCode.OK, """{"workItems":[]}""");
        Assert.Contains("0 ticket", await Connector.TestConnectionAsync(CancellationToken.None));
        var auth = _handler.Requests[0].Request.Headers.Authorization!;
        Assert.Equal(":pat", System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(auth.Parameter!)));
    }
}

public class JiraDataCenterConnectorTests
{
    private readonly ScriptedHandler _handler = new();
    private readonly ConnectorConfig _config = new()
    {
        Name = "Jira interne", Type = JiraDataCenterDescriptor.TypeId, BaseUrl = "https://jira.acme.local/", Project = "ABC", Secret = "pat-1",
    };

    private JiraConnector Connector => new(new HttpClient(_handler), _config, JiraEdition.DataCenter);

    [Fact]
    public async Task Uses_api_v2_bearer_token_and_plain_text_comment()
    {
        _handler.Respond(HttpStatusCode.Created, """{"id":"7"}""");
        var entry = new TimeEntry { Date = new DateOnly(2026, 11, 25), Duration = TimeSpan.FromHours(1), Comment = "Revue" };

        await Connector.LogTimeAsync("ABC-1", entry, CancellationToken.None);

        var (request, body) = _handler.Requests.Single();
        Assert.Equal("https://jira.acme.local/rest/api/2/issue/ABC-1/worklog", request.RequestUri!.ToString());
        Assert.Equal(("Bearer", "pat-1"), (request.Headers.Authorization!.Scheme, request.Headers.Authorization.Parameter));
        Assert.Equal("Revue", JsonNode.Parse(body)!["comment"]!.GetValue<string>());
    }

    [Fact]
    public async Task Searches_with_v2_endpoint_and_basic_auth_when_user_name_is_given()
    {
        _config.UserName = "jdupont";
        _handler.Respond(HttpStatusCode.OK, """{"issues":[]}""");

        await Connector.FetchAssignedAsync(CancellationToken.None);

        var request = _handler.Requests.Single().Request;
        Assert.StartsWith("https://jira.acme.local/rest/api/2/search?jql=", request.RequestUri!.ToString());
        Assert.Equal("Basic", request.Headers.Authorization!.Scheme);
    }

    [Fact]
    public async Task Creates_issue_with_plain_text_description()
    {
        _handler.Respond(HttpStatusCode.Created, """{"key":"ABC-9"}""")
                .Respond(HttpStatusCode.OK, """{"name":"jdupont"}""")
                .Respond(HttpStatusCode.NoContent, "")
                .Respond(HttpStatusCode.OK, """{"values":[]}""")
                .Respond(HttpStatusCode.OK, """{"transitions":[{"id":"21","to":{"name":"En cours","statusCategory":{"key":"indeterminate"}}}]}""")
                .Respond(HttpStatusCode.NoContent, "");

        var item = await Connector.CreateWorkItemAsync("Réunion", "Point hebdo", CancellationToken.None);

        Assert.Equal("ABC-9", item.ExternalId);
        Assert.Equal("En cours", item.Status);
        var (request, body) = _handler.Requests[0];
        Assert.Equal("https://jira.acme.local/rest/api/2/issue", request.RequestUri!.ToString());
        Assert.Equal("Point hebdo", JsonNode.Parse(body)!["fields"]!["description"]!.GetValue<string>());
        // Data Center : affectation par nom d'utilisateur
        Assert.Equal("https://jira.acme.local/rest/api/2/issue/ABC-9/assignee", _handler.Requests[2].Request.RequestUri!.ToString());
        Assert.Equal("jdupont", JsonNode.Parse(_handler.Requests[2].Body)!["name"]!.GetValue<string>());
        Assert.Contains("aucun sprint actif", item.Notice);
    }

    [Fact]
    public void Descriptor_does_not_require_a_user_name()
    {
        var descriptor = new JiraDataCenterDescriptor(new HttpClient(_handler));
        Assert.Null(descriptor.Validate(_config));
        Assert.IsType<JiraConnector>(descriptor.Create(_config));
    }
}

public sealed class AzureDevOpsCacheCleanupTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kronos-tests", Guid.NewGuid().ToString("N"));
    private string Db => Path.Combine(_dir, "test.db");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public async Task Ticket_cached_under_another_project_connector_is_no_longer_offered()
    {
        var store = new SqliteKronosStore(Db, new PlainTextSecretProtector());
        var owner = new ConnectorConfig { Name = "Métropole", Type = "azure-devops", BaseUrl = "https://ado/org", Project = "metropole-aix" };
        var other = new ConnectorConfig { Name = "Audit", Type = "azure-devops", BaseUrl = "https://ado/org", Project = "Orano%20Audit5S" };
        await store.SaveConnectorAsync(owner);
        await store.SaveConnectorAsync(other);
        await store.SaveWorkItemsAsync(
        [
            new WorkItem { ConnectorId = owner.Id, ExternalId = "670", Title = "Plage réseau", Project = "metropole-aix" },
            new WorkItem { ConnectorId = other.Id, ExternalId = "670", Title = "Plage réseau", Project = "metropole-aix" },
            new WorkItem { ConnectorId = other.Id, ExternalId = "12", Title = "Audit", Project = "Orano Audit5S" },
        ]);
        Assert.Equal(2, (await store.SearchWorkItemsAsync("670")).Count);

        var reopened = new SqliteKronosStore(Db, new PlainTextSecretProtector()); // nettoyage au démarrage

        var found = Assert.Single(await reopened.SearchWorkItemsAsync("670"));
        Assert.Equal(owner.Id, found.ConnectorId);
        Assert.Single(await reopened.SearchWorkItemsAsync("Audit"));
        Assert.NotNull(await reopened.GetWorkItemAsync(WorkItem.BuildKey(other.Id, "670"))); // toujours lisible pour les saisies
    }
}
