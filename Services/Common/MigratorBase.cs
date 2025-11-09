using System.Text.Json;
using Microsoft.Extensions.Logging;
using DbMigrator.Models;
using DbMigrator.Models.Domain;
using DbMigrator.Models.State;
using DbMigrator.Core.Interfaces;

namespace DbMigrator.Services.Common;

/// <summary>
/// Base class for all migrators with common state management and orchestration logic
/// </summary>
public abstract class MigratorBase : IMigrationOrchestrator
{
    protected readonly MigrationConfig _config;
    protected readonly ILogger _logger;
    protected readonly string _stateFilePath;
    protected MigrationState _state = new();

    protected MigratorBase(MigrationConfig config, ILogger logger)
    {
        _config = config;
        _logger = logger;
        _stateFilePath = config.Migration.StateFile;
        LoadMigrationState();
    }

    public async Task<bool> MigrateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            _logger.LogInformation("Initializing migration: {Direction}", GetMigrationDirection());
            _logger.LogInformation(
                "Migration config - BatchSize: {BatchSize}, MaxConcurrency: {MaxConcurrency}, BatchConcurrency: {BatchConcurrency}, Parallel: {Parallel}",
                _config.Migration.BatchSize, _config.Migration.MaxConcurrency, _config.Migration.BatchConcurrency,
                _config.Migration.EnableParallelMigration);

            UpdateMigrationStatus("Running", DateTime.UtcNow);
            await SaveMigrationStateAsync();

            var tables = await DiscoverTablesAsync(cancellationToken);
            _logger.LogDebug("Table discovery completed. Found {TableCount} tables for migration", tables.Count);
            _logger.LogDebug("Tables to migrate: {TableNames}",
                string.Join(", ", tables.Select(t => $"{t.Schema}.{t.Name}")));

            UpdateTotalTablesToProcess(tables.Count);

            // Set context info for target database (for triggers/constraints tracking)
            await SetTargetContextInfoAsync(cancellationToken);
            _logger.LogDebug("Set context info in target database");

            // Drop/disable target database constraints
            if (_config.Migration.DisableEnableForeignKeys)
            {
                await DropTargetForeignKeysAsync(cancellationToken);
                _logger.LogDebug("Dropped all foreign key constraints in target database before migration");
            }

            if (_config.Migration.DisableEnableChecks)
            {
                await DisableTargetCheckConstraintsAsync(cancellationToken);
                _logger.LogDebug("Disabled check constraints in target database before migration");
            }

            if (_config.Migration.DisableEnableTriggers)
            {
                await DisableTargetTriggersAsync(cancellationToken);
                _logger.LogDebug("Disabled all triggers in target database before migration");
            }

            if (_config.Migration.DisableEnableIndexes)
            {
                await DisableTargetIndexesAsync(cancellationToken);
                _logger.LogDebug("Disabled non-primary key indexes in target database before migration");
            }

            // Migrate tables
            if (_config.Migration.EnableParallelMigration)
            {
                await MigrateTablesParallelAsync(tables, cancellationToken);
            }
            else
            {
                await MigrateTablesSequentialAsync(tables, cancellationToken);
            }

            CompleteMigration();
            await SaveMigrationStateAsync();
            _logger.LogInformation("Data migration completed successfully. Starting cleanup phase...");

            // Re-enable target database constraints
            if (_config.Migration.DisableEnableForeignKeys)
            {
                await RecreateTargetForeignKeysAsync(cancellationToken);
                _logger.LogDebug("Recreated all foreign key constraints in target database after migration");
            }

            if (_config.Migration.DisableEnableChecks)
            {
                await EnableTargetCheckConstraintsAsync(cancellationToken);
                _logger.LogDebug("Re-enabled check constraints in target database after migration");
            }

            if (_config.Migration.DisableEnableTriggers)
            {
                await EnableTargetTriggersAsync(cancellationToken);
                _logger.LogDebug("Re-enabled all triggers in target database after migration");
            }

            if (_config.Migration.DisableEnableIndexes)
            {
                await EnableTargetIndexesAsync(cancellationToken);
                _logger.LogDebug("Re-enabled non-primary key indexes in target database after migration");
            }

