using Kronos.Cli;
using Kronos.Core.Models;
using Kronos.Core.Services;
using Kronos.Infrastructure.Ai;

namespace Kronos.Tests;

public class TicketReferenceTests
{
    [Theory]
    [InlineData("feature/ABC-123-login", "ABC-123")]
    [InlineData("bugfix/abc-42", "ABC-42")]
    [InlineData("users/dev/4512-fix-save", "4512")]
    [InlineData("Correctif AB#77 du formulaire", "77")]
    [InlineData("feature/DC-T12-export", "DC-T12")]
    public void Finds_the_ticket_reference(string text, string expected) =>
        Assert.Equal(expected, TicketReferences.Extract(text).First());

    [Theory]
    [InlineData("main")]
    [InlineData("HEAD")]
    [InlineData("")]
    [InlineData(null)]
    public void Ignores_branches_without_reference(string? text) => Assert.Empty(TicketReferences.Extract(text));
}

public sealed class AiSessionServiceTests : IDisposable
{
    private readonly TempStore _db = new();
    private readonly FakeClock _clock = new(new DateTime(2026, 11, 27, 12, 0, 0));
    private readonly AiSessionService _service;
    private readonly AiTrackingSettings _settings = new() { IdleGapMinutes = 5, MinimumMinutes = 2 };
    private static readonly Guid Jira = Guid.NewGuid();

    public AiSessionServiceTests()
    {
        var s = _db.Store;
        _service = new AiSessionService(s, s, new TimeEntryService(s, s, _clock), _clock);
    }

    public void Dispose() => _db.Dispose();

    private static AiActivityEvent At(int hour, int minute, string branch = "feature/ABC-123-login", string session = "claude-code:s1") =>
        new(ClaudeCodeActivitySource.ToolName, session, new DateTime(2026, 11, 27, hour, minute, 0), @"C:\src\kronos", branch);

    private static AiActivityBatch Batch(params AiActivityEvent[] events) => new(events, new Dictionary<string, string>());

