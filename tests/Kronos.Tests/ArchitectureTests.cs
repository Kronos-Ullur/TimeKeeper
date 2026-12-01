using System.Net;
using System.Reflection;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;
using Kronos.Infrastructure.Connectors;
using Kronos.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace Kronos.Tests;

/// <summary>Règles d'architecture : les dépendances ne vont que vers le cœur.</summary>
public class LayeringTests
{
    private static IEnumerable<string> Referenced(Assembly assembly) =>
        assembly.GetReferencedAssemblies().Select(a => a.Name!);

    [Fact]
    public void Core_depends_on_nothing_but_the_framework()
    {
        var core = typeof(TimeEntry).Assembly;
        Assert.DoesNotContain(Referenced(core), n => n.StartsWith("Kronos.", StringComparison.Ordinal));
        Assert.DoesNotContain(Referenced(core), n => n.StartsWith("Microsoft.Data", StringComparison.Ordinal) ||
                                                     n.StartsWith("Microsoft.Identity", StringComparison.Ordinal) ||
                                                     n.StartsWith("PresentationFramework", StringComparison.Ordinal));
    }

    [Fact]
    public void Infrastructure_does_not_depend_on_the_ui()
    {
        Assert.DoesNotContain(Referenced(typeof(SqliteKronosStore).Assembly), n => n == "Kronos" || n.StartsWith("Presentation", StringComparison.Ordinal));
    }

    [Fact]
    public void View_models_only_use_core_abstractions_and_ui_services()
    {
        var viewModels = typeof(Kronos.App.ViewModels.MainViewModel).Assembly.GetTypes()
            .Where(t => t.Namespace == "Kronos.App.ViewModels");
        var offenders = viewModels
            .SelectMany(t => t.GetConstructors().SelectMany(c => c.GetParameters()).Select(p => (t.Name, p.ParameterType)))
            .Where(x => x.ParameterType.Namespace?.StartsWith("Kronos.Infrastructure", StringComparison.Ordinal) == true)
            .Select(x => $"{x.Name} ← {x.ParameterType.Name}")
            .ToList();
        Assert.Empty(offenders);
    }
}

public class ConnectorRegistryTests
{
    private readonly ScriptedHandler _handler = new();
    private ConnectorRegistry Registry => new(ConnectorRegistry.BuiltIn(new HttpClient(_handler)));

    [Fact]
    public void Exposes_built_in_tools_and_creates_matching_connectors()
    {
        Assert.Equal(["jira", "jira-datacenter", "azure-devops", "kantree", "zoho-projects"], Registry.Descriptors.Select(d => d.Type));
        Assert.IsType<KantreeConnector>(Registry.Create(new ConnectorConfig { Type = "KANTREE" }));
    }

    [Fact]
    public void Unknown_type_is_a_connector_error()
    {
        Assert.Null(Registry.Find("trello"));
        Assert.Throws<ConnectorException>(() => Registry.Create(new ConnectorConfig { Type = "trello" }));
    }

    [Fact]
    public void Validation_reports_missing_required_fields_and_https()
    {
        var jira = Registry.Find("jira")!;
        var config = new ConnectorConfig { Type = "jira", BaseUrl = "https://x.atlassian.net", Secret = "t" };
        Assert.Contains("E-mail", jira.Validate(config));
        config.UserName = "a@b.c";
        Assert.Null(jira.Validate(config));
        config.BaseUrl = "http://x.atlassian.net";
        Assert.Contains("https", jira.Validate(config));
    }

    [Fact]
    public async Task Zoho_prepare_exchanges_transient_code_for_refresh_token()
    {
        _handler.Respond(HttpStatusCode.OK, """{"access_token":"a","refresh_token":"r-1","expires_in":3600}""");
        var zoho = Registry.Find("zoho-projects")!;
        var config = new ConnectorConfig { Type = "zoho-projects", BaseUrl = "https://projectsapi.zoho.eu", UserName = "id", Secret = "s" };
        Assert.StartsWith("⚠", zoho.Status(config));

        await zoho.PrepareAsync(config, new Dictionary<string, string> { [ZohoProjectsDescriptor.GrantCodeField] = "1000.code" }, CancellationToken.None);

        Assert.Equal("r-1", config.Option(ZohoProjectsConnector.RefreshTokenOption));
        Assert.StartsWith("✓", zoho.Status(config));
        Assert.Equal("https://accounts.zoho.eu/oauth/v2/token", _handler.Requests.Single().Request.RequestUri!.ToString());
    }

