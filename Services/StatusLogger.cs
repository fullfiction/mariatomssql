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

        // Start timer to log status every 5 seconds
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

            // Handle current tables for multithreaded migration with detailed progress
            var currentTables = migrationState.CurrentTables ?? new List<string>();
            var tableProgress = migrationState.TableProgress ?? new Dictionary<string, TableProgress>();

            string currentDisplay;
            if (currentTables.Count == 0)
            {
                currentDisplay = "None";
            }
            else if (currentTables.Count == 1)
            {
                var tableName = currentTables[0];
                if (tableProgress.ContainsKey(tableName))
                {
                    var progress_info = tableProgress[tableName];
                    currentDisplay = $"{tableName} ({progress_info.PercentageComplete}%)";
                }
                else
                {
                    currentDisplay = tableName;
                }
            }
            else if (currentTables.Count <= 3)
            {
                var tableDetails = currentTables.Select(tableName =>
                {
                    if (tableProgress.ContainsKey(tableName))
                    {
                        var progress_info = tableProgress[tableName];
                        return $"{tableName} ({progress_info.PercentageComplete}%)";
                    }
                    return tableName;
                });
                currentDisplay = string.Join(", ", tableDetails);
            }
            else
            {
                var firstTwo = currentTables.Take(2).Select(tableName =>
                {
                    if (tableProgress.ContainsKey(tableName))
                    {
                        var progress_info = tableProgress[tableName];
                        return $"{tableName} ({progress_info.PercentageComplete}%)";
                    }
                    return tableName;
                });
                currentDisplay = $"{string.Join(", ", firstTwo)}, +{currentTables.Count - 2} more";
            }

            Console.WriteLine($"Migration Status: {progress}% ({processed}/{actualTotal}) | " +
                             $"✓ {completed} ✗ {failed} ⊘ {skipped} | " +
                             $"Current: {currentDisplay} | " +
                             $"Elapsed: {elapsed:hh\\:mm\\:ss} | " +
                             $"Rows: {migrationState.TotalRowsMigrated:N0}");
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