    private async Task<IReadOnlyList<AiSession>> Sessions() =>
        await _db.Store.GetAiSessionsAsync(new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 30));

    [Fact]
    public async Task Active_time_excludes_pauses_longer_than_the_idle_gap()
    {
        await _service.IngestAsync(Batch(At(10, 0), At(10, 2), At(10, 4), At(10, 30), At(10, 31)), _settings);

        var session = (await Sessions()).Single();
        Assert.Equal(TimeSpan.FromMinutes(5), session.Active); // 2 + 2 + (pause de 26 min exclue) + 1
        Assert.Equal((new DateTime(2026, 11, 27, 10, 0, 0), new DateTime(2026, 11, 27, 10, 31, 0)), (session.Start, session.End));
        Assert.Equal("ABC-123", session.TicketHint);
        Assert.Equal("kronos", session.FolderName);
    }

    [Fact]
    public async Task Later_reads_extend_the_session_and_skip_already_seen_events()
    {
        await _service.IngestAsync(Batch(At(10, 0), At(10, 3)), _settings);
        var titles = new Dictionary<string, string> { ["claude-code:s1"] = "Correctif de l'enregistrement" };
        await _service.IngestAsync(new AiActivityBatch([At(10, 3), At(10, 6)], titles), _settings);

        var session = (await Sessions()).Single();
        Assert.Equal(TimeSpan.FromMinutes(6), session.Active);
        Assert.Equal("Correctif de l'enregistrement", session.Title);
    }

    [Fact]
    public async Task Branch_and_day_changes_split_the_session()
    {
        var nextDay = new AiActivityEvent(ClaudeCodeActivitySource.ToolName, "claude-code:s1", new DateTime(2026, 11, 28, 9, 0, 0), null, "feature/ABC-200");
        await _service.IngestAsync(Batch(At(10, 0), At(10, 4), At(10, 6, "feature/ABC-200"), At(10, 9, "feature/ABC-200"), nextDay), _settings);

        var sessions = (await Sessions()).OrderBy(s => s.Start).ToList();
        Assert.Equal(3, sessions.Count);
        Assert.Equal(["ABC-123", "ABC-200", "ABC-200"], sessions.Select(s => s.TicketHint));
        Assert.Equal(TimeSpan.FromMinutes(4), sessions[0].Active);
        Assert.Equal(TimeSpan.FromMinutes(5), sessions[1].Active); // l'écart de 2 min au changement de branche compte pour la nouvelle
    }

    [Fact]
    public async Task Validated_ticket_becomes_a_normal_pending_worklog()
    {
        await _db.Store.SaveWorkItemsAsync([new WorkItem { ConnectorId = Jira, ExternalId = "ABC-123", Title = "Login", Project = "Alpha" }]);
        await _service.IngestAsync(Batch(At(10, 0), At(10, 4), At(10, 8)), _settings);
        var session = (await Sessions()).Single();
        Assert.True(_service.IsReady(session, _settings));

        var ticket = await _service.ResolveTicketAsync(session);
        Assert.Equal("ABC-123", ticket!.ExternalId);
        var entry = await _service.AssignAsync(session, ticket, "Correctif du formulaire");

        Assert.Equal((TimeSpan.FromMinutes(8), EntrySource.Ai, SyncStatus.Pending), (entry.Duration, entry.Source, entry.SyncStatus));
        Assert.Equal("Correctif du formulaire", entry.Comment);
        Assert.Equal(AiSessionStatus.Assigned, (await Sessions()).Single().Status);
    }

    [Fact]
    public async Task Work_after_validation_opens_a_new_session()
    {
        await _service.IngestAsync(Batch(At(10, 0), At(10, 4)), _settings);
        await _service.IgnoreAsync((await Sessions()).Single());

        await _service.IngestAsync(Batch(At(10, 7), At(10, 10)), _settings);

        var sessions = await Sessions();
        Assert.Equal(2, sessions.Count);
        var added = sessions.Single(s => s.Status == AiSessionStatus.New);
        Assert.EndsWith("#2", added.ExternalId);
        Assert.Equal(TimeSpan.FromMinutes(6), added.Active);
    }

    [Fact]
    public async Task Ongoing_and_short_sessions_are_not_ready()
    {
        _clock.Now = new DateTime(2026, 11, 27, 10, 6, 0);
        await _service.IngestAsync(Batch(At(10, 0), At(10, 4)), _settings);
        var session = (await Sessions()).Single();

        Assert.True(_service.IsOngoing(session, _settings));
        Assert.False(_service.IsReady(session, _settings));

        _clock.Now = new DateTime(2026, 11, 27, 11, 0, 0);
        Assert.True(_service.IsReady(session, _settings));
        Assert.False(_service.IsReady(session, new AiTrackingSettings { MinimumMinutes = 10 }));
    }

    [Fact]
    public async Task Reported_work_is_idempotent_per_session_id()
    {
        var start = new DateTime(2026, 11, 27, 14, 0, 0);
        await _service.ReportAsync(new AiWorkReport("GitHub Copilot", start, TimeSpan.FromMinutes(20), Branch: "feature/ABC-9", SessionId: "c1"));
        var updated = await _service.ReportAsync(new AiWorkReport("GitHub Copilot", start, TimeSpan.FromMinutes(35), Ticket: "XYZ-1", SessionId: "c1"));

        var session = (await Sessions()).Single();
        Assert.Equal(updated.Id, session.Id);
        Assert.Equal((TimeSpan.FromMinutes(35), "XYZ-1", "GitHub Copilot"), (session.Active, session.TicketHint, session.Tool));
    }
}

public sealed class ClaudeCodeActivitySourceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kronos-tests", Guid.NewGuid().ToString("N"));
    private string Root => Path.Combine(_dir, "projects");
    private string SessionFile => Path.Combine(Root, "C--src-kronos", "s1.jsonl");
    private static readonly DateTime Since = new(2026, 11, 1);

    public ClaudeCodeActivitySourceTests() => Directory.CreateDirectory(Path.GetDirectoryName(SessionFile)!);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static string Line(string type, string utc, string branch = "feature/ABC-1") =>
        "{\"type\":\"" + type + "\",\"timestamp\":\"" + utc + "\",\"sessionId\":\"s1\",\"cwd\":\"C:\\\\src\\\\kronos\",\"gitBranch\":\"" + branch +
        "\",\"message\":{\"content\":\"…\"}}\n";

    private ClaudeCodeActivitySource Source() => new(Path.Combine(_dir, "cursor.json"), Root);

    [Fact]
    public async Task Reads_timestamped_exchanges_titles_and_only_complete_lines()
    {
        File.WriteAllText(SessionFile,
            """{"type":"permission-mode","sessionId":"s1"}""" + "\n" +
            Line("user", "2026-11-27T09:00:00.000Z") +
            Line("assistant", "2026-11-27T09:01:30.000Z") +
            """{"type":"ai-title","sessionId":"s1","aiTitle":"Connecteur Jira interne"}""" + "\n" +
            """{"type":"user","timestamp":"2026-11-27T09:05""");  // ligne en cours d'écriture
        var sub = Path.Combine(Root, "C--src-kronos", "s1", "subagents");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(sub, "agent.jsonl"), Line("assistant", "2026-11-27T09:02:00.000Z"));

        var batch = await Source().ReadNewAsync(new AiTrackingSettings(), Since, CancellationToken.None);

        Assert.Equal(2, batch.Events.Count);
        var first = batch.Events[0];
        Assert.Equal(("claude-code:s1", @"C:\src\kronos", "feature/ABC-1"), (first.SessionKey, first.Folder, first.Branch));
        Assert.Equal(new DateTime(2026, 11, 27, 9, 0, 0, DateTimeKind.Utc).ToLocalTime(), DateTime.SpecifyKind(first.At, DateTimeKind.Local));
        Assert.Equal("Connecteur Jira interne", batch.Titles["claude-code:s1"]);
    }

    [Fact]
    public async Task Committed_position_is_not_read_again()
    {
        File.WriteAllText(SessionFile, Line("user", "2026-11-27T09:00:00.000Z"));
        var source = Source();
        Assert.Single((await source.ReadNewAsync(new AiTrackingSettings(), Since, CancellationToken.None)).Events);
        source.Commit();

        File.AppendAllText(SessionFile, Line("assistant", "2026-11-27T09:02:00.000Z"));
        var next = await Source().ReadNewAsync(new AiTrackingSettings(), Since, CancellationToken.None); // relit la position sur disque

        Assert.Equal(new DateTime(2026, 11, 27, 9, 2, 0, DateTimeKind.Utc).ToLocalTime().TimeOfDay, next.Events.Single().At.TimeOfDay);
    }

    [Fact]
    public async Task Uncommitted_read_is_read_again()
    {
        File.WriteAllText(SessionFile, Line("user", "2026-11-27T09:00:00.000Z"));
        var source = Source();
        await source.ReadNewAsync(new AiTrackingSettings(), Since, CancellationToken.None);
        Assert.Single((await source.ReadNewAsync(new AiTrackingSettings(), Since, CancellationToken.None)).Events);
    }

    [Fact]
    public async Task Missing_folder_gives_an_empty_batch()
    {
        var batch = await Source().ReadNewAsync(new AiTrackingSettings { ClaudeProjectsFolder = Path.Combine(_dir, "absent") }, Since, CancellationToken.None);
        Assert.Empty(batch.Events);
    }
}

public class AiLogCommandTests
{
    private static readonly DateTime Now = new(2026, 11, 27, 16, 0, 0);

    [Fact]
    public void Duration_defaults_start_to_now_minus_duration_and_branch_from_git()
    {
        var report = AiLogCommand.Parse(["--tool", "GitHub Copilot", "--duration", "40m", "--summary", "Refonte", "--cwd", @"C:\src"],
            Now, _ => "feature/ABC-7");

        Assert.Equal(("GitHub Copilot", new DateTime(2026, 11, 27, 15, 20, 0), TimeSpan.FromMinutes(40)), (report.Tool, report.Start, report.Duration));
        Assert.Equal(("feature/ABC-7", @"C:\src", "Refonte"), (report.Branch, report.Folder, report.Summary));
    }

    [Fact]
    public void Start_and_end_give_the_duration()
    {
        var report = AiLogCommand.Parse(["--start", "14:00", "--end", "15:30", "--ticket", "ABC-1", "--branch", "main"], Now, _ => null);
        Assert.Equal((new DateTime(2026, 11, 27, 14, 0, 0), TimeSpan.FromMinutes(90), "ABC-1", "IA"),
            (report.Start, report.Duration, report.Ticket, report.Tool));
    }

    [Theory]
    [InlineData("--duration", "abc")]
    [InlineData("--start", "14:00")]
    [InlineData("--minutes", "5")]
    public void Invalid_input_is_reported(string option, string value) =>
        Assert.Throws<CliException>(() => AiLogCommand.Parse([option, value], Now, _ => null));
}
