using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using TradingFlow.Engine.Storage;

namespace TradingFlow.Cli;

/// <summary>
/// Handles operational reconciliation acknowledgement and SQLite database backup/restore CLI subcommands
/// extracted from <c>Program.cs</c>.
/// </summary>
internal static class OpsAndBackupCommands
{
    /// <summary>Dispatches <c>ops ack</c>, <c>database-backup</c>, and <c>database-restore</c>; returns true if handled.</summary>
    public static async Task<bool> TryExecuteAsync(string[] args, JsonSerializerOptions serializerOptions)
    {
        if (args.Length > 1 &&
            args[0].Equals("ops", StringComparison.OrdinalIgnoreCase) &&
            args[1].Equals("ack", StringComparison.OrdinalIgnoreCase))
        {
            var serviceUrl = RequireStringOption(args, "--url").TrimEnd('/');
            var reconciliationId = Guid.Parse(RequireStringOption(args, "--reconciliation-id"));
            var actor = RequireStringOption(args, "--actor");
            var reason = RequireStringOption(args, "--reason");
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            using var response = await client.PostAsJsonAsync(
                $"{serviceUrl}/api/operations/reconciliations/{reconciliationId:D}/ack",
                new { actor, reason });
            var payload = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"Reconciliation acknowledgement failed with HTTP {(int)response.StatusCode}: {payload}");
            }

            Console.WriteLine(payload);
            return true;
        }

        if (args.Length > 0 && args[0].Equals("database-backup", StringComparison.OrdinalIgnoreCase))
        {
            var databasePath = RequireStringOption(args, "--database");
            var backupRoot = RequireStringOption(args, "--backup-root");
            var operationalDateText = RequireStringOption(args, "--operational-date");
            var operationalDate = DateOnly.ParseExact(
                operationalDateText,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture);
            var service = new TradingFlow.Data.Backups.SqliteDatabaseBackupService(
                databasePath,
                backupRoot,
                AtomicFileArtifactWriter.Instance);
            var result = await service.CreateDailyBackupAsync(operationalDate);
            Console.WriteLine(JsonSerializer.Serialize(result, serializerOptions));
            return true;
        }

        if (args.Length > 0 && args[0].Equals("database-restore", StringComparison.OrdinalIgnoreCase))
        {
            var backupPath = RequireStringOption(args, "--backup");
            var destinationPath = RequireStringOption(args, "--destination");
            var service = new TradingFlow.Data.Backups.SqliteDatabaseRestoreService();
            var result = await service.RestoreToEmptyAsync(backupPath, destinationPath);
            Console.WriteLine(JsonSerializer.Serialize(result, serializerOptions));
            return true;
        }

        return false;
    }

    // Reads a required "--option value" or "--option=value" CLI argument, throwing when absent.
    private static string RequireStringOption(string[] args, string name) => CliArgumentParser.RequireString(args, name);
}
