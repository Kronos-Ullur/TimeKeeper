using System.Net;
using System.Text.Json.Nodes;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;
using Kronos.Infrastructure.Connectors;

namespace Kronos.Tests;

public class KantreeConnectorTests
{
    private readonly ScriptedHandler _handler = new();
    private readonly ConnectorConfig _config = new()
    {
        Name = "Kantree", Type = "kantree", BaseUrl = "https://acme.kantree.io", Project = "77", Secret = "key",
    };

    private KantreeConnector Connector => new(new HttpClient(_handler), _config);

    [Fact]
    public async Task Correction_adjusts_time_field_by_difference_and_comments()
    {
        _config.Options[KantreeConnector.TimeFieldOption] = "Temps passé";
        _handler
            .Respond(HttpStatusCode.OK, """{"id":4821,"attributes":[{"name":"Temps passé","value":4}]}""")
            .Respond(HttpStatusCode.OK, "{}")
            .Respond(HttpStatusCode.OK, """{"id":9010}""");
        var sent = new SentTime(Guid.NewGuid(), "4821", "comment:9002", new DateOnly(2026, 11, 25), null, TimeSpan.FromMinutes(90), "Revue");

        var id = await Connector.UpdateTimeAsync(sent, new TimeEntry { Date = new DateOnly(2026, 11, 25), Duration = TimeSpan.FromHours(1) }, CancellationToken.None);

        Assert.Equal("comment:9010", id);
        Assert.Equal(3.5, JsonNode.Parse(_handler.Requests[1].Body)!["attributes"]!["Temps passé"]!.GetValue<double>());
        Assert.Contains("correction", JsonNode.Parse(_handler.Requests[2].Body)!["message"]!.GetValue<string>());
    }

    private static TimeEntry Entry() => new() { Date = new DateOnly(2026, 11, 25), Duration = TimeSpan.FromMinutes(90), Comment = "Revue" };

