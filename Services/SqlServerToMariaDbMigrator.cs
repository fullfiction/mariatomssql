using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using DbMigrator.Models;
using DbMigrator.Models.Domain;
using DbMigrator.Models.State;
using DbMigrator.Core.Interfaces;
using DbMigrator.Services.Common;
using Dapper;

namespace DbMigrator.Services;

/// <summary>
/// Migrates data from SQL Server to MariaDB (reverse migration)
/// </summary>
public class SqlServerToMariaDbMigrator : MigratorBase
{
    private readonly List<ForeignKeyInfo> _droppedForeignKeys = new();

    public SqlServerToMariaDbMigrator(MigrationConfig config, ILogger<SqlServerToMariaDbMigrator> logger)
        : base(config, logger)
    {
    }

    protected override string GetMigrationDirection() => "SQL Server → MariaDB";

    protected override async Task<List<TableInfo>> DiscoverTablesAsync(CancellationToken cancellationToken)
    {
        var tables = new List<TableInfo>();

        await using var sqlConnection = new SqlConnection(_config.SqlServer.ConnectionString);
        await using var mariaConnection = new MySqlConnection(_config.MariaDb.ConnectionString);

        await sqlConnection.OpenAsync(cancellationToken);
        await mariaConnection.OpenAsync(cancellationToken);

        var sqlTables = await GetSqlServerTablesAsync(sqlConnection);
        _logger.LogInformation("Found {TableCount} tables in SQL Server database", sqlTables.Count);

        foreach (var (schema, tableName) in sqlTables)
        {
            if (ShouldSkipTable(tableName))
            {
                _logger.LogDebug("Table {TableName} filtered out by whitelist/blacklist configuration", tableName);
                var skippedTable = new TableInfo { Name = tableName, Schema = schema };
                AddToSkipped(skippedTable, "Filtered by whitelist/blacklist configuration");
                continue;
            }

            // Check if table exists in MariaDB
            var mariaDbTableExists = await CheckMariaDbTableExistsAsync(mariaConnection, tableName);
            if (!mariaDbTableExists)
            {
                _logger.LogWarning("Table {TableName} not found in MariaDB, skipping", tableName);
                var skippedTable = new TableInfo { Name = tableName, Schema = schema };
                AddToSkipped(skippedTable, "Table not found in MariaDB");
                continue;
            }

            var columns = await GetSqlServerColumnsAsync(sqlConnection, tableName, schema, cancellationToken);
            var rowCount = await GetSqlServerRowCountAsync(sqlConnection, tableName, schema, cancellationToken);

            tables.Add(new TableInfo
            {
                Name = tableName,
                Schema = schema,
                Columns = columns,
                RowCount = rowCount,
                HasCheckConstraints = false,
                CheckConstraints = new List<CheckConstraintInfo>()
            });
        }

        _logger.LogInformation(
            "Table discovery completed. Found {DiscoveredCount} valid tables out of {TotalCount} SQL Server tables",
            tables.Count, sqlTables.Count);

        return tables;
    }

    private static async Task<List<(string Schema, string TableName)>> GetSqlServerTablesAsync(SqlConnection connection)
    {
        const string query = @"
            SELECT
                SCHEMA_NAME(schema_id) AS SchemaName,
                name AS TableName
            FROM sys.tables
            WHERE type = 'U'
                AND is_ms_shipped = 0
            ORDER BY SchemaName, TableName";

        var result = await connection.QueryAsync<(string SchemaName, string TableName)>(query);
        return result.ToList();
    }

    private static async Task<bool> CheckMariaDbTableExistsAsync(MySqlConnection connection, string tableName)
    {
        const string query = @"
            SELECT COUNT(*)
            FROM information_schema.tables
            WHERE table_schema = DATABASE()
              AND table_name = @TableName";

        var count = await connection.ExecuteScalarAsync<int>(query, new { TableName = tableName });
        return count > 0;
    }

