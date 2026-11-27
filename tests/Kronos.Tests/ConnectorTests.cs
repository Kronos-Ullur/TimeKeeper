using System.Net;
using System.Text.Json.Nodes;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;
using Kronos.Infrastructure.Connectors;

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
