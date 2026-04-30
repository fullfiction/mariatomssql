using Microsoft.Extensions.Logging;
using DbMigrator.Models;
using DbMigrator.Models.Domain;
using DbMigrator.Models.State;
using System.Text.Json;

namespace DbMigrator.Services;

public class StatusLogger
{
    private readonly ILogger<StatusLogger> _logger;
    private readonly string _stateFilePath;
    private readonly Timer _timer;
    private volatile bool _disposed;

    public StatusLogger(ILogger<StatusLogger> logger, MigrationConfig config)
    {
        _logger = logger;
        _stateFilePath = config.Migration.StateFile;
        _timer = new Timer(LogStatus, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    private void LogStatus(object? state)
    {
        try
        {
            if (_disposed || !File.Exists(_stateFilePath))
                return;

            var json = File.ReadAllText(_stateFilePath);
            var migrationState = JsonSerializer.Deserialize<MigrationState>(json);

            if (migrationState is not { Status: "Running" })
                return;

            var completed = migrationState.CompletedTables.Count;
            var failed = migrationState.FailedTables.Count;
            var skipped = migrationState.SkippedTables.Count;
            var inProgress = migrationState.CurrentTables.Count;
            var processed = completed + failed + skipped;
            var total = migrationState.TotalTablesToProcess;

            // Don't show 100% if there are still tables in progress
            var actualProcessed = inProgress > 0 ? processed : processed;
            var progress = total > 0 ? Math.Min(100, processed * 100 / total) : 0;

            // Cap at 99% if tables are still running
            if (inProgress > 0 && progress >= 100)
            {
                progress = 99;
            }

            var elapsed = DateTime.UtcNow - migrationState.StartedAt;

            var actualTotal = Math.Max(total, processed + inProgress);

            _logger.LogInformation("Migration Status: {Progress}% ({Processed}/{Total}) | ✓ {Completed} ✗ {Failed} ⊘ {Skipped} | Elapsed: {Elapsed} | Rows: {TotalRows:N0}",
                progress, processed, actualTotal, completed, failed, skipped, elapsed.ToString(@"hh\:mm\:ss"), migrationState.TotalRowsMigrated);

            var currentTables = new List<string>(migrationState.CurrentTables);
            var tableProgress = migrationState.TableProgress;

            var staleThreshold = DateTime.UtcNow.AddSeconds(-60);
            var staleTables = tableProgress
                .Where(kvp => kvp.Value.LastUpdated < staleThreshold)
                .Select(kvp => kvp.Key)
                .ToList();

            foreach (var staleTable in staleTables)
            {
                currentTables.Remove(staleTable);
            }

            if (currentTables.Count <= 0) return;
            foreach (var tableName in currentTables.OrderBy(t => t))
            {
                if (tableProgress.TryGetValue(tableName, out var progressInfo))
                {
                    var processedRows = progressInfo.ProcessedRows;
                    var totalRows = progressInfo.TotalRows;
                    var percentage = progressInfo.PercentageComplete;

                    var barWidth = 20;
                    var filledWidth = (int)(barWidth * percentage / 100.0);
                    var progressBar = new string('█', filledWidth) + new string('░', barWidth - filledWidth);

                    _logger.LogInformation("    {TableName}: [{ProgressBar}] {Percentage}% ({ProcessedRows:N0}/{TotalRows:N0})",
                        tableName, progressBar, percentage, processedRows, totalRows);
                }
                else
                {
                    _logger.LogInformation("    {TableName}: [░░░░░░░░░░░░░░░░░░░░] 0% (starting...)", tableName);
                }
            }
        }
        catch
        {
            // Ignore errors in status logging
        }
    }
    
    public void Dispose()
    {
        _disposed = true;
        _timer?.Dispose();
    }
}