            LogMigrationSummary();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Migration failed with error: {ErrorMessage}", ex.Message);
            UpdateMigrationStatus("Failed", null, DateTime.UtcNow);
            await SaveMigrationStateAsync();
            return false;
        }
    }

    #region Abstract Methods - Database Specific Operations

    protected abstract string GetMigrationDirection();
    protected abstract Task<List<TableInfo>> DiscoverTablesAsync(CancellationToken cancellationToken);
    protected abstract Task MigrateSingleTableAsync(TableInfo table, CancellationToken cancellationToken);

    // Target database setup
    protected abstract Task SetTargetContextInfoAsync(CancellationToken cancellationToken);

    // Target database constraint management
    protected abstract Task DropTargetForeignKeysAsync(CancellationToken cancellationToken);
    protected abstract Task RecreateTargetForeignKeysAsync(CancellationToken cancellationToken);
    protected abstract Task DisableTargetCheckConstraintsAsync(CancellationToken cancellationToken);
    protected abstract Task EnableTargetCheckConstraintsAsync(CancellationToken cancellationToken);
    protected abstract Task DisableTargetTriggersAsync(CancellationToken cancellationToken);
    protected abstract Task EnableTargetTriggersAsync(CancellationToken cancellationToken);
    protected abstract Task DisableTargetIndexesAsync(CancellationToken cancellationToken);
    protected abstract Task EnableTargetIndexesAsync(CancellationToken cancellationToken);

    #endregion

    #region Common Migration Orchestration

    private async Task MigrateTablesParallelAsync(List<TableInfo> tables, CancellationToken cancellationToken)
    {
        var semaphore = new SemaphoreSlim(_config.Migration.MaxConcurrency, _config.Migration.MaxConcurrency);
        var tasks = (from table in tables
            where !IsTableCompleted(table.Name)
            select Task.Run(async () =>
            {
                await semaphore.WaitAsync(cancellationToken);
                try
                {
                    await MigrateSingleTableAsync(table, cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to migrate table {Schema}.{TableName} in parallel execution",
                        table.Schema, table.Name);
                }
                finally
                {
                    semaphore.Release();
                }
            }, cancellationToken)).ToList();

        await Task.WhenAll(tasks);
    }

    private async Task MigrateTablesSequentialAsync(List<TableInfo> tables, CancellationToken cancellationToken)
    {
        foreach (var table in tables)
        {
            if (IsTableCompleted(table.Name)) continue;

            try
            {
                await MigrateSingleTableAsync(table, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to migrate table {Schema}.{TableName} in sequential execution",
                    table.Schema, table.Name);
            }
        }
    }

    #endregion

    #region State Management - Common to All Migrators

    protected void LoadMigrationState()
    {
        if (!File.Exists(_stateFilePath)) return;

        try
        {
            var json = File.ReadAllText(_stateFilePath);
            var state = JsonSerializer.Deserialize<MigrationState>(json);
            if (state != null)
            {
                _state = state;
                _logger.LogInformation("Loaded existing migration state: {Status}, {CompletedTables} tables completed",
                    _state.Status, _state.CompletedTables.Count);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load migration state, starting fresh");
        }
    }

    protected async Task SaveMigrationStateAsync()
    {
        try
        {
            string json;
            // Lock while serializing to prevent concurrent modifications during enumeration
            lock (_state)
            {
                json = JsonSerializer.Serialize(_state, new JsonSerializerOptions { WriteIndented = true });
            }
            await File.WriteAllTextAsync(_stateFilePath, json);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save migration state");
        }
    }

    protected void UpdateMigrationStatus(string status, DateTime? startedAt = null, DateTime? completedAt = null)
    {
        lock (_state)
        {
            _state.Status = status;
            if (startedAt.HasValue) _state.StartedAt = startedAt.Value;
            if (completedAt.HasValue)
            {
                _state.CompletedAt = completedAt;
                _state.ElapsedTime = completedAt.Value - _state.StartedAt;
            }
        }
    }

    protected void UpdateTotalTablesToProcess(int totalTables)
    {
        lock (_state)
        {
            _state.TotalTablesToProcess = totalTables;
        }
    }

    protected void AddToCompleted(TableInfo table, TimeSpan duration)
    {
        lock (_state)
        {
            _state.CompletedTables.Add(new TableStatus
            {
                TableName = table.Name,
                Schema = table.Schema,
                RowCount = table.RowCount,
                Duration = duration
            });

            _state.CurrentTables.Remove(table.Name);
        }
    }

    protected void AddToFailed(TableInfo table, string error, TimeSpan duration)
    {
        lock (_state)
        {
            _state.FailedTables.Add(new TableStatus
            {
                TableName = table.Name,
                Schema = table.Schema,
                ErrorMessage = error,
                Duration = duration
            });

            _state.CurrentTables.Remove(table.Name);
        }
    }

    protected void AddToSkipped(TableInfo table, string reason)
    {
        lock (_state)
        {
            _state.SkippedTables.Add(new TableStatus
            {
                TableName = table.Name,
                Schema = table.Schema,
                ErrorMessage = reason
            });
        }
    }

    protected bool IsTableCompleted(string tableName)
    {
        lock (_state)
        {
            return _state.CompletedTables.Any(t => t.TableName == tableName);
        }
    }

    protected void StartTableMigration(TableInfo table)
    {
        lock (_state)
        {
            if (!_state.CurrentTables.Contains(table.Name))
            {
                _state.CurrentTables.Add(table.Name);
            }

            _state.TableProgress[table.Name] = new TableProgress
            {
                TableName = table.Name,
                TotalRows = table.RowCount,
                ProcessedRows = 0,
                LastUpdated = DateTime.UtcNow
            };
        }
    }

    protected void UpdateTableProgress(string tableName, long processedRows)
    {
        lock (_state)
        {
            if (_state.TableProgress.TryGetValue(tableName, out var progress))
            {
                var delta = processedRows - progress.ProcessedRows;
                progress.ProcessedRows = processedRows;
                progress.LastUpdated = DateTime.UtcNow;
                _state.TotalRowsMigrated += delta;
            }
        }
    }

    protected void RemoveFromCurrentTables(string tableName)
    {
        lock (_state)
        {
            _state.CurrentTables.Remove(tableName);
            _state.TableProgress.Remove(tableName);
        }
    }

    protected void CompleteMigration()
    {
        lock (_state)
        {
            _state.Status = "Completed";
            _state.CompletedAt = DateTime.UtcNow;
            _state.ElapsedTime = _state.CompletedAt.Value - _state.StartedAt;
        }
    }

    protected void LogMigrationSummary()
    {
        _logger.LogInformation("=== Migration Summary ===");
        _logger.LogInformation("Status: {Status}", _state.Status);
        _logger.LogInformation("Duration: {Duration}", _state.ElapsedTime);
        _logger.LogInformation("Completed: {CompletedCount} tables", _state.CompletedTables.Count);
        _logger.LogInformation("Failed: {FailedCount} tables", _state.FailedTables.Count);
        _logger.LogInformation("Skipped: {SkippedCount} tables", _state.SkippedTables.Count);
        _logger.LogInformation("Total rows migrated: {TotalRows:N0}", _state.TotalRowsMigrated);

        if (_state.FailedTables.Count > 0)
        {
            _logger.LogWarning("Failed tables:");
            foreach (var failed in _state.FailedTables)
            {
                _logger.LogWarning("  - {Schema}.{TableName}: {Error}",
                    failed.Schema, failed.TableName, failed.ErrorMessage);
            }
        }
    }

    protected (int currentIndex, int totalTables) GetMigrationProgress()
    {
        lock (_state)
        {
            var currentIndex = _state.CompletedTables.Count + _state.FailedTables.Count + _state.SkippedTables.Count + 1;
            var totalTables = _state.TotalTablesToProcess;
            return (currentIndex, totalTables);
        }
    }

    protected void IncrementTotalRowsMigrated(long rowCount)
    {
        lock (_state)
        {
            _state.TotalRowsMigrated += rowCount;
        }
    }

    protected bool ShouldSkipTable(string tableName)
    {
        var whitelisted = _config.Migration.WhitelistedTables;
        var blacklisted = _config.Migration.BlacklistedTables;

        if (whitelisted.Count != 0)
        {
            return !IsPatternMatch(tableName, whitelisted);
        }

        return blacklisted.Count != 0 && IsPatternMatch(tableName, blacklisted);
    }

    protected static bool IsPatternMatch(string tableName, List<string> patterns)
    {
        return patterns.Any(pattern =>
            pattern == "*" ||
            string.Equals(tableName, pattern, StringComparison.OrdinalIgnoreCase) ||
            (pattern.Contains('*') && System.Text.RegularExpressions.Regex.IsMatch(tableName,
                "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace("\\*", ".*") + "$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase)));
    }

    #endregion
}
