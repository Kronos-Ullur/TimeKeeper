using System.Net;
using System.Text;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;
using Kronos.Infrastructure.Persistence;

namespace Kronos.Tests;

public sealed class FakeClock(DateTime now) : IClock
{
    public DateTime Now { get; set; } = now;
    public void Advance(TimeSpan by) => Now += by;
}

/// <summary>Base SQLite jetable par test.</summary>
public sealed class TempStore : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kronos-tests", Guid.NewGuid().ToString("N"));

    public TempStore() => Store = new SqliteKronosStore(Path.Combine(_dir, "test.db"), new PlainTextSecretProtector());

    public SqliteKronosStore Store { get; }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }
}

public sealed class FakeConnector : IProjectConnector
{
    public List<(string Id, TimeEntry Entry)> Logged { get; } = [];
    public Func<string, TimeEntry, string>? OnLog { get; set; }
    public List<RemoteWorkItem> Assigned { get; } = [];
    public bool OffersOnlyAssigned { get; set; }

    public Task<string> TestConnectionAsync(CancellationToken ct) => Task.FromResult("ok");
    public Task<IReadOnlyList<RemoteWorkItem>> FetchAssignedAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<RemoteWorkItem>>(Assigned);
    public Task<IReadOnlyList<RemoteWorkItem>> SearchAsync(string text, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<RemoteWorkItem>>(Assigned.Where(a => a.Title.Contains(text, StringComparison.OrdinalIgnoreCase)).ToList());

    public Task<string> LogTimeAsync(string externalId, TimeEntry entry, CancellationToken ct)
    {
        var id = OnLog?.Invoke(externalId, entry) ?? $"wl-{Logged.Count + 1}";
        Logged.Add((externalId, entry));
        return Task.FromResult(id);
    }

    public List<(SentTime Sent, TimeEntry Entry)> Updated { get; } = [];
    public List<SentTime> Deleted { get; } = [];
    public Action<SentTime>? OnDelete { get; set; }

    public Task<string> UpdateTimeAsync(SentTime sent, TimeEntry entry, CancellationToken ct)
    {
        Updated.Add((sent, entry));
        return Task.FromResult(sent.RemoteId);
    }

    public Task DeleteTimeAsync(SentTime sent, CancellationToken ct)
    {
        OnDelete?.Invoke(sent);
        Deleted.Add(sent);
        return Task.CompletedTask;
    }

    public Task<RemoteWorkItem> CreateWorkItemAsync(string title, string? description, CancellationToken ct) =>
        Task.FromResult(new RemoteWorkItem("NEW-1", title, "P", "Open", "https://x/NEW-1"));
}

public sealed class FakeConnectorFactory(FakeConnector connector) : IConnectorFactory
{
    public IProjectConnector Create(ConnectorConfig config) => connector;
}

/// <summary>Handler HTTP scripté : enregistre les requêtes et renvoie les réponses prévues.</summary>
public sealed class ScriptedHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses = new();
    public List<(HttpRequestMessage Request, string Body)> Requests { get; } = [];

    public ScriptedHandler Respond(HttpStatusCode code, string json = "{}")
    {
        _responses.Enqueue(_ => new HttpResponseMessage(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        return this;
    }

    public ScriptedHandler Throw(Exception ex)
    {
        _responses.Enqueue(_ => throw ex);
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        Requests.Add((request, body));
        return _responses.Dequeue()(request);
    }
}
