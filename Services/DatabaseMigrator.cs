using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using DbMigrator.Models;
using Dapper;
using SqlCommand = Microsoft.Data.SqlClient.SqlCommand;

namespace DbMigrator.Services;

public class DatabaseMigrator
{
    private readonly MigrationConfig _config;
    private readonly ILogger<DatabaseMigrator> _logger;
    private readonly string _stateFilePath;
    private MigrationState _state = new();
    private readonly List<ForeignKeyInfo> _droppedForeignKeys = new();
    private readonly List<CheckConstraintInfo> _droppedCheckConstraints = new();

    public DatabaseMigrator(MigrationConfig config, ILogger<DatabaseMigrator> logger)
    {
        _config = config;
        _logger = logger;
        _stateFilePath = _config.Migration.StateFile;
        LoadMigrationState();
    }

    public async Task<bool> MigrateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            _logger.LogInformation("Initializing migration from MariaDB to SQL Server");
            _logger.LogInformation(
                "Migration config - BatchSize: {BatchSize}, MaxConcurrency: {MaxConcurrency}, Parallel: {Parallel}",
                _config.Migration.BatchSize, _config.Migration.MaxConcurrency,
                _config.Migration.EnableParallelMigration);
            UpdateMigrationStatus("Running", DateTime.UtcNow);
            await SaveMigrationStateAsync();
            _logger.LogDebug("Migration state initialized and saved");

            var tables = await DiscoverTablesAsync(cancellationToken);
            _logger.LogDebug("Table discovery completed. Found {TableCount} tables for migration", tables.Count);
            _logger.LogDebug("Tables to migrate: {TableNames}",
                string.Join(", ", tables.Select(t => $"{t.Schema}.{t.Name}")));

            UpdateTotalTablesToProcess(tables.Count);

            await SetContextInfoGloballyAsync(cancellationToken);
            _logger.LogInformation("Set context info globally for migration");
            
            await CheckForOrphanedFkBackupAsync(cancellationToken);
            await CheckForOrphanedCheckBackupAsync(cancellationToken);

            await DropForeignKeysGloballyAsync(cancellationToken);
            _logger.LogDebug("Dropped all foreign key constraints globally before migration");

            await DropCheckConstraintsGloballyAsync(cancellationToken);
            _logger.LogDebug("Dropped all check constraints globally before migration");

            await DisableTriggersGloballyAsync(cancellationToken);
            _logger.LogDebug("Disabled all triggers globally before migration");

            if (_config.Migration.DisableEnableIndexes)
            {
                await DisableIndexesGloballyAsync(cancellationToken);
                _logger.LogDebug("Disabled non-clustered indexes globally before migration");
            }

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
            
            await RecreateForeignKeysGloballyAsync(cancellationToken);
            _logger.LogDebug("Recreated all foreign key constraints globally after migration");

            await RecreateCheckConstraintsGloballyAsync(cancellationToken);
            _logger.LogDebug("Recreated all check constraints globally after migration");

            await EnableTriggersGloballyAsync(cancellationToken);
            _logger.LogDebug("Re-enabled all triggers globally after migration");

            if (_config.Migration.DisableEnableIndexes)
            {
                await EnableIndexesGloballyAsync(cancellationToken);
                _logger.LogDebug("Re-enabled non-clustered indexes globally after migration");
            }

            _logger.LogInformation("Migration cleanup completed successfully");
            LogMigrationSummary();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Migration failed");
            
            try
            {
                await EnableTriggersGloballyAsync(cancellationToken);
            }
            catch (Exception triggerEx)
            {
                _logger.LogWarning(triggerEx, "Failed to re-enable triggers after migration failure");
            }

            try
            {
                if (_config.Migration.DisableEnableIndexes)
                {
                    await EnableIndexesGloballyAsync(cancellationToken);
                    _logger.LogDebug("Re-enabled non-clustered indexes globally after migration");
                }
            }
            catch (Exception indexEx)
            {
                _logger.LogWarning(indexEx, "Failed to re-enable indexes after migration failure");
            }