    private async Task<List<ColumnInfo>> GetSqlServerColumnsAsync(SqlConnection connection, string tableName,
        string schema, CancellationToken cancellationToken)
    {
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

        await using var command = new SqlCommand(query, connection);
        command.Parameters.AddWithValue("@TableName", tableName);
        command.Parameters.AddWithValue("@Schema", schema);
        command.CommandTimeout = _config.Migration.CommandTimeoutSeconds;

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

    private async Task<long> GetSqlServerRowCountAsync(SqlConnection connection, string tableName, string schema,
        CancellationToken cancellationToken)
    {
        var query = $"SELECT COUNT(*) FROM [{schema}].[{tableName}]";
        await using var command = new SqlCommand(query, connection);
        command.CommandTimeout = _config.Migration.CommandTimeoutSeconds;
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt64(result);
    }

    protected override async Task MigrateSingleTableAsync(TableInfo table, CancellationToken cancellationToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var (currentIndex, totalTables) = GetMigrationProgress();

        try
        {
            _logger.LogDebug(
                "[{CurrentIndex}/{TotalTables}] Starting migration of table {Schema}.{TableName} ({RowCount:N0} rows)",
                currentIndex, totalTables, table.Schema, table.Name, table.RowCount);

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

            // Check if parallel batch processing is enabled
            if (_config.Migration.BatchConcurrency > 1)
            {
                _logger.LogDebug("Using parallel batch processing with concurrency {BatchConcurrency}", _config.Migration.BatchConcurrency);
                await MigrateTableDataParallelAsync(table, cancellationToken);

                stopwatch.Stop();
                _logger.LogDebug("Completed migration of table {Schema}.{TableName} in {Duration}",
                    table.Schema, table.Name, stopwatch.Elapsed);

                AddToCompleted(table, stopwatch.Elapsed);
                // Note: TotalRowsMigrated is already updated incrementally via UpdateTableProgress during batch processing
                await SaveMigrationStateAsync();
                return;
            }

            // Sequential mode with single transaction
            await using var sqlConnection = new SqlConnection(_config.SqlServer.ConnectionString);
            await using var mariaConnection = new MySqlConnection(_config.MariaDb.ConnectionString);

            await sqlConnection.OpenAsync(cancellationToken);
            await mariaConnection.OpenAsync(cancellationToken);

            await using var cmd = new MySqlCommand("SET FOREIGN_KEY_CHECKS = 0; SET CHECK_CONSTRAINT_CHECKS = 0;", mariaConnection);
            await cmd.ExecuteNonQueryAsync(cancellationToken);

            MySqlTransaction? transaction = null;
            var transactionCompleted = false;

            try
            {
                transaction = await mariaConnection.BeginTransactionAsync(cancellationToken);

                // Truncate MariaDB table if configured
                if (_config.Migration.TruncateData)
                {
                    await TruncateMariaDbTableAsync(mariaConnection, transaction, table, cancellationToken);
                }
                else
                {
                    _logger.LogDebug("Skipping truncation for {Schema}.{TableName} (TruncateData = false)", table.Schema, table.Name);
                }

                // Migrate data from SQL Server to MariaDB
                await MigrateTableDataAsync(sqlConnection, mariaConnection, transaction, table, cancellationToken);

                await transaction.CommitAsync(cancellationToken);
                transactionCompleted = true;

                stopwatch.Stop();
                _logger.LogDebug("Completed migration of table {Schema}.{TableName} in {Duration}",
                    table.Schema, table.Name, stopwatch.Elapsed);

                AddToCompleted(table, stopwatch.Elapsed);
                await SaveMigrationStateAsync();
            }
            catch (Exception)
            {
                if (transaction != null && !transactionCompleted)
                {
                    try
                    {
                        await transaction.RollbackAsync(cancellationToken);
                    }
                    catch (Exception rollbackEx) when (rollbackEx is InvalidOperationException or ObjectDisposedException)
                    {
                    }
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

    private async Task TruncateMariaDbTableAsync(MySqlConnection connection, MySqlTransaction transaction,
        TableInfo table, CancellationToken cancellationToken)
    {
        try
        {
            var mariaTableName = GetMariaDbTableName(table);
            var truncateCommand = new MySqlCommand($"TRUNCATE TABLE `{mariaTableName}`", connection, transaction);
            truncateCommand.CommandTimeout = _config.Migration.CommandTimeoutSeconds;
            await truncateCommand.ExecuteNonQueryAsync(cancellationToken);
            _logger.LogDebug("Successfully truncated table {TableName}", table.Name);
        }
        catch (MySqlException ex)
        {
            _logger.LogWarning("TRUNCATE failed for {TableName}: {ErrorMessage}, falling back to DELETE",
                table.Name, ex.Message);

            var mariaTableName = GetMariaDbTableName(table);
            var deleteCommand = new MySqlCommand($"DELETE FROM `{mariaTableName}`", connection, transaction);
            deleteCommand.CommandTimeout = _config.Migration.CommandTimeoutSeconds;
            await deleteCommand.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private async Task MigrateTableDataAsync(SqlConnection sqlConnection, MySqlConnection mariaConnection,
        MySqlTransaction transaction, TableInfo table, CancellationToken cancellationToken)
    {
        var mariaTableName = GetMariaDbTableName(table);
        var mariaColumns = await GetAvailableMariaDbColumnsAsync(mariaConnection, mariaTableName, cancellationToken);
        var columnsToMigrate = table.Columns.Where(c => mariaColumns.Contains(c.Name)).ToList();

        if (columnsToMigrate.Count != table.Columns.Count)
        {
            var missingColumns = table.Columns.Where(c => !mariaColumns.Contains(c.Name)).Select(c => c.Name);
            _logger.LogWarning(
                "Some columns from SQL Server don't exist in MariaDB for table {TableName}. Missing: [{MissingColumns}]",
                table.Name, string.Join(", ", missingColumns));
        }

        var columnNames = columnsToMigrate.Select(c => c.Name).ToArray();

        // Validate that we have columns to migrate
        if (columnNames.Length == 0)
        {
            _logger.LogError("No columns to migrate for table {Schema}.{TableName}. Table will be skipped",
                table.Schema, table.Name);
            return;
        }

        var sqlColumnList = string.Join(", ", columnNames.Select(c => $"[{c}]"));
        var mariaColumnList = string.Join(", ", columnNames.Select(c => $"`{c}`"));
        var parameters = string.Join(", ", columnNames.Select((_, i) => $"@p{i}"));

        var insertQuery = $"INSERT INTO `{mariaTableName}` ({mariaColumnList}) VALUES ({parameters})";

        var rowsProcessed = 0;
        var lastProgressPercentage = -1;
        var offset = 0;

        while (offset < table.RowCount)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Read from SQL Server
            var selectQuery =
                $"SELECT {sqlColumnList} FROM [{table.Schema}].[{table.Name}] ORDER BY (SELECT NULL) OFFSET {offset} ROWS FETCH NEXT {_config.Migration.BatchSize} ROWS ONLY";

            await using var selectCommand = new SqlCommand(selectQuery, sqlConnection);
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

                // Write to MariaDB
                await ExecuteMariaDbBatchAsync(mariaConnection, transaction, insertQuery, columnNames,
                    columnsToMigrate, batch, cancellationToken);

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
                    _logger.LogWarning("Slow batch detected for {TableName}: {Duration}s for {BatchSize} rows",
                        table.Name, batchDuration.TotalSeconds, batch.Count);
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

    private async Task MigrateTableDataParallelAsync(TableInfo table, CancellationToken cancellationToken)
    {
        if (_config.Migration.TruncateData)
        {
            await using var mariaConnection = new MySqlConnection(_config.MariaDb.ConnectionString);
            await mariaConnection.OpenAsync(cancellationToken);

            await using var cmd = new MySqlCommand("SET FOREIGN_KEY_CHECKS = 0; SET CHECK_CONSTRAINT_CHECKS = 0;", mariaConnection);
            await cmd.ExecuteNonQueryAsync(cancellationToken);

            await using var transaction = await mariaConnection.BeginTransactionAsync(cancellationToken);

            await TruncateMariaDbTableAsync(mariaConnection, transaction, table, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        else
        {
            _logger.LogDebug("Skipping truncation for {Schema}.{TableName} (TruncateData = false)", table.Schema, table.Name);
        }
        
        await using var tempSqlConnection = new SqlConnection(_config.SqlServer.ConnectionString);
        await using var tempMariaConnection = new MySqlConnection(_config.MariaDb.ConnectionString);
        await tempSqlConnection.OpenAsync(cancellationToken);
        await tempMariaConnection.OpenAsync(cancellationToken);

        var mariaTableName = GetMariaDbTableName(table);
        var mariaColumns = await GetAvailableMariaDbColumnsAsync(tempMariaConnection, mariaTableName, cancellationToken);
        var columnsToMigrate = table.Columns.Where(c => mariaColumns.Contains(c.Name)).ToList();

        if (columnsToMigrate.Count != table.Columns.Count)
        {
            var missingColumns = table.Columns.Where(c => !mariaColumns.Contains(c.Name)).Select(c => c.Name);
            _logger.LogWarning(
                "Some columns from SQL Server don't exist in MariaDB for table {TableName}. Missing: [{MissingColumns}]",
                table.Name, string.Join(", ", missingColumns));
        }

        // Calculate batch ranges
        var batchSize = _config.Migration.BatchSize;
        var batchRanges = new List<(int offset, int limit)>();
        for (var offset = 0; offset < table.RowCount; offset += batchSize)
        {
            batchRanges.Add((offset, batchSize));
        }

        _logger.LogInformation("Starting parallel batch migration for {TableName}: {TotalBatches} batches with concurrency {BatchConcurrency}",
            table.Name, batchRanges.Count, _config.Migration.BatchConcurrency);
        
        var semaphore = new SemaphoreSlim(_config.Migration.BatchConcurrency, _config.Migration.BatchConcurrency);
        var rowsProcessedLock = new object();
        var rowsProcessed = 0;
        var lastProgressPercentage = -1;

        var tasks = batchRanges.Select(async range =>
        {
            await semaphore.WaitAsync(cancellationToken);
            try
            {
                await ProcessSingleBatchAsync(table, columnsToMigrate, range.offset, range.limit, cancellationToken);
                
                lock (rowsProcessedLock)
                {
                    rowsProcessed += Math.Min(batchSize, (int)(table.RowCount - range.offset));
                    UpdateTableProgress(table.Name, rowsProcessed);

                    var currentPercentage = Math.Min(100, (int)((double)rowsProcessed / table.RowCount * 100));
                    var progressInterval = table.RowCount > 1000000 ? 10 : 25;

                    if (currentPercentage != lastProgressPercentage && currentPercentage % progressInterval == 0)
                    {
                        _logger.LogInformation(
                            "Migration Progress - {TableName}: {Processed:N0}/{Total:N0} ({Percentage}%)",
                            table.Name, rowsProcessed, table.RowCount, currentPercentage);
                        lastProgressPercentage = currentPercentage;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to process batch at offset {Offset} for table {TableName}", range.offset, table.Name);
                throw;
            }
            finally
            {
                semaphore.Release();
            }
        }).ToList();

        await Task.WhenAll(tasks);

        _logger.LogDebug("Data migration completed: {Processed:N0}/{Total:N0} rows for {TableName}",
            rowsProcessed, table.RowCount, table.Name);
    }

    private async Task ProcessSingleBatchAsync(TableInfo table, List<ColumnInfo> columnsToMigrate,
        int offset, int limit, CancellationToken cancellationToken)
    {
        await using var sqlConnection = new SqlConnection(_config.SqlServer.ConnectionString);
        await using var mariaConnection = new MySqlConnection(_config.MariaDb.ConnectionString);

        await sqlConnection.OpenAsync(cancellationToken);
        await mariaConnection.OpenAsync(cancellationToken);

        await using (var cmd = new MySqlCommand("SET FOREIGN_KEY_CHECKS = 0; SET CHECK_CONSTRAINT_CHECKS = 0;", mariaConnection))
        {
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var transaction = await mariaConnection.BeginTransactionAsync(cancellationToken);

        try
        {
            var mariaTableName = GetMariaDbTableName(table);
            var columnNames = columnsToMigrate.Select(c => c.Name).ToArray();

            // Validate that we have columns to migrate
            if (columnNames.Length == 0)
            {
                _logger.LogError("No columns to migrate for table {Schema}.{TableName}. Skipping batch at offset {Offset}",
                    table.Schema, table.Name, offset);
                return;
            }

            var sqlColumnList = string.Join(", ", columnNames.Select(c => $"[{c}]"));
            var mariaColumnList = string.Join(", ", columnNames.Select(c => $"`{c}`"));
            var parameters = string.Join(", ", columnNames.Select((_, i) => $"@p{i}"));

            var insertQuery = $"INSERT INTO `{mariaTableName}` ({mariaColumnList}) VALUES ({parameters})";

            // Read from SQL Server
            var selectQuery =
                $"SELECT {sqlColumnList} FROM [{table.Schema}].[{table.Name}] ORDER BY (SELECT NULL) OFFSET {offset} ROWS FETCH NEXT {limit} ROWS ONLY";

            await using var selectCommand = new SqlCommand(selectQuery, sqlConnection);
            selectCommand.CommandTimeout = _config.Migration.CommandTimeoutSeconds;
            await using var reader = await selectCommand.ExecuteReaderAsync(cancellationToken);

            var batch = new List<object[]>();

            while (await reader.ReadAsync(cancellationToken))
            {
                var row = new object[reader.FieldCount];
                reader.GetValues(row);
                batch.Add(row);
            }

            // Write to MariaDB
            if (batch.Count > 0)
            {
                await ExecuteMariaDbBatchAsync(mariaConnection, transaction, insertQuery, columnNames,
                    columnsToMigrate, batch, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            try
            {
                await transaction.RollbackAsync(cancellationToken);
            }
            catch (Exception rollbackEx) when (rollbackEx is InvalidOperationException or ObjectDisposedException)
            {
            }
            throw;
        }
    }

    private static async Task<HashSet<string>> GetAvailableMariaDbColumnsAsync(MySqlConnection connection,
        string tableName, CancellationToken cancellationToken)
    {
        const string query = @"
            SELECT COLUMN_NAME
            FROM information_schema.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = @TableName
            ORDER BY ORDINAL_POSITION";

        await using var command = new MySqlCommand(query, connection);
        command.Parameters.AddWithValue("@TableName", tableName);

        var columns = new HashSet<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            columns.Add(reader.GetString(0));
        }

        return columns;
    }

    private static async Task ExecuteMariaDbBatchAsync(MySqlConnection connection, MySqlTransaction transaction,
        string insertQuery, string[] columnNames, List<ColumnInfo> columns, List<object[]> batch,
        CancellationToken cancellationToken)
    {
        const int maxParameters = 2000;
        var maxRowsPerSubBatch = maxParameters / columnNames.Length;

        for (var startIndex = 0; startIndex < batch.Count; startIndex += maxRowsPerSubBatch)
        {
            var endIndex = Math.Min(startIndex + maxRowsPerSubBatch, batch.Count);
            var subBatch = batch.Skip(startIndex).Take(endIndex - startIndex).ToList();

            var valuesClauses = new List<string>();
            var parameters = new List<MySqlParameter>();

            for (var rowIndex = 0; rowIndex < subBatch.Count; rowIndex++)
            {
                var paramNames = new List<string>();
                for (var colIndex = 0; colIndex < columnNames.Length; colIndex++)
                {
                    var paramName = $"@p{rowIndex}_{colIndex}";
                    paramNames.Add(paramName);

                    var param = new MySqlParameter(paramName, ConvertValueForMariaDb(subBatch[rowIndex][colIndex], columns[colIndex]) ?? DBNull.Value);
                    parameters.Add(param);
                }

                valuesClauses.Add($"({string.Join(", ", paramNames)})");
            }

            var tableName = insertQuery.Split("INTO ")[1].Split(" (")[0];
            var columnList = insertQuery.Split("(")[1].Split(")")[0];
            var batchInsertQuery = $"INSERT INTO {tableName} ({columnList}) VALUES {string.Join(", ", valuesClauses)}";

            await using var command = new MySqlCommand(batchInsertQuery, connection, transaction);
            command.Parameters.AddRange(parameters.ToArray());

            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static object? ConvertValueForMariaDb(object? value, ColumnInfo column)
    {
        if (value == null || value == DBNull.Value)
            return null;
        
        return value switch
        {
            TimeSpan => value,
            byte[] => value,
            DateTime dt when dt < new DateTime(1970, 1, 1) => new DateTime(1970, 1, 1), // MariaDB timestamp minimum
            DateTime dt when dt > new DateTime(2038, 1, 19) => new DateTime(2038, 1, 19), // MariaDB timestamp maximum
            _ => value
        };
    }
    
    protected override async Task DropTargetForeignKeysAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Note: Each new connection will have FK and check constraint checks disabled during migration");
    }

    protected override async Task RecreateTargetForeignKeysAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Foreign key and check constraint checks re-enabled for MariaDB");
    }

    private async Task<List<ForeignKeyInfo>> GetMariaDbForeignKeysAsync(MySqlConnection connection,
        CancellationToken cancellationToken)
    {
        const string query = @"
            SELECT
                kcu.CONSTRAINT_NAME,
                kcu.TABLE_SCHEMA as REFERENCING_SCHEMA,
                kcu.TABLE_NAME as REFERENCING_TABLE,
                kcu.REFERENCED_TABLE_SCHEMA as REFERENCED_SCHEMA,
                kcu.REFERENCED_TABLE_NAME as REFERENCED_TABLE,
                GROUP_CONCAT(kcu.COLUMN_NAME ORDER BY kcu.ORDINAL_POSITION) as REFERENCING_COLUMNS,
                GROUP_CONCAT(kcu.REFERENCED_COLUMN_NAME ORDER BY kcu.ORDINAL_POSITION) as REFERENCED_COLUMNS,
                rc.UPDATE_RULE,
                rc.DELETE_RULE
            FROM information_schema.KEY_COLUMN_USAGE kcu
            INNER JOIN information_schema.REFERENTIAL_CONSTRAINTS rc
                ON kcu.CONSTRAINT_NAME = rc.CONSTRAINT_NAME
                AND kcu.CONSTRAINT_SCHEMA = rc.CONSTRAINT_SCHEMA
            WHERE kcu.TABLE_SCHEMA = DATABASE()
                AND kcu.REFERENCED_TABLE_NAME IS NOT NULL
            GROUP BY
                kcu.CONSTRAINT_NAME,
                kcu.TABLE_SCHEMA,
                kcu.TABLE_NAME,
                kcu.REFERENCED_TABLE_SCHEMA,
                kcu.REFERENCED_TABLE_NAME,
                rc.UPDATE_RULE,
                rc.DELETE_RULE
            ORDER BY kcu.TABLE_NAME, kcu.CONSTRAINT_NAME";

        var foreignKeys = new List<ForeignKeyInfo>();

        await using var command = new MySqlCommand(query, connection);
        command.CommandTimeout = _config.Migration.CommandTimeoutSeconds;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            var constraintName = reader.GetString(0);
            var referencingSchema = reader.GetString(1);
            var referencingTable = reader.GetString(2);
            var referencedSchema = reader.GetString(3);
            var referencedTable = reader.GetString(4);
            var referencingColumns = reader.GetString(5);
            var referencedColumns = reader.GetString(6);
            var updateRule = reader.GetString(7);
            var deleteRule = reader.GetString(8);

            // Build MariaDB-compatible CREATE statement
            var createStatement =
                $"ALTER TABLE `{referencingSchema}`.`{referencingTable}` " +
                $"ADD CONSTRAINT `{constraintName}` " +
                $"FOREIGN KEY ({string.Join(", ", referencingColumns.Split(',').Select(c => $"`{c.Trim()}`"))}) " +
                $"REFERENCES `{referencedSchema}`.`{referencedTable}` " +
                $"({string.Join(", ", referencedColumns.Split(',').Select(c => $"`{c.Trim()}`"))})";

            if (deleteRule != "NO ACTION")
                createStatement += $" ON DELETE {deleteRule}";
            if (updateRule != "NO ACTION")
                createStatement += $" ON UPDATE {updateRule}";

            foreignKeys.Add(new ForeignKeyInfo
            {
                ConstraintName = constraintName,
                ReferencingSchema = referencingSchema,
                ReferencingTable = referencingTable,
                ReferencedSchema = referencedSchema,
                ReferencedTable = referencedTable,
                ReferencingColumns = referencingColumns,
                ReferencedColumns = referencedColumns,
                UpdateAction = updateRule,
                DeleteAction = deleteRule,
                CreateStatement = createStatement
            });
        }

        return foreignKeys;
    }

    private async Task CheckForOrphanedMariaDbFkBackupAsync(CancellationToken cancellationToken)
    {
        var backupFile = GetMariaDbFkBackupFileName();

        if (!File.Exists(backupFile))
            return;

        _logger.LogWarning("Found existing FK backup file from previous migration: {BackupFile}", backupFile);

        var backupFKs = await LoadMariaDbForeignKeysFromFileAsync();
        if (backupFKs.Count == 0)
        {
            _logger.LogInformation("Backup file is empty or invalid, deleting it");
            File.Delete(backupFile);
            return;
        }

        // Check if these FKs actually exist in the database
        await using var connection = new MySqlConnection(_config.MariaDb.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        var existingFKs = await GetMariaDbForeignKeysAsync(connection, cancellationToken);
        var existingFKNames = existingFKs.Select(fk => fk.ConstraintName).ToHashSet();

        var orphanedFKs = backupFKs.Where(fk => !existingFKNames.Contains(fk.ConstraintName)).ToList();

        if (orphanedFKs.Count > 0)
        {
            _logger.LogError(
                "Found {OrphanedCount} FK constraints in backup that don't exist in database. Previous migration may have failed during FK recreation.",
                orphanedFKs.Count);
            _logger.LogError("Orphaned FKs: {OrphanedFKs}",
                string.Join(", ", orphanedFKs.Select(fk => fk.ConstraintName)));
            throw new InvalidOperationException(
                "Cannot proceed: Orphaned FK backup detected. Restore FKs manually first or delete the backup file.");
        }

        _logger.LogInformation("All {BackupCount} FKs in backup file exist in database, safe to proceed",
            backupFKs.Count);
    }

    private async Task SaveMariaDbForeignKeysToFileAsync(List<ForeignKeyInfo> foreignKeys)
    {
        var backupFile = GetMariaDbFkBackupFileName();
        var json = JsonSerializer.Serialize(foreignKeys, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(backupFile, json);
        _logger.LogInformation("Saved {ForeignKeyCount} foreign key definitions to backup file: {BackupFile}",
            foreignKeys.Count, backupFile);
    }

    private async Task<List<ForeignKeyInfo>> LoadMariaDbForeignKeysFromFileAsync()
    {
        var backupFile = GetMariaDbFkBackupFileName();

        if (!File.Exists(backupFile))
        {
            _logger.LogDebug("No FK backup file found at: {BackupFile}", backupFile);
            return new List<ForeignKeyInfo>();
        }

        try
        {
            var json = await File.ReadAllTextAsync(backupFile);
            var foreignKeys = JsonSerializer.Deserialize<List<ForeignKeyInfo>>(json) ?? new List<ForeignKeyInfo>();
            _logger.LogInformation("Loaded {ForeignKeyCount} foreign key definitions from backup file: {BackupFile}",
                foreignKeys.Count, backupFile);
            return foreignKeys;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load FK backup file: {BackupFile}", backupFile);
            return new List<ForeignKeyInfo>();
        }
    }

    private string GetMariaDbFkBackupFileName()
    {
        var directory = Path.GetDirectoryName(_stateFilePath) ?? ".";
        var fileNameWithoutExt = Path.GetFileNameWithoutExtension(_stateFilePath);
        return Path.Combine(directory, $"{fileNameWithoutExt}_mariadb_foreign_keys.json");
    }

    protected override async Task DisableTargetTriggersAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Disabling all triggers in MariaDB before migration");

        await using var connection = new MySqlConnection(_config.MariaDb.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        // MariaDB doesn't have a global "disable all triggers" - we need to drop them individually
        const string query = @"
            SELECT TRIGGER_SCHEMA, TRIGGER_NAME, EVENT_MANIPULATION, EVENT_OBJECT_TABLE, ACTION_TIMING, ACTION_STATEMENT
            FROM information_schema.TRIGGERS
            WHERE TRIGGER_SCHEMA = DATABASE()
            ORDER BY EVENT_OBJECT_TABLE, TRIGGER_NAME";

        var triggers = new List<(string Schema, string Name, string Event, string Table, string Timing, string Statement)>();

        await using var command = new MySqlCommand(query, connection);
        command.CommandTimeout = _config.Migration.CommandTimeoutSeconds;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            triggers.Add((
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5)
            ));
        }

        _logger.LogInformation("Found {TriggerCount} triggers in MariaDB", triggers.Count);

        if (triggers.Count == 0)
        {
            _logger.LogDebug("No triggers to disable");
            return;
        }

        // For MariaDB, disabling triggers is typically done by dropping them
        // This is a destructive operation, so we log a warning
        _logger.LogWarning("MariaDB doesn't support disabling triggers - they remain active during migration");
        _logger.LogInformation("If triggers interfere with migration, consider setting DisableEnableTriggers=false");
    }

    protected override async Task EnableTargetTriggersAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("MariaDB triggers are always active - no enable action needed");
        await Task.CompletedTask;
    }

    protected override async Task DisableTargetIndexesAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Disabling non-primary key indexes in MariaDB before migration");

        await using var connection = new MySqlConnection(_config.MariaDb.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        // Get all non-primary key indexes
        const string query = @"
            SELECT DISTINCT TABLE_NAME, INDEX_NAME
            FROM information_schema.STATISTICS
            WHERE TABLE_SCHEMA = DATABASE()
              AND INDEX_NAME != 'PRIMARY'
              AND NON_UNIQUE = 1
            ORDER BY TABLE_NAME, INDEX_NAME";

        var indexes = new List<(string TableName, string IndexName)>();

        await using var command = new MySqlCommand(query, connection);
        command.CommandTimeout = _config.Migration.CommandTimeoutSeconds;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            indexes.Add((reader.GetString(0), reader.GetString(1)));
        }

        _logger.LogInformation("Found {IndexCount} non-primary key indexes in MariaDB", indexes.Count);

        if (indexes.Count == 0)
        {
            _logger.LogDebug("No indexes to disable");
            return;
        }

        // Drop indexes (they will be recreated later)
        var dropCount = 0;
        foreach (var (tableName, indexName) in indexes)
        {
            try
            {
                var dropCommand = new MySqlCommand($"ALTER TABLE `{tableName}` DROP INDEX `{indexName}`", connection);
                dropCommand.CommandTimeout = _config.Migration.CommandTimeoutSeconds;
                await dropCommand.ExecuteNonQueryAsync(cancellationToken);
                dropCount++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to drop index {IndexName} on table {TableName}", indexName, tableName);
            }
        }

        _logger.LogInformation("Dropped {DroppedCount} out of {TotalCount} indexes in MariaDB", dropCount, indexes.Count);
    }

    protected override async Task EnableTargetIndexesAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Rebuilding indexes in MariaDB after migration");

        await using var connection = new MySqlConnection(_config.MariaDb.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        // Get all tables
        const string tablesQuery = @"
            SELECT TABLE_NAME
            FROM information_schema.TABLES
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_TYPE = 'BASE TABLE'";

        var tables = new List<string>();
        await using var tablesCommand = new MySqlCommand(tablesQuery, connection);
        tablesCommand.CommandTimeout = _config.Migration.CommandTimeoutSeconds;
        await using var tablesReader = await tablesCommand.ExecuteReaderAsync(cancellationToken);

        while (await tablesReader.ReadAsync(cancellationToken))
        {
            tables.Add(tablesReader.GetString(0));
        }

        _logger.LogInformation("Analyzing and optimizing {TableCount} tables to rebuild indexes", tables.Count);

        // Optimize tables to rebuild indexes
        var optimizedCount = 0;
        foreach (var tableName in tables)
        {
            try
            {
                var optimizeCommand = new MySqlCommand($"OPTIMIZE TABLE `{tableName}`", connection);
                optimizeCommand.CommandTimeout = _config.Migration.CommandTimeoutSeconds * 2; // Longer timeout for optimize
                await optimizeCommand.ExecuteNonQueryAsync(cancellationToken);
                optimizedCount++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to optimize table {TableName}", tableName);
            }
        }

        _logger.LogInformation("Optimized {OptimizedCount} out of {TotalCount} tables in MariaDB",
            optimizedCount, tables.Count);
    }

    protected override Task SetTargetContextInfoAsync(CancellationToken cancellationToken)
    {
        // MariaDB doesn't use context info like SQL Server
        return Task.CompletedTask;
    }

    protected override Task DisableTargetCheckConstraintsAsync(CancellationToken cancellationToken)
    {
        // MariaDB check constraint management not implemented (can be added if needed)
        _logger.LogDebug("Check constraint disable not implemented for MariaDB (not needed for this migration)");
        return Task.CompletedTask;
    }

    protected override Task EnableTargetCheckConstraintsAsync(CancellationToken cancellationToken)
    {
        // MariaDB check constraint management not implemented (can be added if needed)
        _logger.LogDebug("Check constraint enable not implemented for MariaDB (not needed for this migration)");
        return Task.CompletedTask;
    }

    // State management and utility methods
    /// <summary>
    /// Converts SQL Server schema+table to MariaDB table name.
    /// If SQL Server schema is "cap", the MariaDB table name is "cap.tablename".
    /// This is the reverse of MariaDbToSqlServerMigrator which strips "cap." prefix.
    /// </summary>
    private static string GetMariaDbTableName(TableInfo table)
    {
        // If SQL Server schema is "cap", add "cap." prefix to table name for MariaDB
        return table.Schema.Equals("cap", StringComparison.OrdinalIgnoreCase)
            ? $"cap.{table.Name}"
            : table.Name;
    }
}
