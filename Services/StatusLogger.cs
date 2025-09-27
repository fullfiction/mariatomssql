using Microsoft.Extensions.Logging;
using DbMigrator.Models;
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

            if (migrationState == null || migrationState.Status != "Running")
                return;

            var completed = migrationState.CompletedTables.Count;
            var failed = migrationState.FailedTables.Count;
            var skipped = migrationState.SkippedTables.Count;
            var processed = completed + failed + skipped;
            var total = migrationState.TotalTablesToProcess;

            // Fix percentage calculation - ensure it doesn't exceed 100%
            var progress = total > 0 ? Math.Min(100, processed * 100 / total) : 0;
            var elapsed = DateTime.UtcNow - migrationState.StartedAt;

            // Show actual processed vs original total discovered
            var actualTotal = Math.Max(total, processed); // Handle case where total is incorrect

            // Main status line without current tables
            _logger.LogInformation("Migration Status: {Progress}% ({Processed}/{Total}) | ✓ {Completed} ✗ {Failed} ⊘ {Skipped} | Elapsed: {Elapsed} | Rows: {TotalRows:N0}",
                progress, processed, actualTotal, completed, failed, skipped, elapsed.ToString(@"hh\:mm\:ss"), migrationState.TotalRowsMigrated);

            // Current tables with detailed progress on separate lines
            var currentTables = migrationState.CurrentTables ?? new List<string>();
            var tableProgress = migrationState.TableProgress ?? new Dictionary<string, TableProgress>();

            // Clean up stale entries - remove tables that haven't been updated in 30 seconds
            var staleThreshold = DateTime.UtcNow.AddSeconds(-30);
            var staleTables = tableProgress
                .Where(kvp => kvp.Value.LastUpdated < staleThreshold)
                .Select(kvp => kvp.Key)
                .ToList();

            foreach (var staleTable in staleTables)
            {
                currentTables.Remove(staleTable);
            }

            if (currentTables.Count > 0)
            {
                foreach (var tableName in currentTables.OrderBy(t => t))
                {
                    if (tableProgress.ContainsKey(tableName))
                    {
                        var progressInfo = tableProgress[tableName];
                        var processedRows = progressInfo.ProcessedRows;
                        var totalRows = progressInfo.TotalRows;
                        var percentage = progressInfo.PercentageComplete;

                        // Create a simple progress bar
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