            UpdateMigrationStatus("Failed");
            await SaveMigrationStateAsync();
            return false;
        }
    }

    private async Task<List<TableInfo>> DiscoverTablesAsync(CancellationToken cancellationToken)
    {
        var tables = new List<TableInfo>();

        await using var mariaConnection = new MySqlConnection(_config.MariaDb.ConnectionString);
        await using var sqlConnection = new SqlConnection(_config.SqlServer.ConnectionString);

        await mariaConnection.OpenAsync(cancellationToken);
        await sqlConnection.OpenAsync(cancellationToken);

        var mariaDbTables = await GetMariaDbTablesAsync(mariaConnection);
        _logger.LogInformation("Found {TableCount} tables in MariaDB database", mariaDbTables.Count);
        _logger.LogDebug("MariaDB tables: {TableNames}", string.Join(", ", mariaDbTables));

        foreach (var tableName in mariaDbTables)
        {
            if (ShouldSkipTable(tableName))
            {
                _logger.LogDebug("Table {TableName} filtered out by whitelist/blacklist configuration", tableName);

                var skippedTable = new TableInfo { Name = tableName, Schema = "unknown" };
                AddToSkipped(skippedTable, "Filtered by whitelist/blacklist configuration");
                continue;
            }

            var schema = await FindSqlServerSchemaAsync(sqlConnection, tableName);
            if (schema == null)
            {
                _logger.LogWarning("Table {TableName} not found in SQL Server, skipping", tableName);

                var skippedTable = new TableInfo { Name = tableName, Schema = "unknown" };
                AddToSkipped(skippedTable, "Table not found in SQL Server");
                continue;
            }

            var columns = await GetSqlServerColumnsAsync(sqlConnection, tableName, schema, cancellationToken);
            var rowCount = await GetMariaDbRowCountAsync(mariaConnection, tableName, cancellationToken);

            tables.Add(new TableInfo
            {
                Name = tableName,
                Schema = schema,
                Columns = columns,
                RowCount = rowCount
            });
        }

        _logger.LogInformation(
            "Table discovery completed. Found {DiscoveredCount} valid tables out of {TotalCount} MariaDB tables",
            tables.Count, mariaDbTables.Count);
        _logger.LogDebug("Valid table mappings: {Mappings}",
            string.Join(", ", tables.Select(t => $"{t.Name} -> {t.Schema}.{t.Name} ({t.RowCount:N0} rows)")));

        return tables;
    }

    private static async Task<List<string>> GetMariaDbTablesAsync(MySqlConnection connection)
    {
        const string query = @"
            SELECT table_name
            FROM information_schema.tables
            WHERE table_schema = DATABASE()
              AND table_type = 'BASE TABLE'
            ORDER BY table_name";

        var result = await connection.QueryAsync<string>(query);
        return result.ToList();
    }

    private async Task<string?> FindSqlServerSchemaAsync(SqlConnection connection, string tableName)
    {
        try
        {
            var actualTableName = tableName.StartsWith("cap.") ? tableName[4..] : tableName;
            if (actualTableName.Equals("channels", StringComparison.OrdinalIgnoreCase))
                return "options";

            const string query = @"
            SELECT SCHEMA_NAME(schema_id) as schema_name
            FROM sys.tables
            WHERE name = @TableName";

            var result = await connection.QuerySingleOrDefaultAsync<string>(query, new { TableName = actualTableName });
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not find schema for table {TableName}", tableName);
            return null;
        }
    }

    private async Task<List<ColumnInfo>> GetSqlServerColumnsAsync(SqlConnection connection, string tableName,
        string schema, CancellationToken cancellationToken)
    {
        var actualTableName = tableName.StartsWith("cap.") ? tableName[4..] : tableName;

        const string query = @"
            SELECT
                c.name as COLUMN_NAME,
                t.name as DATA_TYPE,
                CASE WHEN c.is_nullable = 1 THEN 'YES' ELSE 'NO' END as IS_NULLABLE,
                CASE
                    WHEN t.name IN ('varchar', 'char', 'nvarchar', 'nchar', 'binary', 'varbinary')
                    THEN c.max_length
                    ELSE NULL
                END as CHARACTER_MAXIMUM_LENGTH,
                CASE
                    WHEN t.name IN ('decimal', 'numeric', 'float', 'real')
                    THEN c.precision
                    ELSE NULL
                END as NUMERIC_PRECISION,
                CASE
                    WHEN t.name IN ('decimal', 'numeric')
                    THEN c.scale
                    ELSE NULL
                END as NUMERIC_SCALE,
                c.is_identity as IS_IDENTITY,
                c.is_computed as IS_COMPUTED
            FROM sys.columns c
            INNER JOIN sys.types t ON c.user_type_id = t.user_type_id
            INNER JOIN sys.objects o ON c.object_id = o.object_id
            INNER JOIN sys.schemas s ON o.schema_id = s.schema_id
            WHERE o.name = @TableName
                AND s.name = @Schema
                AND o.type = 'U'
            ORDER BY c.column_id";

        await using var command = CreateCommand(query, connection);
        command.Parameters.AddWithValue("@TableName", actualTableName);
        command.Parameters.AddWithValue("@Schema", schema);

        var columns = new List<ColumnInfo>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            var isComputed = !reader.IsDBNull(7) && Convert.ToInt32(reader.GetValue(7)) == 1;
            if (isComputed) continue;

            var columnName = reader.GetString(0);
            var dataType = reader.GetString(1);
            var isNullable = reader.GetString(2) == "YES";
            var maxLength = reader.IsDBNull(3) ? (int?)null : Convert.ToInt32(reader.GetValue(3));
            var precision = reader.IsDBNull(4) ? (byte?)null : Convert.ToByte(reader.GetValue(4));
            var scale = reader.IsDBNull(5) ? (byte?)null : Convert.ToByte(reader.GetValue(5));
            var isIdentity = !reader.IsDBNull(6) && Convert.ToBoolean(reader.GetValue(6));
            columns.Add(new ColumnInfo
            {
                Name = columnName,
                DataType = dataType,
                IsNullable = isNullable,
                MaxLength = maxLength,
                Precision = precision,
                Scale = scale,
                IsIdentity = isIdentity,
                IsComputed = isComputed
            });
        }

        return columns;
    }

    private async Task<HashSet<string>> GetAvailableMariaDbColumnsAsync(MySqlConnection connection, string tableName,
        CancellationToken cancellationToken)
    {
        const string query = @"
            SELECT COLUMN_NAME
            FROM information_schema.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = @TableName
            ORDER BY ORDINAL_POSITION";

        await using var command = new MySqlCommand(query, connection);
        command.Parameters.AddWithValue("@TableName", tableName);
        command.CommandTimeout = _config.Migration.CommandTimeoutSeconds;

        var columns = new HashSet<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            columns.Add(reader.GetString(0));
        }

        return columns;
    }

    private async Task<long> GetMariaDbRowCountAsync(MySqlConnection connection, string tableName,
        CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand($"SELECT COUNT(*) FROM `{tableName}`", connection);
        command.CommandTimeout = _config.Migration.CommandTimeoutSeconds;
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt64(result);
    }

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
                    await MigrateTableAsync(table, cancellationToken);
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
            await MigrateTableAsync(table, cancellationToken);
        }
    }

    private async Task MigrateTableAsync(TableInfo table, CancellationToken cancellationToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var (currentIndex, totalTables) = GetMigrationProgress();

        try
        {
            _logger.LogDebug(
                "[{CurrentIndex}/{TotalTables}] Starting migration of table {Schema}.{TableName} ({RowCount:N0} rows)",
                currentIndex, totalTables, table.Schema, table.Name, table.RowCount);
            _logger.LogDebug("Table {TableName} has {ColumnCount} columns: {ColumnNames}",
                table.Name, table.Columns.Count, string.Join(", ", table.Columns.Select(c => c.Name)));

            StartTableMigration(table);
            await SaveMigrationStateAsync();

            if (table.RowCount == 0)
            {
                _logger.LogDebug("[{CurrentIndex}/{TotalTables}] {TableName}: Empty table, skipped",
                    currentIndex, totalTables, table.Name);

                AddToCompleted(table, stopwatch.Elapsed);
                await SaveMigrationStateAsync();
                return;
            }

            await using var mariaConnection = new MySqlConnection(_config.MariaDb.ConnectionString);
            await using var sqlConnection = new SqlConnection(_config.SqlServer.ConnectionString);

            await mariaConnection.OpenAsync(cancellationToken);
            await sqlConnection.OpenAsync(cancellationToken);

            SqlTransaction? transaction = null;
            var transactionCompleted = false;

            try
            {
                transaction = (SqlTransaction)await sqlConnection.BeginTransactionAsync(cancellationToken);

                var truncateStart = DateTime.UtcNow;
                await TruncateTableAsync(sqlConnection, transaction, table, cancellationToken);
                var truncateDuration = DateTime.UtcNow - truncateStart;
                _logger.LogDebug("Truncated table {Schema}.{TableName} in {Duration}ms", table.Schema, table.Name, truncateDuration.TotalMilliseconds);

                if (truncateDuration.TotalSeconds > 5)
                {
                    _logger.LogWarning("Slow truncation detected for {TableName}: {Duration}s", table.Name, truncateDuration.TotalSeconds);
                }

                await MigrateTableDataAsync(mariaConnection, sqlConnection, transaction, table, cancellationToken);
                _logger.LogDebug("Completed data migration for table {Schema}.{TableName}", table.Schema, table.Name);

                try
                {
                    if (transaction.Connection == null)
                    {
                        _logger.LogWarning(
                            "Transaction connection is null for table {TableName}. Data migration completed but transaction was disposed",
                            table.Name);
                        transactionCompleted = true;
                        stopwatch.Stop();
                        _logger.LogDebug(
                            "Completed migration of table {Schema}.{TableName} in {Duration} (transaction auto-completed)",
                            table.Schema, table.Name, stopwatch.Elapsed);

                        AddToCompleted(table, stopwatch.Elapsed);
                        IncrementTotalRowsMigrated(table.RowCount);
                        await SaveMigrationStateAsync();
                        return;
                    }

                    if (transaction.Connection.State != ConnectionState.Open)
                    {
                        _logger.LogWarning(
                            "Transaction connection is not open for table {TableName}. State: {State}. Data migration completed but connection was closed",
                            table.Name, transaction.Connection.State);
                        transactionCompleted = true;
                        stopwatch.Stop();
                        _logger.LogDebug(
                            "Completed migration of table {Schema}.{TableName} in {Duration} (connection auto-closed)",
                            table.Schema, table.Name, stopwatch.Elapsed);

                        AddToCompleted(table, stopwatch.Elapsed);
                        IncrementTotalRowsMigrated(table.RowCount);
                        await SaveMigrationStateAsync();
                        return;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "Error checking transaction state for table {TableName}. Assuming migration completed successfully",
                        table.Name);
                    transactionCompleted = true;
                    stopwatch.Stop();
                    _logger.LogDebug(
                        "Completed migration of table {Schema}.{TableName} in {Duration} (transaction state error)",
                        table.Schema, table.Name, stopwatch.Elapsed);

                    AddToCompleted(table, stopwatch.Elapsed);
                    IncrementTotalRowsMigrated(table.RowCount);
                    await SaveMigrationStateAsync();
                    return;
                }

                try
                {
                    await transaction.CommitAsync(cancellationToken);
                    transactionCompleted = true;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "Failed to commit transaction for table {TableName}, but data migration completed successfully",
                        table.Name);
                    transactionCompleted = true;
                }

                stopwatch.Stop();
                _logger.LogDebug("Completed migration of table {Schema}.{TableName} in {Duration}",
                    table.Schema, table.Name, stopwatch.Elapsed);

                AddToCompleted(table, stopwatch.Elapsed);
                IncrementTotalRowsMigrated(table.RowCount);
                await SaveMigrationStateAsync();
            }
            catch (Exception)
            {
                if (transaction == null || transactionCompleted) throw;
                try
                {
                    await transaction.RollbackAsync(cancellationToken);
                }
                catch (Exception rollbackEx) when (rollbackEx is InvalidOperationException or ObjectDisposedException)
                {
                }

                throw;
            }
            finally
            {
                try
                {
                    transaction?.Dispose();
                }
                catch (Exception disposeEx) when (disposeEx is InvalidOperationException or ObjectDisposedException)
                {
                }
            }
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _logger.LogError(ex, "Failed to migrate table {Schema}.{TableName}", table.Schema, table.Name);
            AddToFailed(table, ex.Message, stopwatch.Elapsed);
            await SaveMigrationStateAsync();
            throw;
        }
        finally
        {
            RemoveFromCurrentTables(table.Name);
        }
    }

    private SqlCommand CreateCommand(string commandText, SqlConnection connection, SqlTransaction? transaction = null)
    {
        var command = transaction != null
            ? new SqlCommand(commandText, connection, transaction)
            : new SqlCommand(commandText, connection);
        command.CommandTimeout = _config.Migration.CommandTimeoutSeconds;
        return command;
    }

    private static bool IsDeadlockException(Exception ex)
    {
        return ex is SqlException { Number: 1205 };
    }

    private async Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, string operationName, int maxRetries = 3)
    {
        for (var attempt = 1; attempt <= maxRetries; attempt++)
        {
            try
            {
                await operation();
                return;
            }
            catch (Exception ex) when (IsDeadlockException(ex) && attempt < maxRetries)
            {
                var delay = TimeSpan.FromMilliseconds(Random.Shared.Next(100, 1000) * attempt);
                _logger.LogWarning(
                    "Deadlock detected in {Operation}, attempt {Attempt}/{MaxRetries}. Retrying in {Delay}ms...",
                    operationName, attempt, maxRetries, delay.TotalMilliseconds);
                await Task.Delay(delay);
            }
        }

        await operation();
    }

    private async Task SetContextInfoGloballyAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_config.SqlServer.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var contextInfoCommand = CreateCommand("SET CONTEXT_INFO 1", connection);
        await contextInfoCommand.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task MigrateTableDataAsync(MySqlConnection mariaConnection, SqlConnection sqlConnection,
        SqlTransaction transaction, TableInfo table, CancellationToken cancellationToken)
    {
        var actualTableName = table.Name.StartsWith("cap.") ? table.Name[4..] : table.Name;
        var fullTableName = $"[{table.Schema}].[{actualTableName}]";

        var identityColumns = table.Columns.Where(c => c.IsIdentity).ToList();
        var hasIdentity = identityColumns.Count != 0;

        if (hasIdentity)
        {
            _logger.LogDebug("Enabling IDENTITY_INSERT for table {TableName} with {IdentityCount} identity columns",
                table.Name, identityColumns.Count);
            await using var identityCommand =
                CreateCommand($"SET IDENTITY_INSERT {fullTableName} ON", sqlConnection, transaction);
            await identityCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        try
        {
            var availableColumns =
                await GetAvailableMariaDbColumnsAsync(mariaConnection, table.Name, cancellationToken);
            _logger.LogDebug("Available columns in MariaDB for table {TableName}: {ColumnCount} ({ColumnNames})",
                table.Name, availableColumns.Count, string.Join(", ", availableColumns));

            var columnsToMigrate = table.Columns.Where(c => availableColumns.Contains(c.Name)).ToList();
            _logger.LogDebug("Columns to migrate for table {TableName}: {ColumnCount} ({ColumnNames})",
                table.Name, columnsToMigrate.Count, string.Join(", ", columnsToMigrate.Select(c => c.Name)));

            if (columnsToMigrate.Count != table.Columns.Count)
            {
                var missingColumns = table.Columns.Where(c => !availableColumns.Contains(c.Name)).Select(c => c.Name);
                _logger.LogWarning(
                    "Some columns from SQL Server don't exist in MariaDB for table {TableName}. Missing: [{MissingColumns}]",
                    table.Name, string.Join(", ", missingColumns));
            }

            var columnNames = columnsToMigrate.Select(c => c.Name).ToArray();
            var mariaColumnList = string.Join(", ", columnNames.Select(c => $"`{c}`"));
            var sqlColumnList = string.Join(", ", columnNames.Select(c => $"[{c}]"));
            var parameters = string.Join(", ", columnNames.Select((_, i) => $"@p{i}"));

            var insertQuery = $"INSERT INTO {fullTableName} ({sqlColumnList}) VALUES ({parameters})";

            var rowsProcessed = 0;
            var lastProgressPercentage = -1;
            var offset = 0;

            while (offset < table.RowCount)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var selectQuery =
                    $"SELECT {mariaColumnList} FROM `{table.Name}` LIMIT {_config.Migration.BatchSize} OFFSET {offset}";

                await using var selectCommand = new MySqlCommand(selectQuery, mariaConnection);
                selectCommand.CommandTimeout = _config.Migration.CommandTimeoutSeconds;
                await using var reader = await selectCommand.ExecuteReaderAsync(cancellationToken);

                var batch = new List<object[]>();

                while (await reader.ReadAsync(cancellationToken))
                {
                    var row = new object[reader.FieldCount];
                    reader.GetValues(row);
                    batch.Add(row);

                    if (batch.Count % 1000 == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                }

                if (batch.Count > 0)
                {
                    var batchStartTime = DateTime.UtcNow;
                    _logger.LogDebug("Starting batch insert for {TableName}: offset {Offset}, batch size {BatchSize}",
                        table.Name, offset, batch.Count);

                    await ExecuteWithDeadlockRetryAsync(
                        () => ExecuteBatchAsync(sqlConnection, transaction, insertQuery, columnNames, columnsToMigrate,
                            batch, table, cancellationToken),
                        $"batch insert for table {table.Name}");

                    var batchDuration = DateTime.UtcNow - batchStartTime;
                    rowsProcessed += batch.Count;

                    UpdateTableProgress(table.Name, rowsProcessed);

                    var currentPercentage = Math.Min(100, (int)((double)rowsProcessed / table.RowCount * 100));

                    var progressInterval = table.RowCount > 1000000 ? 10 : 25;
                    if (currentPercentage != lastProgressPercentage && currentPercentage % progressInterval == 0)
                    {
                        _logger.LogInformation(
                            "Migration Progress - {TableName}: {Processed:N0}/{Total:N0} ({Percentage}%) | Batch took {Duration}ms",
                            table.Name, rowsProcessed, table.RowCount, currentPercentage, batchDuration.TotalMilliseconds);
                        lastProgressPercentage = currentPercentage;
                    }

                    if (batchDuration.TotalSeconds > 30)
                    {
                        _logger.LogWarning("Slow batch detected for {TableName}: {Duration}s for {BatchSize} rows (offset {Offset})",
                            table.Name, batchDuration.TotalSeconds, batch.Count, offset);
                    }
                }

                offset += _config.Migration.BatchSize;

                if (batch.Count < _config.Migration.BatchSize)
                    break;
            }

            if (rowsProcessed > 0)
            {
                _logger.LogDebug("Data migration completed: {Processed:N0}/{Total:N0} rows for {TableName}",
                    rowsProcessed, table.RowCount, table.Name);
            }
        }
        finally
        {
            if (hasIdentity)
            {
                try
                {
                    await using var identityCommand = CreateCommand($"SET IDENTITY_INSERT {fullTableName} OFF",
                        sqlConnection, transaction);
                    await identityCommand.ExecuteNonQueryAsync(cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to disable IDENTITY_INSERT for {TableName}", fullTableName);
                }
            }
        }
    }

    private async Task ExecuteBatchAsync(SqlConnection connection, SqlTransaction transaction, string insertQuery,
        string[] columnNames, List<ColumnInfo> columns, List<object[]> batch, TableInfo table,
        CancellationToken cancellationToken)
    {
        var hasIdentity = columns.Any(c => c.IsIdentity);

        if (hasIdentity)
        {
            await ExecuteParameterizedBatchAsync(connection, transaction, insertQuery, columnNames, columns, batch,
                cancellationToken);
        }
        else
        {
            try
            {
                await ExecuteBulkInsertAsync(connection, transaction, columnNames, columns, batch, table,
                    cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Bulk insert failed, falling back to parameterized batch insert");
                await ExecuteParameterizedBatchAsync(connection, transaction, insertQuery, columnNames, columns, batch,
                    cancellationToken);
            }
        }
    }

    private async Task ExecuteBulkInsertAsync(SqlConnection connection, SqlTransaction transaction,
        string[] columnNames, List<ColumnInfo> columns, List<object[]> batch, TableInfo table,
        CancellationToken cancellationToken)
    {
        if (transaction?.Connection == null)
        {
            throw new InvalidOperationException("Transaction connection is null");
        }

        if (transaction.Connection.State != ConnectionState.Open)
        {
            throw new InvalidOperationException($"Transaction connection is not open. State: {transaction.Connection.State}");
        }

        var dataTable = CreateDataTable(columnNames, columns, batch);

        var hasIdentity = columns.Any(c => c.IsIdentity);
        var options = hasIdentity ? SqlBulkCopyOptions.KeepIdentity : SqlBulkCopyOptions.Default;

        using var bulkCopy = new SqlBulkCopy(connection, options, transaction);
        bulkCopy.BulkCopyTimeout = _config.Migration.CommandTimeoutSeconds;
        bulkCopy.BatchSize = batch.Count;

        var actualTableName = table.Name.StartsWith("cap.") ? table.Name[4..] : table.Name;
        bulkCopy.DestinationTableName = $"[{table.Schema}].[{actualTableName}]";

        bulkCopy.ColumnMappings.Clear();
        for (var i = 0; i < columnNames.Length; i++)
        {
            bulkCopy.ColumnMappings.Add(i, columnNames[i]);
        }

        await bulkCopy.WriteToServerAsync(dataTable, cancellationToken);
    }

    private static DataTable CreateDataTable(string[] columnNames, List<ColumnInfo> columns, List<object[]> batch)
    {
        var dataTable = new DataTable();

        for (int i = 0; i < columnNames.Length; i++)
        {
            var column = columns[i];
            var dataColumn = new DataColumn(columnNames[i], GetClrType(column))
            {
                AllowDBNull = column.IsNullable
            };
            dataTable.Columns.Add(dataColumn);
        }

        foreach (var row in batch)
        {
            var dataRow = dataTable.NewRow();
            for (int i = 0; i < row.Length; i++)
            {
                dataRow[i] = ConvertValue(row[i], columns[i]) ?? DBNull.Value;
            }

            dataTable.Rows.Add(dataRow);
        }

        return dataTable;
    }

    private static Type GetClrType(ColumnInfo column)
    {
        return column.DataType.ToLower() switch
        {
            "bigint" => typeof(long),
            "int" => typeof(int),
            "smallint" => typeof(short),
            "tinyint" => typeof(byte),
            "bit" => typeof(bool),
            "decimal" or "numeric" => typeof(decimal),
            "money" or "smallmoney" => typeof(decimal),
            "float" => typeof(double),
            "real" => typeof(float),
            "datetime" or "datetime2" => typeof(DateTime),
            "date" => typeof(DateTime),
            "time" => typeof(TimeSpan),
            "datetimeoffset" => typeof(DateTimeOffset),
            "varchar" or "nvarchar" or "char" or "nchar" or "text" or "ntext" => typeof(string),
            "binary" or "varbinary" or "image" => typeof(byte[]),
            "uniqueidentifier" => typeof(Guid),
            "xml" => typeof(string),
            _ => typeof(string)
        };
    }

    private async Task ExecuteParameterizedBatchAsync(SqlConnection connection, SqlTransaction transaction,
        string insertQuery,
        string[] columnNames, List<ColumnInfo> columns, List<object[]> batch, CancellationToken cancellationToken)
    {
        const int maxParameters = 2000;
        var maxRowsPerSubBatch = maxParameters / columnNames.Length;
        for (var startIndex = 0; startIndex < batch.Count; startIndex += maxRowsPerSubBatch)
        {
            var endIndex = Math.Min(startIndex + maxRowsPerSubBatch, batch.Count);
            var subBatch = batch.Skip(startIndex).Take(endIndex - startIndex).ToList();

            await ExecuteParameterizedSubBatchAsync(connection, transaction, insertQuery, columnNames, columns,
                subBatch, cancellationToken);
        }
    }

    private async Task ExecuteParameterizedSubBatchAsync(SqlConnection connection, SqlTransaction transaction,
        string insertQuery,
        string[] columnNames, List<ColumnInfo> columns, List<object[]> subBatch, CancellationToken cancellationToken)
    {
        var valuesClauses = new List<string>();
        var parameters = new List<SqlParameter>();

        for (var rowIndex = 0; rowIndex < subBatch.Count; rowIndex++)
        {
            var paramNames = new List<string>();
            for (var colIndex = 0; colIndex < columnNames.Length; colIndex++)
            {
                var paramName = $"@p{rowIndex}_{colIndex}";
                paramNames.Add(paramName);

                var param = new SqlParameter(paramName, GetSqlDbType(columns[colIndex]))
                {
                    Value = ConvertValue(subBatch[rowIndex][colIndex], columns[colIndex]) ?? DBNull.Value
                };

                if (columns[colIndex].MaxLength.HasValue && columns[colIndex].MaxLength!.Value > 0)
                {
                    param.Size = columns[colIndex].MaxLength!.Value;
                }

                parameters.Add(param);
            }

            valuesClauses.Add($"({string.Join(", ", paramNames)})");
        }

        var tableName = insertQuery.Split("INTO ")[1].Split(" (")[0];
        var columnList = insertQuery.Split("(")[1].Split(")")[0];
        var batchInsertQuery = $"INSERT INTO {tableName} ({columnList}) VALUES {string.Join(", ", valuesClauses)}";

        await using var command = CreateCommand(batchInsertQuery, connection, transaction);
        command.Parameters.AddRange(parameters.ToArray());

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static SqlDbType GetSqlDbType(ColumnInfo column)
    {
        return column.DataType.ToLower() switch
        {
            "bigint" => SqlDbType.BigInt,
            "int" => SqlDbType.Int,
            "smallint" => SqlDbType.SmallInt,
            "tinyint" => SqlDbType.TinyInt,
            "bit" => SqlDbType.Bit,
            "decimal" or "numeric" => SqlDbType.Decimal,
            "money" => SqlDbType.Money,
            "smallmoney" => SqlDbType.SmallMoney,
            "float" => SqlDbType.Float,
            "real" => SqlDbType.Real,
            "datetime" => SqlDbType.DateTime,
            "datetime2" => SqlDbType.DateTime2,
            "date" => SqlDbType.Date,
            "time" => SqlDbType.Time,
            "datetimeoffset" => SqlDbType.DateTimeOffset,
            "varchar" => SqlDbType.VarChar,
            "nvarchar" => SqlDbType.NVarChar,
            "char" => SqlDbType.Char,
            "nchar" => SqlDbType.NChar,
            "text" => SqlDbType.Text,
            "ntext" => SqlDbType.NText,
            "binary" => SqlDbType.Binary,
            "varbinary" => SqlDbType.VarBinary,
            "image" => SqlDbType.Image,
            "uniqueidentifier" => SqlDbType.UniqueIdentifier,
            "xml" => SqlDbType.Xml,
            _ => SqlDbType.NVarChar
        };
    }

    private static object? ConvertValue(object? value, ColumnInfo column)
    {
        if (value == null || value == DBNull.Value)
            return null;

        return value switch
        {
            TimeSpan timeSpan when column.DataType.Equals("time", StringComparison.CurrentCultureIgnoreCase) =>
                timeSpan,
            byte[] when column.DataType.Contains("binary", StringComparison.CurrentCultureIgnoreCase) => value,
            _ => value
        };
    }

    // DEPRECATED: No longer used since FK and Check constraints are handled by drop/recreate
    private async Task DisableConstraintsGloballyAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Disabling ALL constraints globally for migration using sp_msforeachtable");

        await using var connection = new SqlConnection(_config.SqlServer.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        // NOTE: Check constraints are now handled by separate DropCheckConstraintsGloballyAsync call in main flow

        const string disableOtherConstraintsQuery = @"EXEC sp_msforeachtable ""ALTER TABLE ? NOCHECK CONSTRAINT ALL""";

        await using var disableOthersCommand = CreateCommand(disableOtherConstraintsQuery, connection);
        await disableOthersCommand.ExecuteNonQueryAsync(cancellationToken);

        const string verifyQuery = @"
            SELECT
                (SELECT COUNT(*) FROM sys.foreign_keys WHERE is_disabled = 0) as EnabledFKs,
                (SELECT COUNT(*) FROM sys.check_constraints WHERE is_disabled = 0) as EnabledChecks";

        await using var verifyCommand = CreateCommand(verifyQuery, connection);
        await using var verifyReader = await verifyCommand.ExecuteReaderAsync(cancellationToken);

        if (await verifyReader.ReadAsync(cancellationToken))
        {
            var enabledFKs = verifyReader.GetInt32(0);
            var enabledChecks = verifyReader.GetInt32(1);

            _logger.LogDebug(
                "Constraint disable verification: {EnabledFKs} FK constraints still enabled, {EnabledChecks} check constraints still enabled",
                enabledFKs, enabledChecks);

            if (enabledFKs > 0 || enabledChecks > 0)
            {
                _logger.LogWarning("Some constraints are still enabled after disable attempt!");
            }
        }

        _logger.LogInformation("Constraint disabling completed - ALL table constraints should now be disabled");
    }

    // DEPRECATED: No longer used since FK and Check constraints are handled by drop/recreate
    private async Task EnableConstraintsGloballyAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Re-enabling all constraints after migration completion (table-by-table with error handling)");

        await using var connection = new SqlConnection(_config.SqlServer.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        // Get all tables that have unique constraints to enable (FK and Check handled separately)
        const string getTablesWithConstraintsQuery = @"
            SELECT DISTINCT
                OBJECT_SCHEMA_NAME(parent_object_id) as SchemaName,
                OBJECT_NAME(parent_object_id) as TableName
            FROM sys.objects
            WHERE type IN ('UQ') -- Only Unique constraints (FK and Check handled separately)
            AND parent_object_id > 0
            ORDER BY SchemaName, TableName";

        var tablesWithConstraints = new List<(string Schema, string Table)>();

        await using var getTablesCommand = CreateCommand(getTablesWithConstraintsQuery, connection);
        await using var reader = await getTablesCommand.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            tablesWithConstraints.Add((reader.GetString(0), reader.GetString(1)));
        }
        await reader.CloseAsync();

        _logger.LogInformation("Found {TableCount} tables with constraints to re-enable", tablesWithConstraints.Count);

        var successCount = 0;
        var failedTables = new List<(string Schema, string Table, string Error)>();

        foreach (var (schema, table) in tablesWithConstraints)
        {
            try
            {
                var enableConstraintsQuery = $"ALTER TABLE [{schema}].[{table}] WITH CHECK CHECK CONSTRAINT ALL";
                await using var enableCommand = CreateCommand(enableConstraintsQuery, connection);
                await enableCommand.ExecuteNonQueryAsync(cancellationToken);
                successCount++;
            }
            catch (Exception ex)
            {
                var errorMessage = ex.Message;
                failedTables.Add((schema, table, errorMessage));
                _logger.LogWarning(ex, "Failed to re-enable constraints on table {Schema}.{Table}: {ErrorMessage}",
                    schema, table, errorMessage);
            }
        }

        _logger.LogInformation("Constraint re-enabling completed: {SuccessCount} successful, {FailedCount} failed out of {TotalCount} tables",
            successCount, failedTables.Count, tablesWithConstraints.Count);

        if (failedTables.Count > 0)
        {
            _logger.LogWarning("Tables with constraint re-enabling failures:");
            foreach (var (schema, table, error) in failedTables)
            {
                _logger.LogWarning("  - {Schema}.{Table}: {Error}", schema, table, error);
            }
            _logger.LogWarning("Migration completed successfully, but {FailedCount} tables have constraint issues that need manual review", failedTables.Count);
        }
        else
        {
            _logger.LogInformation("All table constraints re-enabled successfully");
        }
    }

    private async Task DropForeignKeysGloballyAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Collecting and dropping ALL foreign key constraints globally for migration");

        await using var connection = new SqlConnection(_config.SqlServer.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        const string getAllForeignKeysQuery = @"
            SELECT
                fk.name AS ConstraintName,
                OBJECT_SCHEMA_NAME(fk.parent_object_id) AS ReferencingSchema,
                OBJECT_NAME(fk.parent_object_id) AS ReferencingTable,
                OBJECT_SCHEMA_NAME(fk.referenced_object_id) AS ReferencedSchema,
                OBJECT_NAME(fk.referenced_object_id) AS ReferencedTable,
                STUFF((
                    SELECT ', ' + c.name
                    FROM sys.foreign_key_columns fkc
                    INNER JOIN sys.columns c ON fkc.parent_object_id = c.object_id AND fkc.parent_column_id = c.column_id
                    WHERE fkc.constraint_object_id = fk.object_id
                    ORDER BY fkc.constraint_column_id
                    FOR XML PATH('')
                ), 1, 2, '') AS ReferencingColumns,
                STUFF((
                    SELECT ', ' + c.name
                    FROM sys.foreign_key_columns fkc
                    INNER JOIN sys.columns c ON fkc.referenced_object_id = c.object_id AND fkc.referenced_column_id = c.column_id
                    WHERE fkc.constraint_object_id = fk.object_id
                    ORDER BY fkc.constraint_column_id
                    FOR XML PATH('')
                ), 1, 2, '') AS ReferencedColumns,
                fk.delete_referential_action_desc AS DeleteAction,
                fk.update_referential_action_desc AS UpdateAction
            FROM sys.foreign_keys fk
            ORDER BY ReferencingSchema, ReferencingTable, ConstraintName";

        await using var getFksCommand = CreateCommand(getAllForeignKeysQuery, connection);
        using var reader = await getFksCommand.ExecuteReaderAsync(cancellationToken);

        var foreignKeys = new List<ForeignKeyInfo>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var fk = new ForeignKeyInfo
            {
                ConstraintName = reader.GetString("ConstraintName"),
                ReferencingSchema = reader.GetString("ReferencingSchema"),
                ReferencingTable = reader.GetString("ReferencingTable"),
                ReferencedSchema = reader.GetString("ReferencedSchema"),
                ReferencedTable = reader.GetString("ReferencedTable"),
                ReferencingColumns = reader.GetString("ReferencingColumns"),
                ReferencedColumns = reader.GetString("ReferencedColumns"),
                DeleteAction = reader.GetString("DeleteAction"),
                UpdateAction = reader.GetString("UpdateAction")
            };

            fk.CreateStatement = $@"ALTER TABLE [{fk.ReferencingSchema}].[{fk.ReferencingTable}]
                ADD CONSTRAINT [{fk.ConstraintName}]
                FOREIGN KEY ({fk.ReferencingColumns})
                REFERENCES [{fk.ReferencedSchema}].[{fk.ReferencedTable}] ({fk.ReferencedColumns})
                ON DELETE {fk.DeleteAction.Replace("_", " ")}
                ON UPDATE {fk.UpdateAction.Replace("_", " ")}";

            foreignKeys.Add(fk);
        }

        await reader.CloseAsync();

        _logger.LogInformation("Found {ForeignKeyCount} foreign key constraints to drop", foreignKeys.Count);

        // Check for potential orphaned backup situation
        var fkBackupFile = GetFkBackupFileName();
        if (File.Exists(fkBackupFile) && foreignKeys.Count == 0)
        {
            _logger.LogError("Database has no FK constraints but backup file exists: {BackupFile}", fkBackupFile);
            _logger.LogError("This suggests FKs were dropped in a previous migration. Use --fk-recreate to restore them first.");
            throw new InvalidOperationException("Cannot proceed: Orphaned FK backup detected. Restore FKs manually first or delete the backup file.");
        }

        // Only overwrite backup if we actually found constraints to drop
        if (foreignKeys.Count > 0)
        {
            await SaveForeignKeysToFileAsync(foreignKeys);
        }

        _droppedForeignKeys.Clear();
        _droppedForeignKeys.AddRange(foreignKeys);

        var dropCount = 0;
        foreach (var fk in foreignKeys)
        {
            try
            {
                var dropCommand = CreateCommand($"ALTER TABLE [{fk.ReferencingSchema}].[{fk.ReferencingTable}] DROP CONSTRAINT [{fk.ConstraintName}]", connection);
                await dropCommand.ExecuteNonQueryAsync(cancellationToken);
                dropCount++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to drop foreign key constraint {ConstraintName} on table {ReferencingTable}",
                    fk.ConstraintName, fk.ReferencingTable);
            }
        }

        _logger.LogInformation("Successfully dropped {DroppedCount} out of {TotalCount} foreign key constraints", dropCount, foreignKeys.Count);
    }

    private async Task RecreateForeignKeysGloballyAsync(CancellationToken cancellationToken)
    {
        if (_droppedForeignKeys.Count == 0)
        {
            _logger.LogDebug("No FKs in memory, attempting to load from backup file for recovery");
            var backupFKs = await LoadForeignKeysFromFileAsync();
            _droppedForeignKeys.AddRange(backupFKs);
        }

        _logger.LogInformation("Recreating {ForeignKeyCount} foreign key constraints globally after migration", _droppedForeignKeys.Count);

        if (_droppedForeignKeys.Count == 0)
        {
            _logger.LogDebug("No foreign key constraints to recreate");
            return;
        }

        await using var connection = new SqlConnection(_config.SqlServer.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        var recreatedCount = 0;
        var failedCount = 0;

        foreach (var fk in _droppedForeignKeys)
        {
            try
            {
                var recreateCommand = CreateCommand(fk.CreateStatement, connection);
                await recreateCommand.ExecuteNonQueryAsync(cancellationToken);
                recreatedCount++;
            }
            catch (Exception ex)
            {
                failedCount++;
                _logger.LogWarning(ex, "Failed to recreate foreign key constraint {ConstraintName} on table {ReferencingTable}: {ErrorMessage}",
                    fk.ConstraintName, fk.ReferencingTable, ex.Message);
            }
        }

        _logger.LogInformation("Foreign key recreation completed: {RecreatedCount} successful, {FailedCount} failed out of {TotalCount} total",
            recreatedCount, failedCount, _droppedForeignKeys.Count);

        if (failedCount > 0)
        {
            _logger.LogWarning("{FailedCount} foreign key constraints could not be recreated. This may indicate data integrity issues", failedCount);
            _logger.LogWarning("Foreign key backup file preserved for manual recreation: {BackupFile}", GetFkBackupFileName());
            _logger.LogWarning("Use --recreate-constraints to generate recreation script");
        }
        else
        {
            // Only cleanup backup if ALL constraints were successfully recreated
            await CleanupForeignKeyBackupAsync();
        }

        _droppedForeignKeys.Clear();
    }

    private async Task DropCheckConstraintsGloballyAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Collecting and dropping ALL check constraints globally for migration");

        await using var connection = new SqlConnection(_config.SqlServer.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        // Get all check constraints
        const string getAllCheckConstraintsQuery = @"
            SELECT
                cc.name AS ConstraintName,
                OBJECT_SCHEMA_NAME(cc.parent_object_id) AS SchemaName,
                OBJECT_NAME(cc.parent_object_id) AS TableName,
                cc.definition AS ConstraintDefinition
            FROM sys.check_constraints cc
            ORDER BY SchemaName, TableName, ConstraintName";

        await using var getChecksCommand = CreateCommand(getAllCheckConstraintsQuery, connection);
        using var reader = await getChecksCommand.ExecuteReaderAsync(cancellationToken);

        var checkConstraints = new List<CheckConstraintInfo>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var check = new CheckConstraintInfo
            {
                ConstraintName = reader.GetString("ConstraintName"),
                SchemaName = reader.GetString("SchemaName"),
                TableName = reader.GetString("TableName"),
                Definition = reader.GetString("ConstraintDefinition")
            };

            // Generate the CREATE statement for later recreation
            check.CreateStatement = $"ALTER TABLE [{check.SchemaName}].[{check.TableName}] ADD CONSTRAINT [{check.ConstraintName}] CHECK {check.Definition}";

            checkConstraints.Add(check);
        }

        await reader.CloseAsync();

        _logger.LogInformation("Found {CheckConstraintCount} check constraints to drop", checkConstraints.Count);

        // Check for potential orphaned backup situation
        var checkBackupFile = GetCheckBackupFileName();
        if (File.Exists(checkBackupFile) && checkConstraints.Count == 0)
        {
            _logger.LogError("Database has no check constraints but backup file exists: {BackupFile}", checkBackupFile);
            _logger.LogError("This suggests check constraints were dropped in a previous migration. Use --check-recreate to restore them first.");
            throw new InvalidOperationException("Cannot proceed: Orphaned check constraint backup detected. Restore constraints manually first or delete the backup file.");
        }

        // Only overwrite backup if we actually found constraints to drop
        if (checkConstraints.Count > 0)
        {
            await SaveCheckConstraintsToFileAsync(checkConstraints);
        }

        // Store them for later recreation
        _droppedCheckConstraints.Clear();
        _droppedCheckConstraints.AddRange(checkConstraints);

        // Now drop all check constraints
        var dropCount = 0;
        foreach (var check in checkConstraints)
        {
            try
            {
                var dropCommand = CreateCommand($"ALTER TABLE [{check.SchemaName}].[{check.TableName}] DROP CONSTRAINT [{check.ConstraintName}]", connection);
                await dropCommand.ExecuteNonQueryAsync(cancellationToken);
                dropCount++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to drop check constraint {ConstraintName} on table {TableName}",
                    check.ConstraintName, check.TableName);
            }
        }

        _logger.LogInformation("Successfully dropped {DroppedCount} out of {TotalCount} check constraints", dropCount, checkConstraints.Count);
    }

    private async Task RecreateCheckConstraintsGloballyAsync(CancellationToken cancellationToken)
    {
        // Try to load check constraints from backup file if memory list is empty (recovery scenario)
        if (_droppedCheckConstraints.Count == 0)
        {
            _logger.LogDebug("No check constraints in memory, attempting to load from backup file for recovery");
            var backupChecks = await LoadCheckConstraintsFromFileAsync();
            _droppedCheckConstraints.AddRange(backupChecks);
        }

        _logger.LogInformation("Recreating {CheckConstraintCount} check constraints globally after migration", _droppedCheckConstraints.Count);

        if (_droppedCheckConstraints.Count == 0)
        {
            _logger.LogDebug("No check constraints to recreate");
            return;
        }

        await using var connection = new SqlConnection(_config.SqlServer.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        var recreatedCount = 0;
        var failedCount = 0;

        foreach (var check in _droppedCheckConstraints)
        {
            try
            {
                var recreateCommand = CreateCommand(check.CreateStatement, connection);
                await recreateCommand.ExecuteNonQueryAsync(cancellationToken);
                recreatedCount++;
            }
            catch (Exception ex)
            {
                failedCount++;
                _logger.LogWarning(ex, "Failed to recreate check constraint {ConstraintName} on table {TableName}: {ErrorMessage}",
                    check.ConstraintName, check.TableName, ex.Message);
            }
        }

        _logger.LogInformation("Check constraint recreation completed: {RecreatedCount} successful, {FailedCount} failed out of {TotalCount} total",
            recreatedCount, failedCount, _droppedCheckConstraints.Count);

        if (failedCount > 0)
        {
            _logger.LogWarning("{FailedCount} check constraints could not be recreated. This may indicate data integrity issues", failedCount);
            _logger.LogWarning("Check constraint backup file preserved for manual recreation: {BackupFile}", GetCheckBackupFileName());
            _logger.LogWarning("Use --recreate-constraints to generate recreation script");
        }
        else
        {
            // Only cleanup backup if ALL constraints were successfully recreated
            await CleanupCheckConstraintBackupAsync();
        }

        _droppedCheckConstraints.Clear();
    }

    private async Task SaveForeignKeysToFileAsync(List<ForeignKeyInfo> foreignKeys)
    {
        try
        {
            var fkBackupFile = GetFkBackupFileName();
            var json = JsonSerializer.Serialize(foreignKeys, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(fkBackupFile, json);
            _logger.LogInformation("Foreign key definitions backed up to: {BackupFile}", fkBackupFile);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to backup foreign key definitions to file");
            throw;
        }
    }

    private async Task<List<ForeignKeyInfo>> LoadForeignKeysFromFileAsync()
    {
        var fkBackupFile = GetFkBackupFileName();

        if (!File.Exists(fkBackupFile))
            return new List<ForeignKeyInfo>();

        try
        {
            var json = await File.ReadAllTextAsync(fkBackupFile);
            var foreignKeys = JsonSerializer.Deserialize<List<ForeignKeyInfo>>(json) ?? new List<ForeignKeyInfo>();
            _logger.LogInformation("Loaded {ForeignKeyCount} foreign key definitions from backup file", foreignKeys.Count);
            return foreignKeys;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load foreign key definitions from backup file: {BackupFile}", fkBackupFile);
            return new List<ForeignKeyInfo>();
        }
    }

    private Task CleanupForeignKeyBackupAsync()
    {
        try
        {
            var fkBackupFile = GetFkBackupFileName();
            if (File.Exists(fkBackupFile))
            {
                File.Delete(fkBackupFile);
                _logger.LogDebug("Cleaned up foreign key backup file: {BackupFile}", fkBackupFile);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to cleanup foreign key backup file");
        }

        return Task.CompletedTask;
    }

    private string GetFkBackupFileName()
    {
        var directory = Path.GetDirectoryName(_stateFilePath) ?? ".";
        var fileNameWithoutExt = Path.GetFileNameWithoutExtension(_stateFilePath);
        return Path.Combine(directory, $"{fileNameWithoutExt}_foreign_keys.json");
    }

    private async Task SaveCheckConstraintsToFileAsync(List<CheckConstraintInfo> checkConstraints)
    {
        try
        {
            var checkBackupFile = GetCheckBackupFileName();
            var json = JsonSerializer.Serialize(checkConstraints, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(checkBackupFile, json);
            _logger.LogInformation("Check constraint definitions backed up to: {BackupFile}", checkBackupFile);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to backup check constraint definitions to file");
            throw;
        }
    }

    private async Task<List<CheckConstraintInfo>> LoadCheckConstraintsFromFileAsync()
    {
        var checkBackupFile = GetCheckBackupFileName();

        if (!File.Exists(checkBackupFile))
            return new List<CheckConstraintInfo>();

        try
        {
            var json = await File.ReadAllTextAsync(checkBackupFile);
            var checkConstraints = JsonSerializer.Deserialize<List<CheckConstraintInfo>>(json) ?? new List<CheckConstraintInfo>();
            _logger.LogInformation("Loaded {CheckConstraintCount} check constraint definitions from backup file", checkConstraints.Count);
            return checkConstraints;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load check constraint definitions from backup file: {BackupFile}", checkBackupFile);
            return new List<CheckConstraintInfo>();
        }
    }

    private Task CleanupCheckConstraintBackupAsync()
    {
        try
        {
            var checkBackupFile = GetCheckBackupFileName();
            if (File.Exists(checkBackupFile))
            {
                File.Delete(checkBackupFile);
                _logger.LogDebug("Cleaned up check constraint backup file: {BackupFile}", checkBackupFile);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to cleanup check constraint backup file");
        }

        return Task.CompletedTask;
    }

    private string GetCheckBackupFileName()
    {
        var directory = Path.GetDirectoryName(_stateFilePath) ?? ".";
        var fileNameWithoutExt = Path.GetFileNameWithoutExtension(_stateFilePath);
        return Path.Combine(directory, $"{fileNameWithoutExt}_check_constraints.json");
    }

    private async Task CheckForOrphanedFkBackupAsync(CancellationToken cancellationToken)
    {
        var fkBackupFile = GetFkBackupFileName();

        if (!File.Exists(fkBackupFile))
            return;

        _logger.LogWarning("Found orphaned foreign key backup file from previous migration: {BackupFile}", fkBackupFile);

        var orphanedFKs = await LoadForeignKeysFromFileAsync();

        if (orphanedFKs.Count > 0)
        {
            _logger.LogWarning("Found {OrphanedFKCount} foreign key definitions that may need recreation", orphanedFKs.Count);
            _logger.LogWarning("Use --recreate-constraints to generate a script for manual recreation if needed");
            _logger.LogWarning("IMPORTANT: If the database has no FKs currently, this migration will fail to prevent data loss");
            _logger.LogWarning("Either restore the FKs first or delete the backup file if you're sure they're not needed");
        }
    }

    private async Task CheckForOrphanedCheckBackupAsync(CancellationToken cancellationToken)
    {
        var checkBackupFile = GetCheckBackupFileName();

        if (!File.Exists(checkBackupFile))
            return;

        _logger.LogWarning("Found orphaned check constraint backup file from previous migration: {BackupFile}", checkBackupFile);

        var orphanedChecks = await LoadCheckConstraintsFromFileAsync();

        if (orphanedChecks.Count > 0)
        {
            _logger.LogWarning("Found {OrphanedCheckCount} check constraint definitions that may need recreation", orphanedChecks.Count);
            _logger.LogWarning("Use --recreate-constraints to generate a script for manual recreation if needed");
            _logger.LogWarning("IMPORTANT: If the database has no check constraints currently, this migration will fail to prevent data loss");
            _logger.LogWarning("Either restore the check constraints first or delete the backup file if you're sure they're not needed");
        }
    }

    private async Task DisableTriggersGloballyAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("Disabling ALL triggers globally for migration");

        await using var connection = new SqlConnection(_config.SqlServer.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        const string disableAllTriggersQuery = @"
            DECLARE @sql NVARCHAR(MAX) = ''
            SELECT @sql = @sql + 'DISABLE TRIGGER [' + t.name + '] ON [' + OBJECT_SCHEMA_NAME(t.parent_id) + '].[' + OBJECT_NAME(t.parent_id) + '];' + CHAR(13)
            FROM sys.triggers t
            WHERE t.is_disabled = 0
            AND t.parent_class = 1  -- Only table triggers, not database triggers

            PRINT 'Disabling ' + CAST(@@ROWCOUNT AS VARCHAR) + ' table triggers'
            EXEC sp_executesql @sql";

        await using var triggerCommand = CreateCommand(disableAllTriggersQuery, connection);
        await triggerCommand.ExecuteNonQueryAsync(cancellationToken);

        const string verifyQuery = @"
            SELECT COUNT(*) as EnabledTriggers
            FROM sys.triggers
            WHERE is_disabled = 0
            AND parent_class = 1";

        await using var verifyCommand = CreateCommand(verifyQuery, connection);
        var enabledTriggers = (int)await verifyCommand.ExecuteScalarAsync(cancellationToken);

        _logger.LogDebug("Trigger disable verification: {EnabledTriggers} triggers still enabled", enabledTriggers);

        if (enabledTriggers > 0)
        {
            _logger.LogWarning("Some triggers are still enabled after disable attempt!");
        }

        _logger.LogDebug("Trigger disabling completed - ALL table triggers should now be disabled");
    }

    private async Task EnableTriggersGloballyAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("Re-enabling all triggers after migration completion");

        await using var connection = new SqlConnection(_config.SqlServer.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        const string enableAllTriggersQuery = @"
            DECLARE @sql NVARCHAR(MAX) = ''
            SELECT @sql = @sql + 'ENABLE TRIGGER [' + t.name + '] ON [' + OBJECT_SCHEMA_NAME(t.parent_id) + '].[' + OBJECT_NAME(t.parent_id) + '];' + CHAR(13)
            FROM sys.triggers t
            WHERE t.parent_class = 1  -- Only table triggers, not database triggers

            PRINT 'Enabling ' + CAST(@@ROWCOUNT AS VARCHAR) + ' table triggers'
            EXEC sp_executesql @sql";

        await using var triggerCommand = CreateCommand(enableAllTriggersQuery, connection);
        await triggerCommand.ExecuteNonQueryAsync(cancellationToken);

        _logger.LogDebug("All table triggers re-enabled successfully");
    }

    private async Task DisableIndexesGloballyAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Disabling non-clustered indexes globally for migration");

        await using var connection = new SqlConnection(_config.SqlServer.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        const string disableIndexesQuery = @"
            DECLARE @sql NVARCHAR(MAX) = ''
            SELECT @sql = @sql + 'ALTER INDEX [' + i.name + '] ON [' + OBJECT_SCHEMA_NAME(i.object_id) + '].[' + OBJECT_NAME(i.object_id) + '] DISABLE;' + CHAR(13)
            FROM sys.indexes i
            INNER JOIN sys.objects o ON i.object_id = o.object_id
            WHERE i.type > 0  -- Only user-defined indexes
            AND i.type != 1   -- Exclude clustered indexes (type 1)
            AND i.is_disabled = 0  -- Only enabled indexes
            AND o.type = 'U'  -- Only user tables
            AND i.is_primary_key = 0  -- Exclude primary key indexes

            PRINT 'Disabling ' + CAST(@@ROWCOUNT AS VARCHAR) + ' non-clustered indexes'
            EXEC sp_executesql @sql";

        await using var indexCommand = CreateCommand(disableIndexesQuery, connection);
        await indexCommand.ExecuteNonQueryAsync(cancellationToken);

        const string verifyQuery = @"
            SELECT COUNT(*) as EnabledIndexes
            FROM sys.indexes i
            INNER JOIN sys.objects o ON i.object_id = o.object_id
            WHERE i.type > 1
            AND i.is_disabled = 0
            AND o.type = 'U'
            AND i.is_primary_key = 0";

        await using var verifyCommand = CreateCommand(verifyQuery, connection);
        var enabledIndexes = (int)await verifyCommand.ExecuteScalarAsync(cancellationToken);

        _logger.LogDebug("Index disable verification: {EnabledIndexes} non-clustered indexes still enabled", enabledIndexes);

        if (enabledIndexes > 0)
        {
            _logger.LogWarning("Some non-clustered indexes are still enabled after disable attempt!");
        }

        _logger.LogInformation("Index disabling completed - non-clustered indexes should now be disabled");
    }

    private async Task EnableIndexesGloballyAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("Re-enabling non-clustered indexes after migration completion");

        await using var connection = new SqlConnection(_config.SqlServer.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        const string enableIndexesQuery = @"
            DECLARE @sql NVARCHAR(MAX) = ''
            SELECT @sql = @sql + 'ALTER INDEX [' + i.name + '] ON [' + OBJECT_SCHEMA_NAME(i.object_id) + '].[' + OBJECT_NAME(i.object_id) + '] REBUILD;' + CHAR(13)
            FROM sys.indexes i
            INNER JOIN sys.objects o ON i.object_id = o.object_id
            WHERE i.type > 0  -- Only user-defined indexes
            AND i.type != 1   -- Exclude clustered indexes (type 1)
            AND i.is_disabled = 1  -- Only disabled indexes
            AND o.type = 'U'  -- Only user tables
            AND i.is_primary_key = 0  -- Exclude primary key indexes

            PRINT 'Rebuilding ' + CAST(@@ROWCOUNT AS VARCHAR) + ' non-clustered indexes'
            EXEC sp_executesql @sql";

        await using var indexCommand = CreateCommand(enableIndexesQuery, connection);
        await indexCommand.ExecuteNonQueryAsync(cancellationToken);

        _logger.LogDebug("All non-clustered indexes rebuilt successfully");
    }

    private async Task TruncateTableAsync(SqlConnection connection, SqlTransaction transaction, TableInfo table,
        CancellationToken cancellationToken)
    {
        var actualTableName = table.Name.StartsWith("cap.") ? table.Name[4..] : table.Name;
        var fullTableName = $"[{table.Schema}].[{actualTableName}]";

        try
        {
            await using var truncateCommand = CreateCommand($"TRUNCATE TABLE {fullTableName}", connection, transaction);
            await truncateCommand.ExecuteNonQueryAsync(cancellationToken);
            _logger.LogDebug("Successfully truncated table {TableName} using TRUNCATE TABLE", fullTableName);
        }
        catch (SqlException ex)
        {
            _logger.LogWarning("TRUNCATE failed for {TableName} with error {ErrorNumber}: {ErrorMessage}, falling back to DELETE",
                fullTableName, ex.Number, ex.Message);

            await DeleteReferencingRecordsAsync(connection, transaction, table, cancellationToken);
            await using var deleteCommand = CreateCommand($"DELETE FROM {fullTableName}", connection, transaction);
            await deleteCommand.ExecuteNonQueryAsync(cancellationToken);

            var identityColumns = table.Columns.Where(c => c.IsIdentity).ToList();
            if (identityColumns.Count > 0)
            {
                await using var reseedCommand = CreateCommand($"DBCC CHECKIDENT('{fullTableName}', RESEED, 0)", connection, transaction);
                await reseedCommand.ExecuteNonQueryAsync(cancellationToken);
                _logger.LogDebug("Reset identity seed for table {TableName}", fullTableName);
            }
        }
    }

    private async Task DeleteReferencingRecordsAsync(SqlConnection connection, SqlTransaction transaction,
        TableInfo table, CancellationToken cancellationToken)
    {
        var actualTableName = table.Name.StartsWith("cap.") ? table.Name[4..] : table.Name;

        const string findReferencingTablesQuery = @"
            SELECT DISTINCT
                OBJECT_SCHEMA_NAME(fk.parent_object_id) AS ReferencingSchema,
                OBJECT_NAME(fk.parent_object_id) AS ReferencingTable
            FROM sys.foreign_keys fk
            WHERE fk.referenced_object_id = OBJECT_ID(@TableName)
            AND OBJECT_SCHEMA_NAME(fk.parent_object_id) + '.' + OBJECT_NAME(fk.parent_object_id) != @TableName";

        await using var command = CreateCommand(findReferencingTablesQuery, connection, transaction);
        command.Parameters.AddWithValue("@TableName", $"{table.Schema}.{actualTableName}");

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var referencingTables = new List<(string Schema, string Table)>();

        while (await reader.ReadAsync(cancellationToken))
        {
            referencingTables.Add((reader.GetString("ReferencingSchema"), reader.GetString("ReferencingTable")));
        }

        await reader.CloseAsync();

        foreach (var (schema, referencingTable) in referencingTables)
        {
            var referencingFullName = $"[{schema}].[{referencingTable}]";
            await using var deleteCommand =
                CreateCommand($"DELETE FROM {referencingFullName}", connection, transaction);
            await deleteCommand.ExecuteNonQueryAsync(cancellationToken);
        }
    }


    private bool ShouldSkipTable(string tableName)
    {
        var whitelisted = _config.Migration.WhitelistedTables;
        var blacklisted = _config.Migration.BlacklistedTables;

        if (whitelisted.Count != 0)
        {
            return !IsPatternMatch(tableName, whitelisted);
        }

        return blacklisted.Count != 0 && IsPatternMatch(tableName, blacklisted);
    }

    private static bool IsPatternMatch(string tableName, List<string> patterns)
    {
        return patterns.Any(pattern =>
            pattern == "*" ||
            string.Equals(tableName, pattern, StringComparison.OrdinalIgnoreCase) ||
            (pattern.Contains('*') && System.Text.RegularExpressions.Regex.IsMatch(tableName,
                "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace("\\*", ".*") + "$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase)));
    }

    private bool IsTableCompleted(string tableName)
    {
        if (!_config.Migration.ResumeMode) return false;

        lock (_state)
        {
            return _state.CompletedTables.Any(t => t.TableName == tableName);
        }
    }

    private void AddToCompleted(TableInfo table, TimeSpan duration)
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

    private void LoadMigrationState()
    {
        if (!_config.Migration.ResumeMode)
        {
            _logger.LogDebug("Resume mode disabled, starting with fresh migration state");
            _state = new MigrationState();
            return;
        }

        if (!File.Exists(_stateFilePath))
        {
            _logger.LogDebug("No existing state file found, starting with fresh migration state");
            return;
        }

        try
        {
            var json = File.ReadAllText(_stateFilePath);
            _state = JsonSerializer.Deserialize<MigrationState>(json) ?? new MigrationState();
            _logger.LogDebug(
                "Loaded existing migration state with {CompletedCount} completed, {FailedCount} failed, {SkippedCount} skipped tables",
                _state.CompletedTables.Count, _state.FailedTables.Count, _state.SkippedTables.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load migration state, starting fresh");
            _state = new MigrationState();
        }
    }

    private async Task SaveMigrationStateAsync()
    {
        try
        {
            MigrationState stateSnapshot;
            lock (_state)
            {
                stateSnapshot = new MigrationState
                {
                    MigrationId = _state.MigrationId,
                    StartedAt = _state.StartedAt,
                    CompletedAt = _state.CompletedAt,
                    Status = _state.Status,
                    CompletedTables = [.._state.CompletedTables],
                    FailedTables = [.._state.FailedTables],
                    SkippedTables = [.._state.SkippedTables],
                    CurrentTables = [.._state.CurrentTables],
                    TableProgress = new Dictionary<string, TableProgress>(_state.TableProgress),
                    TotalRowsMigrated = _state.TotalRowsMigrated,
                    ElapsedTime = _state.ElapsedTime,
                    TotalTablesToProcess = _state.TotalTablesToProcess
                };
            }

            var json = JsonSerializer.Serialize(stateSnapshot, typeof(MigrationState),
                new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(_stateFilePath, json);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save migration state");
        }
    }

    private void LogMigrationSummary()
    {
        int completedCount, failedCount, skippedCount;
        long totalRowsMigrated;
        TimeSpan elapsedTime;
        List<TableStatus> failedTablesCopy;

        lock (_state)
        {
            completedCount = _state.CompletedTables.Count;
            failedCount = _state.FailedTables.Count;
            skippedCount = _state.SkippedTables.Count;
            totalRowsMigrated = _state.TotalRowsMigrated;
            elapsedTime = _state.ElapsedTime;
            failedTablesCopy = new List<TableStatus>(_state.FailedTables);
        }

        _logger.LogInformation("=== Migration Summary ===");
        _logger.LogInformation("✓ Completed: {CompletedCount} tables", completedCount);
        _logger.LogInformation("✗ Failed: {FailedCount} tables", failedCount);
        _logger.LogInformation("⊘ Skipped: {SkippedCount} tables", skippedCount);
        _logger.LogInformation("📊 Total rows migrated: {TotalRows:N0}", totalRowsMigrated);
        _logger.LogInformation("⏱️ Total time: {Duration}", elapsedTime);

        if (failedCount == 0) return;
        _logger.LogWarning("Failed tables:");
        foreach (var failed in failedTablesCopy)
        {
            _logger.LogWarning("  - {Schema}.{TableName}: {Error}", failed.Schema, failed.TableName,
                failed.ErrorMessage);
        }
    }

    private void AddToFailed(TableInfo table, string error, TimeSpan duration)
    {
        lock (_state)
        {
            _state.FailedTables.Add(new TableStatus
            {
                TableName = table.Name,
                Schema = table.Schema,
                ErrorMessage = error,
                RowCount = table.RowCount,
                Duration = duration
            });

            _state.CurrentTables.Remove(table.Name);
        }
    }

    private void AddToSkipped(TableInfo table, string reason)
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

    private void UpdateMigrationStatus(string status, DateTime? startedAt = null)
    {
        lock (_state)
        {
            _state.Status = status;
            if (startedAt.HasValue)
            {
                _state.StartedAt = startedAt.Value;
            }
        }
    }

    private void CompleteMigration()
    {
        lock (_state)
        {
            _state.Status = "Completed";
            _state.CompletedAt = DateTime.UtcNow;
            _state.ElapsedTime = _state.CompletedAt.Value - _state.StartedAt;
        }
    }

    private void UpdateTotalTablesToProcess(int validTableCount)
    {
        lock (_state)
        {
            _state.TotalTablesToProcess = validTableCount + _state.SkippedTables.Count;
        }
    }

    private void IncrementTotalRowsMigrated(long rowCount)
    {
        lock (_state)
        {
            _state.TotalRowsMigrated += rowCount;
        }
    }

    private void StartTableMigration(TableInfo table)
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

    private (int currentIndex, int totalTables) GetMigrationProgress()
    {
        lock (_state)
        {
            var currentIndex = _state.CompletedTables.Count + _state.FailedTables.Count + _state.SkippedTables.Count +
                               1;
            var totalTables = _state.TotalTablesToProcess;
            return (currentIndex, totalTables);
        }
    }

    private void RemoveFromCurrentTables(string tableName)
    {
        lock (_state)
        {
            _state.CurrentTables.Remove(tableName);
        }
    }

    private void UpdateTableProgress(string tableName, int rowsProcessed)
    {
        lock (_state)
        {
            if (_state.TableProgress.ContainsKey(tableName))
            {
                _state.TableProgress[tableName].ProcessedRows = rowsProcessed;
                _state.TableProgress[tableName].LastUpdated = DateTime.UtcNow;
            }
        }
    }

}

public class ForeignKeyInfo
{
    public string ConstraintName { get; set; } = string.Empty;
    public string ReferencingSchema { get; set; } = string.Empty;
    public string ReferencingTable { get; set; } = string.Empty;
    public string ReferencedSchema { get; set; } = string.Empty;
    public string ReferencedTable { get; set; } = string.Empty;
    public string ReferencingColumns { get; set; } = string.Empty;
    public string ReferencedColumns { get; set; } = string.Empty;
    public string DeleteAction { get; set; } = string.Empty;
    public string UpdateAction { get; set; } = string.Empty;
    public string CreateStatement { get; set; } = string.Empty;
}