    [Fact]
    public async Task Fetches_open_cards_with_readable_reference()
    {
        _handler
            .Respond(HttpStatusCode.OK, """{"id":77,"name":"Produit","top_level_card_id":1000}""")
            .Respond(HttpStatusCode.OK, """
                [{"id":4821,"ref":482,"title":"Export PDF","state":"in_progress"},
                 {"id":4822,"ref":483,"title":"Vieux bug","state":"completed"}]
                """);

        var items = await Connector.FetchAssignedAsync(CancellationToken.None);

        var item = items.Single();
        Assert.Equal("4821", item.ExternalId);
        Assert.Equal("#482", item.Reference);
        Assert.Equal("Produit", item.Project);
        var request = _handler.Requests[1].Request;
        Assert.StartsWith("https://acme.kantree.io/api/1.0/projects/77/cards", request.RequestUri!.ToString());
        Assert.Equal("key:", System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)));
    }

    [Fact]
    public async Task Logs_time_as_comment_without_time_field()
    {
        _handler.Respond(HttpStatusCode.OK, """{"id":9001}""");

        var id = await Connector.LogTimeAsync("4821", Entry(), CancellationToken.None);

        Assert.Equal("comment:9001", id);
        var (request, body) = _handler.Requests.Single();
        Assert.EndsWith("/api/1.0/cards/4821/comments", request.RequestUri!.ToString());
        var message = JsonNode.Parse(body)!["message"]!.GetValue<string>();
        Assert.Contains("1 h 30", message);
        Assert.Contains("25/11/2026", message);
        Assert.Contains("Revue", message);
    }

    [Fact]
    public async Task Accumulates_hours_in_configured_numeric_field()
    {
        _config.Options[KantreeConnector.TimeFieldOption] = "Temps passé";
        _handler
            .Respond(HttpStatusCode.OK, """{"id":4821,"attributes":[{"name":"Temps passé","value":2.5},{"name":"Statut","value":"x"}]}""")
            .Respond(HttpStatusCode.OK, "{}")
            .Respond(HttpStatusCode.OK, """{"id":9002}""");

        await Connector.LogTimeAsync("4821", Entry(), CancellationToken.None);

        var update = JsonNode.Parse(_handler.Requests[1].Body)!;
        Assert.Equal(4.0, update["attributes"]!["Temps passé"]!.GetValue<double>());
        Assert.Contains("4 h", JsonNode.Parse(_handler.Requests[2].Body)!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task Still_comments_when_time_field_is_rejected()
    {
        _config.Options[KantreeConnector.TimeFieldOption] = "Inexistant";
        _handler
            .Respond(HttpStatusCode.OK, """{"id":4821,"attributes":[]}""")
            .Respond(HttpStatusCode.BadRequest, """{"message":"unknown attribute"}""")
            .Respond(HttpStatusCode.OK, """{"id":9003}""");

        Assert.Equal("comment:9003", await Connector.LogTimeAsync("4821", Entry(), CancellationToken.None));
        Assert.Contains("non mis à jour", JsonNode.Parse(_handler.Requests[2].Body)!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task Creates_card_under_project_root()
    {
        _handler
            .Respond(HttpStatusCode.OK, """{"id":77,"name":"Produit","top_level_card_id":1000}""")
            .Respond(HttpStatusCode.OK, """{"id":5000,"ref":510,"title":"Réunion client"}""");

        var item = await Connector.CreateWorkItemAsync("Réunion client", null, CancellationToken.None);

        Assert.Equal("5000", item.ExternalId);
        Assert.EndsWith("/api/1.0/cards/1000/children", _handler.Requests[1].Request.RequestUri!.ToString());
    }

    [Fact]
    public void Reads_numbers_from_both_attribute_shapes()
    {
        Assert.Equal(3, KantreeConnector.ReadNumber(JsonNode.Parse("""{"attributes":{"Temps":"3"}}"""), "temps"));
        Assert.Equal(1.5, KantreeConnector.ReadNumber(JsonNode.Parse("""{"attributes":[{"name":"Temps","value":"1,5"}]}"""), "Temps"));
        Assert.Equal(0, KantreeConnector.ReadNumber(JsonNode.Parse("""{"attributes":[]}"""), "Temps"));
    }
}

public sealed class ZohoProjectsConnectorTests
{
    private readonly ScriptedHandler _handler = new();
    private readonly ConnectorConfig _config = new()
    {
        Name = "Zoho", Type = "zoho-projects", BaseUrl = "https://projectsapi.zoho.eu", Project = "647154632",
        UserName = "1000.CLIENT", Secret = "secret",
        Options = new(StringComparer.OrdinalIgnoreCase) { [ZohoProjectsConnector.RefreshTokenOption] = "refresh-1" },
    };

    private ZohoProjectsConnector Connector => new(new HttpClient(_handler), _config);

    private ScriptedHandler WithToken(string token = "access-1") =>
        _handler.Respond(HttpStatusCode.OK, $$"""{"access_token":"{{token}}","expires_in":3600,"api_domain":"https://www.zohoapis.eu"}""");

    private static SentTime Sent() =>
        new(Guid.NewGuid(), "1001:2002", "5550", new DateOnly(2026, 11, 5), null, TimeSpan.FromMinutes(95), "Analyse");

    [Fact]
    public async Task Updates_time_log_in_place()
    {
        WithToken().Respond(HttpStatusCode.OK, """{"timelogs":{"tasklogs":[{"id_string":"5550"}]}}""");
        var entry = new TimeEntry { Date = new DateOnly(2026, 11, 6), Duration = TimeSpan.FromMinutes(30) };

        var id = await Connector.UpdateTimeAsync(Sent(), entry, CancellationToken.None);

        Assert.Equal("5550", id);
        var (log, body) = _handler.Requests[1];
        Assert.Equal(HttpMethod.Post, log.Method);
        Assert.Equal("https://projectsapi.zoho.eu/restapi/portal/647154632/projects/1001/tasks/2002/logs/5550/", log.RequestUri!.ToString());
        var form = System.Web.HttpUtility.ParseQueryString(body);
        Assert.Equal(("11-06-2026", "00:30", ""), (form["date"], form["hours"], form["notes"]));
    }

    [Fact]
    public async Task Deletes_time_log()
    {
        WithToken().Respond(HttpStatusCode.OK, """{"response":"Log deleted"}""");

        await Connector.DeleteTimeAsync(Sent(), CancellationToken.None);

        var log = _handler.Requests[1].Request;
        Assert.Equal(HttpMethod.Delete, log.Method);
        Assert.EndsWith("/projects/1001/tasks/2002/logs/5550/", log.RequestUri!.ToString());
    }

    [Fact]
    public void Derives_accounts_host_from_data_center()
    {
        Assert.Equal("https://accounts.zoho.eu", ZohoProjectsConnector.AccountsUrl(_config));
        _config.BaseUrl = "https://projectsapi.zoho.com.au";
        Assert.Equal("https://accounts.zoho.com.au", ZohoProjectsConnector.AccountsUrl(_config));
        _config.Options[ZohoProjectsConnector.AccountsUrlOption] = "https://accounts.example.com/";
        Assert.Equal("https://accounts.example.com", ZohoProjectsConnector.AccountsUrl(_config));
    }

    [Fact]
    public async Task Logs_time_with_zoho_formats_after_refreshing_token()
    {
        WithToken().Respond(HttpStatusCode.Created, """{"timelogs":{"tasklogs":[{"id":170876000010969001,"id_string":"170876000010969001"}]}}""");
        var entry = new TimeEntry { Date = new DateOnly(2026, 11, 5), Duration = TimeSpan.FromMinutes(95), Comment = "Analyse" };

        var id = await Connector.LogTimeAsync("1001:2002", entry, CancellationToken.None);

        Assert.Equal("170876000010969001", id);
        var (token, tokenBody) = _handler.Requests[0];
        Assert.Equal("https://accounts.zoho.eu/oauth/v2/token", token.RequestUri!.ToString());
        Assert.Contains("grant_type=refresh_token", tokenBody);
        Assert.Contains("refresh_token=refresh-1", tokenBody);

        var (log, body) = _handler.Requests[1];
        Assert.Equal("https://projectsapi.zoho.eu/restapi/portal/647154632/projects/1001/tasks/2002/logs/", log.RequestUri!.ToString());
        Assert.Equal("Zoho-oauthtoken", log.Headers.Authorization!.Scheme);
        Assert.Equal("access-1", log.Headers.Authorization.Parameter);
        var form = System.Web.HttpUtility.ParseQueryString(body);
        Assert.Equal("11-05-2026", form["date"]);
        Assert.Equal("01:35", form["hours"]);
        Assert.Equal("Billable", form["bill_status"]);
        Assert.Equal("Analyse", form["notes"]);
    }

    [Fact]
    public async Task Reuses_access_token_and_retries_once_after_401()
    {
        WithToken("a1")
            .Respond(HttpStatusCode.OK, """{"portals":[{"id":1,"id_string":"647154632","name":"acme"}]}""")
            .Respond(HttpStatusCode.Unauthorized, """{"error":{"message":"invalid token"}}""");
        WithToken("a2").Respond(HttpStatusCode.OK, """{"portals":[]}""");

        var connector = Connector;
        var portals = await connector.ListPortalsAsync(CancellationToken.None);
        await connector.ListPortalsAsync(CancellationToken.None);

        Assert.Equal(("647154632", "acme"), portals.Single());
        Assert.Equal(5, _handler.Requests.Count);
        Assert.Equal("a2", _handler.Requests[4].Request.Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task Refresh_error_in_200_body_is_permanent()
    {
        _handler.Respond(HttpStatusCode.OK, """{"error":"invalid_code"}""");
        var ex = await Assert.ThrowsAsync<ConnectorException>(() => Connector.ListPortalsAsync(CancellationToken.None));
        Assert.Contains("invalid_code", ex.Message);
    }

    [Fact]
    public async Task Missing_refresh_token_is_explained()
    {
        _config.Options.Clear();
        var ex = await Assert.ThrowsAsync<ConnectorException>(() => Connector.ListPortalsAsync(CancellationToken.None));
        Assert.Contains("Self Client", ex.Message);
    }

    [Fact]
    public async Task My_tasks_become_work_items_with_project_and_task_ids()
    {
        WithToken().Respond(HttpStatusCode.OK, """
            {"tasks":[
              {"id":2002,"id_string":"2002","key":"DC-T12","name":"API facturation","completed":false,
               "status":{"name":"En cours"},"project":{"id":1001,"name":"Facturation"}},
              {"id":2003,"key":"DC-T13","name":"Sans projet explicite","completed":false,
               "link":{"self":{"url":"https://projectsapi.zoho.eu/restapi/portal/647154632/projects/1009/tasks/2003/"}}},
              {"id":2004,"key":"DC-T14","name":"Terminée","completed":true,"project":{"id":1001}}
            ]}
            """);

        var items = await Connector.FetchAssignedAsync(CancellationToken.None);

        Assert.Equal(2, items.Count);
        Assert.Equal("1001:2002", items[0].ExternalId);
        Assert.Equal("DC-T12", items[0].Reference);
        Assert.Equal("Facturation", items[0].Project);
        Assert.Equal("1009:2003", items[1].ExternalId);
        Assert.Contains("/restapi/portal/647154632/mytasks/", _handler.Requests[1].Request.RequestUri!.ToString());
    }

    [Fact]
    public async Task Exchanges_self_client_code_for_refresh_token()
    {
        _handler.Respond(HttpStatusCode.OK, """{"access_token":"a","refresh_token":"r-new","expires_in":3600}""");

        var refresh = await ZohoProjectsConnector.ExchangeGrantCodeAsync(new HttpClient(_handler), _config, " 1000.code ", CancellationToken.None);

        Assert.Equal("r-new", refresh);
        Assert.Contains("grant_type=authorization_code", _handler.Requests[0].Body);
        Assert.Contains("code=1000.code", _handler.Requests[0].Body);
    }

    [Fact]
    public async Task Creating_a_task_requires_a_target_project()
    {
        await Assert.ThrowsAsync<ConnectorException>(() => Connector.CreateWorkItemAsync("x", null, CancellationToken.None));

        _config.Options[ZohoProjectsConnector.DefaultProjectOption] = "1001";
        WithToken().Respond(HttpStatusCode.Created, """{"tasks":[{"id":3000,"id_string":"3000","key":"DC-T99","name":"Réunion client"}]}""");

        var item = await Connector.CreateWorkItemAsync("Réunion client", null, CancellationToken.None);

        Assert.Equal("1001:3000", item.ExternalId);
        Assert.Equal("DC-T99", item.Reference);
    }
}

public sealed class ConnectorOptionsStoreTests : IDisposable
{
    private readonly TempStore _db = new();
    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Options_and_work_item_reference_roundtrip()
    {
        var config = new ConnectorConfig { Name = "Zoho", Type = "zoho-projects", BaseUrl = "https://projectsapi.zoho.eu", Secret = "s" };
        config.Options[ZohoProjectsConnector.RefreshTokenOption] = "refresh";
        await _db.Store.SaveConnectorAsync(config);

        var loaded = (await _db.Store.GetConnectorsAsync()).Single();
        Assert.Equal("refresh", loaded.Option("refreshtoken"));

        var item = new WorkItem { ConnectorId = config.Id, ExternalId = "1001:2002", Title = "API", Reference = "DC-T12" };
        await _db.Store.SaveWorkItemsAsync([item]);
        var found = (await _db.Store.SearchWorkItemsAsync("DC-T12")).Single();
        Assert.Equal("DC-T12 · API", found.Display);

        // Une mise à jour sans référence ne l'efface pas.
        await _db.Store.SaveWorkItemsAsync([new WorkItem { ConnectorId = config.Id, ExternalId = "1001:2002", Title = "API v2" }]);
        Assert.Equal("DC-T12", (await _db.Store.GetWorkItemAsync(item.Key))!.Reference);
    }

    [Fact]
    public void Time_entry_external_id_keeps_composite_ids()
    {
        var entry = new TimeEntry { WorkItemKey = WorkItem.BuildKey(Guid.NewGuid(), "1001:2002") };
        Assert.Equal("1001:2002", entry.ExternalId);
    }
}
