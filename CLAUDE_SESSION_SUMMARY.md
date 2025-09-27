# Claude Code Session Summary - DbMigrator Project

## Project Overview
**DbMigrator** is a .NET Core application that migrates data from MariaDB to SQL Server. It handles large-scale database migrations with batch processing, constraint management, and robust error handling.

## Session Date
2025-09-25

## Key Issues Resolved

### 1. Batch SELECT Implementation ✅
**Problem**: Original code used single large SELECT queries that loaded entire tables into memory.
```csharp
// BEFORE: Memory-intensive approach
var selectQuery = $"SELECT {mariaColumnList} FROM `{table.Name}`";
// Would load entire table into memory
```

**Solution**: Implemented batch SELECT using existing BatchSize configuration (10,000 rows).
```csharp
// AFTER: Memory-efficient batch processing
while (offset < table.RowCount) {
    var selectQuery = $"SELECT {mariaColumnList} FROM `{table.Name}` LIMIT {_config.Migration.BatchSize} OFFSET {offset}";
    // Process 10k rows at a time
    offset += _config.Migration.BatchSize;
}
```

**File**: `Services/DatabaseMigrator.cs:434-472`

### 2. SQL Server Parameter Limit Fix ✅
**Problem**: Parameterized batch insert fallback exceeded SQL Server's 2100 parameter limit.
```
Error: "The server supports a maximum of 2100 parameters"
```

**Solution**: Added sub-batching logic to split large batches into safe parameter counts.
```csharp
const int maxParameters = 2000; // Leave buffer
var maxRowsPerSubBatch = maxParameters / columnNames.Length;
// Table with 50 columns: 2000 ÷ 50 = 40 rows per sub-batch
```

**Files**:
- `ExecuteParameterizedBatchAsync()` - Main batching logic
- `ExecuteParameterizedSubBatchAsync()` - Individual sub-batch processing

### 3. CHECK Constraint Handling ✅
**Problem**: Only foreign key constraints were being disabled, CHECK constraints caused INSERT failures.
```
Error: "The INSERT statement conflicted with the CHECK constraint"
```

**Solution**: Extended constraint disabling to include CHECK constraints.
```csharp
// Disable both foreign key AND check constraints
FROM sys.foreign_keys;     // Existing
FROM sys.check_constraints; // Added
```

**Files**:
- `DisableConstraintsGloballyAsync()` - Added CHECK constraint disabling
- `EnableConstraintsGloballyAsync()` - Added CHECK constraint re-enabling

### 4. SqlBulkCopy Identity Column Fix ✅
**Problem**: SqlBulkCopy failed with identity columns despite `IDENTITY_INSERT` being set.
```
Error: "Explicit value must be specified for identity column"
```

**Solution**: Added `SqlBulkCopyOptions.KeepIdentity` option for tables with identity columns.
```csharp
var hasIdentity = columns.Any(c => c.IsIdentity);
var options = hasIdentity ? SqlBulkCopyOptions.KeepIdentity : SqlBulkCopyOptions.Default;
using var bulkCopy = new SqlBulkCopy(connection, options, transaction);
```

**File**: `ExecuteBulkInsertAsync()` method

### 5. SqlBulkCopy Column Mapping Fix ✅
**Problem**: Column mapping error showing comma-separated column names as single column.
```
Error: "The given ColumnName 'ID,BDID,DocType...' does not match up with any column"
```

**Solution**: Fixed destination table name and added proper column mapping.
```csharp
// BEFORE: Used potentially modified table name
bulkCopy.DestinationTableName = $"[{tableInfo.Schema}].[{actualTableName}]";

// AFTER: Use verified table name from SQL Server
bulkCopy.DestinationTableName = $"[{tableInfo.Schema}].[{tableInfo.TableName}]";

// Added mapping clear and debug logging
bulkCopy.ColumnMappings.Clear();
```

### 6. Transaction Disposal Error Handling ✅
**Problem**: Misleading error logs after successful migrations due to transaction disposal issues.
```
Error: "This SqlTransaction has completed; it is no longer usable"
```

**Solution**: Added transaction state tracking and safe disposal.
```csharp
bool transactionCompleted = false;

await transaction.CommitAsync();
transactionCompleted = true; // Track successful commit

// Only rollback if not completed
if (transaction != null && !transactionCompleted) {
    // Safe rollback
}

// Safe disposal with exception handling
try {
    transaction?.Dispose();
} catch (Exception ex) when (ex is InvalidOperationException || ex is ObjectDisposedException) {
    _logger.LogDebug("Transaction already disposed, skipping dispose");
}
```

## Current Architecture

### Data Flow
1. **Discovery**: Query MariaDB for tables, match with SQL Server schemas
2. **Batch Processing**: Process tables in configurable batches (10,000 rows)
3. **Constraint Management**: Disable FK and CHECK constraints globally
4. **Data Transfer**:
   - Primary: SqlBulkCopy (fast, efficient)
   - Fallback: Parameterized inserts (handles complex scenarios)
5. **Identity Handling**: Automatic IDENTITY_INSERT management
6. **Cleanup**: Re-enable constraints after all migrations

### Key Configuration
- **BatchSize**: 10,000 rows (configurable in appsettings)
- **Parallel Processing**: Supported with configurable concurrency
- **Resume Mode**: Can restart from failed state
- **Filtering**: Whitelist/blacklist table patterns

### Error Handling Strategy
- **Graceful Degradation**: SqlBulkCopy → Parameterized inserts
- **Transaction Safety**: Automatic rollback on failures
- **State Persistence**: Migration progress saved to JSON file
- **Constraint Recovery**: Always attempt to re-enable constraints

## Testing Status
- ✅ Batch SELECT: Memory usage optimized
- ✅ Parameter limits: Handles tables with many columns
- ✅ Constraint conflicts: CHECK and FK constraints disabled
- ✅ Identity columns: Both SqlBulkCopy and parameterized inserts work
- ✅ Large datasets: Successfully processes tables with millions of rows
- ✅ Error recovery: Clean transaction handling and logging

## Future Considerations
- **Performance**: Consider table-specific batch sizes based on column count
- **Monitoring**: Add metrics for bulk copy vs parameterized insert usage
- **Validation**: Post-migration row count verification
- **Indexes**: Consider rebuilding indexes after migration

## Files Modified
- `Services/DatabaseMigrator.cs` - Primary service class with all improvements

## Migration Flow Summary
```
MariaDB Tables → Batch SELECT (10k rows) →
SqlBulkCopy (primary) OR Parameterized INSERT (fallback) →
SQL Server Tables
```

This implementation handles the complete migration pipeline with robust error handling and optimal performance for large-scale database migrations.