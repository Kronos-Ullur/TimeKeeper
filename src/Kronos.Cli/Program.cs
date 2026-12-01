using Kronos.Cli;
using Kronos.Core.Abstractions;
using Kronos.Core.Services;
using Kronos.Infrastructure.Persistence;

// Même base que l'application : %LOCALAPPDATA%\Kronos\kronos.db (SQLite en WAL, accès concurrent sûr).
var dataFolder = Environment.GetEnvironmentVariable("KRONOS_DATA_FOLDER") is { Length: > 0 } custom
    ? custom
    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kronos");

Console.OutputEncoding = System.Text.Encoding.UTF8;

if (args.Length < 2 || !args[0].Equals("ai", StringComparison.OrdinalIgnoreCase) || !args[1].Equals("log", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine(AiLogCommand.Usage);
    return args.Length == 0 || args.Contains("--help") || args.Contains("-h") ? 0 : 2;
}

try
{
    var clock = new SystemClock();
    var report = AiLogCommand.Parse(args[2..], clock.Now);

    var store = new SqliteKronosStore(Path.Combine(dataFolder, "kronos.db"), new DpapiSecretProtector());
    var service = new AiSessionService(store, store, new TimeEntryService(store, store, clock), clock);
    var session = await service.ReportAsync(report);

    var ticket = await service.ResolveTicketAsync(session);
    Console.WriteLine($"✓ {DurationParser.Format(session.Active)} de « {session.Tool} » enregistrées dans Kronos ({session.Start:dd/MM HH:mm}).");
    Console.WriteLine(ticket is not null
        ? $"  Ticket reconnu : {ticket.Display} — à valider dans l'onglet « Sessions IA »."
        : session.TicketHint is { } hint
            ? $"  Référence « {hint} » introuvable dans les tickets importés : choisissez le ticket dans « Sessions IA »."
            : "  Aucun ticket reconnu : choisissez-le dans l'onglet « Sessions IA ».");
    return 0;
}
catch (CliException ex)
{
    Console.Error.WriteLine($"Erreur : {ex.Message}");
    Console.Error.WriteLine("kronos-cli --help pour l'aide.");
    return 2;
}
catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
{
    Console.Error.WriteLine($"Erreur : {ex.Message}");
    return 1;
}