    [Fact]
    public async Task Prepare_without_transient_value_does_nothing()
    {
        var zoho = Registry.Find("zoho-projects")!;
        await zoho.PrepareAsync(new ConnectorConfig(), new Dictionary<string, string>(), CancellationToken.None);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public void Every_field_key_maps_to_a_config_value()
    {
        foreach (var descriptor in Registry.Descriptors)
        foreach (var field in descriptor.Fields.Where(f => f.Kind != ConnectorFieldKind.Transient))
        {
            var config = new ConnectorConfig();
            config.SetValue(field.Key, "valeur");
            Assert.Equal("valeur", config.GetValue(field.Key));
        }
    }
}

public class ConnectorConfigTests
{
    [Fact]
    public void Standard_keys_map_to_properties_and_others_to_options()
    {
        var config = new ConnectorConfig();
        config.SetValue(ConnectorConfig.BaseUrlKey, " https://x.io/ ");
        config.SetValue("TimeField", "Temps");
        Assert.Equal("https://x.io", config.BaseUrl);
        Assert.Equal("Temps", config.Options["timefield"]);

        config.SetValue("TimeField", "  ");
        Assert.False(config.Options.ContainsKey("TimeField"));
    }
}

public sealed class StoreMigrationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kronos-tests", Guid.NewGuid().ToString("N"));
    private string Db => Path.Combine(_dir, "legacy.db");

    public StoreMigrationTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private void Exec(string sql)
    {
        using var c = new SqliteConnection($"Data Source={Db}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public async Task Upgrades_v1_database_connector_kinds_and_running_timer()
    {
        // Schéma et données de la v1 : type numérique, chronomètre dans les préférences.
        Exec("""
            CREATE TABLE connectors (id TEXT PRIMARY KEY, name TEXT NOT NULL, kind INTEGER NOT NULL, base_url TEXT NOT NULL,
                project TEXT NOT NULL, user_name TEXT NOT NULL, secret TEXT NOT NULL, work_item_type TEXT NOT NULL, enabled INTEGER NOT NULL);
            INSERT INTO connectors VALUES ('11111111-1111-1111-1111-111111111111','ADO',2,'https://dev.azure.com/acme','P','','pat','Task',1);
            CREATE TABLE kv (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            INSERT INTO kv VALUES ('settings', '{"ReminderIntervalMinutes":45,"RunningTimer":{"Label":"ABC-1 · Login","StartedAt":"2026-11-25T09:00:00"}}');
            """);

        var store = new SqliteKronosStore(Db, new PlainTextSecretProtector());

        var connector = (await store.GetConnectorsAsync()).Single();
        Assert.Equal("azure-devops", connector.Type);
        Assert.Equal("ABC-1 · Login", (await store.GetRunningTimerAsync())!.Label);
        Assert.Equal(45, (await store.GetSettingsAsync()).ReminderIntervalMinutes);

        // Une fois écrit séparément, l'état d'exécution ne dépend plus des préférences.
        await store.SetRunningTimerAsync(null);
        Assert.Null(await store.GetRunningTimerAsync());
    }

    [Fact]
    public async Task Last_call_sync_is_stored_independently_of_settings()
    {
        var store = new SqliteKronosStore(Db, new PlainTextSecretProtector());
        Assert.Null(await store.GetLastCallSyncAsync());
        var at = new DateTime(2026, 11, 25, 10, 30, 0);
        await store.SetLastCallSyncAsync(at);
        await store.SaveSettingsAsync(new KronosSettings()); // n'écrase pas l'état d'exécution
        Assert.Equal(at, await store.GetLastCallSyncAsync());
    }
}
