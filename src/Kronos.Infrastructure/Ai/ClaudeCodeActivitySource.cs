using System.Globalization;
using System.Text;
using System.Text.Json;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;

namespace Kronos.Infrastructure.Ai;

/// <summary>
/// Lit l'historique local de Claude Code (un fichier JSONL par session dans ~/.claude/projects/&lt;projet&gt;/).
/// Chaque ligne horodatée (message, réponse, résultat d'outil) porte le dossier et la branche git.
/// La lecture est incrémentale : la position atteinte dans chaque fichier est mémorisée après validation.
/// </summary>
public sealed class ClaudeCodeActivitySource(string cursorFile, string? defaultRoot = null) : IAiActivitySource
{
    public const string ToolName = "Claude Code";
    private const string KeyPrefix = "claude-code:";

    private Dictionary<string, long>? _cursor;
    private Dictionary<string, long>? _pending;

    public string Tool => ToolName;

    public static string DefaultRoot()
    {
        var config = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        var home = string.IsNullOrWhiteSpace(config)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude")
            : config;
        return Path.Combine(home, "projects");
    }

    public string RootFor(AiTrackingSettings settings) =>
        string.IsNullOrWhiteSpace(settings.ClaudeProjectsFolder) ? defaultRoot ?? DefaultRoot() : settings.ClaudeProjectsFolder.Trim();

    public async Task<AiActivityBatch> ReadNewAsync(AiTrackingSettings settings, DateTime since, CancellationToken ct)
    {
        var root = RootFor(settings);
        if (!Directory.Exists(root)) return AiActivityBatch.Empty;

        var cursor = _cursor ??= LoadCursor();
        var next = new Dictionary<string, long>(cursor, StringComparer.OrdinalIgnoreCase);
        var events = new List<AiActivityEvent>();
        var titles = new Dictionary<string, string>();

        // Uniquement les sessions principales : les sous-agents (sous-dossiers) travaillent pendant que la session attend.
        foreach (var file in Directory.EnumerateDirectories(root).SelectMany(d => SafeFiles(d)))
        {
            ct.ThrowIfCancellationRequested();
            var info = new FileInfo(file);
            if (info.LastWriteTime < since) continue;

            var offset = cursor.GetValueOrDefault(file);
            if (offset > info.Length) offset = 0; // fichier réécrit
            if (offset == info.Length) continue;

            var (consumed, lines) = await ReadCompleteLinesAsync(file, offset, ct);
            next[file] = offset + consumed;
            foreach (var line in lines) Parse(line, since, events, titles);
        }

        _pending = next;
        return new AiActivityBatch(events, titles);
    }

    public void Commit()
    {
        if (_pending is null) return;
        _cursor = _pending;
        _pending = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(cursorFile))!);
            File.WriteAllText(cursorFile, JsonSerializer.Serialize(_cursor));
        }
        catch (IOException) { } // relu la prochaine fois ; les doublons sont écartés à l'intégration
    }

    private static IEnumerable<string> SafeFiles(string directory)
    {
        try { return Directory.GetFiles(directory, "*.jsonl", SearchOption.TopDirectoryOnly); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>Lit les lignes complètes à partir de la position donnée (la dernière, en cours d'écriture, est laissée).</summary>
    private static async Task<(long Consumed, List<string> Lines)> ReadCompleteLinesAsync(string file, long offset, CancellationToken ct)
    {
        byte[] buffer;
        try
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream.Seek(offset, SeekOrigin.Begin);
            buffer = new byte[stream.Length - offset];
            await stream.ReadExactlyAsync(buffer, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException)
        {
            return (0, []);
        }

        var lines = new List<string>();
        int start = 0;
        for (int i = 0; i < buffer.Length; i++)
        {
            if (buffer[i] != (byte)'\n') continue;
            if (i > start) lines.Add(Encoding.UTF8.GetString(buffer, start, i - start));
            start = i + 1;
        }
        return (start, lines);
    }

    internal static void Parse(string line, DateTime since, List<AiActivityEvent> events, Dictionary<string, string> titles)
    {
        // Filtre rapide : on ne décode que les lignes utiles.
        var isTitle = line.Contains("\"ai-title\"", StringComparison.Ordinal);
        if (!isTitle && !line.Contains("\"timestamp\"", StringComparison.Ordinal)) return;

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Str(root, "sessionId") is not { Length: > 0 } sessionId) return;
            var key = KeyPrefix + sessionId;

            switch (Str(root, "type"))
            {
                case "ai-title" when Str(root, "aiTitle") is { Length: > 0 } title:
                    titles[key] = title.Trim();
                    return;
                case "user" or "assistant":
                    break;
                default:
                    return;
            }

            if (Str(root, "timestamp") is not { } ts ||
                !DateTime.TryParse(ts, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)) return;
            at = at.Kind == DateTimeKind.Local ? at : at.ToLocalTime();
            if (at < since) return;

            events.Add(new AiActivityEvent(ToolName, key, DateTime.SpecifyKind(at, DateTimeKind.Unspecified),
                Str(root, "cwd"), Str(root, "gitBranch")));
        }
        catch (JsonException)
        {
            // ligne tronquée ou d'un format inconnu : ignorée
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private Dictionary<string, long> LoadCursor()
    {
        try
        {
            if (File.Exists(cursorFile) &&
                JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(cursorFile)) is { } saved)
                return new Dictionary<string, long>(saved, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or JsonException) { }
        return new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
    }
}
