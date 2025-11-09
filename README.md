# Database Migration Tool (.NET Core)

## Bidirectional Migration: MariaDB ⇄ SQL Server

## 🚀 Flow

1. 🔍 Discover tables
2. ⚙️  Set context info globally
3. 🔒 Drop all foreign key constraints globally (if enabled)
4. 🔒 Disable all check constraints globally (if enabled)
5. 📊 Disable non-clustered indexes globally (if enabled)
6. 🔧 Disable all triggers globally (if enabled)
7. 🚀 Run table migrations in parallel
8. 🔒 Recreate all foreign key constraints globally (if enabled)
9. 🔒 Re-enable all check constraints globally (if enabled)
10. 📊 Rebuild non-clustered indexes globally (if enabled)
11. 🔧 Re-enable all triggers globally (if enabled)
12. ✅ Complete migration


## 🚀 Usage

### Build and Run
```bash
# Navigate to project directory
cd /Users/fullfiction/Documents/projects/dbmigrator-netcore/DbMigrator

# Build the project
dotnet build

# Run interactive menu
dotnet run

# Run fresh migration
dotnet run -- --migrate

# Show help
dotnet run -- --help

# Check migration status
dotnet run -- --status

# Reset migration state (start fresh)
dotnet run -- --reset

# Resume from previous migration
dotnet run -- --resume

# Generate dropped foreign key recreation script
dotnet run -- --recreate-constraints

```

### Command Line Options
- `--help, -h` - Show help message
- `--migrate, -m` - Run fresh migration
- `--status, -s` - Show current migration status
- `--reset` - Reset migration state (start fresh)
- `--resume, -r` - Resume from previous migration
- `--recreate-constraints, -rc` - Create file with fks recreate script

## ⚙️ Configuration

Edit `appsettings.json` to configure migration behavior:

### Direction

Set the `Direction` property to specify migration direction:
- `"MariaDbToSqlServer"` - Migrate from MariaDB to SQL Server
- `"SqlServerToMariaDb"` - Migrate from SQL Server to MariaDB

```json
"Migration": {
  "Direction": "MariaDbToSqlServer",
  ...
}
```

### Migration Settings

| Setting | Type | Default | Description |
|---------|------|---------|-------------|
| `Direction` | string | "MariaDbToSqlServer" | Migration direction: "MariaDbToSqlServer" or "SqlServerToMariaDb" |
| `BatchSize` | int | 5000 | Number of rows to process per batch |
| `MaxConcurrency` | int | 8 | Maximum number of tables to migrate in parallel |
| `BatchConcurrency` | int | 1 | Number of batches to process in parallel within a single table (1 = sequential) |
| `EnableParallelMigration` | bool | true | Enable/disable parallel table migration |
| `DisableEnableIndexes` | bool | false | Drop and recreate non-clustered indexes during migration |
| `DisableEnableChecks` | bool | false | Disable and re-enable check constraints during migration |
| `DisableEnableForeignKeys` | bool | false | Drop and recreate foreign key constraints during migration |
| `DisableEnableTriggers` | bool | false | Disable and re-enable triggers during migration |
| `TruncateData` | bool | true | Truncate/delete existing data in target tables before migration |
| `ResumeMode` | bool | false | Resume from previous migration state |
| `StateFile` | string | "migration_state.json" | Path to migration state file |
| `BlacklistedTables` | array | [] | Tables to exclude from migration (supports wildcards) |
| `WhitelistedTables` | array | [] | Only migrate these tables (supports wildcards) |

### Performance Optimization Options

**Default behavior (all options set to false):**
- Database is ready for data migration only
- Foreign keys, triggers, indexes, and checks will remain as-is
- All other work (schema changes, constraints, etc.) should be done manually

**When to enable options:**
- `DisableEnableIndexes`: Enable when migrating large tables to improve insert performance
- `DisableEnableChecks`: Enable when check constraints slow down data insertion
- `DisableEnableForeignKeys`: Enable when you need to temporarily remove foreign key constraints
- `DisableEnableTriggers`: Enable when triggers interfere with data migration

### Batch Concurrency

The `BatchConcurrency` setting controls how many batches are processed in parallel **within a single table**.

**How it works:**
- `BatchConcurrency = 1` (default): Batches processed sequentially with single transaction (safest)
- `BatchConcurrency > 1`: Multiple batches processed in parallel with separate transactions per batch (faster for large tables)

**Example:**
For a table with 4.3M rows and `BatchSize = 10000`:
- `BatchConcurrency = 1`: Process 430 batches sequentially
- `BatchConcurrency = 4`: Process 4 batches at a time in parallel (430 batches total, but 4 concurrent)

**When to use parallel batch processing:**
- Large tables (> 1M rows) that take a long time to migrate
- When you have sufficient database connection resources
- When network latency is a bottleneck

**Important notes:**
- Each parallel batch uses its own database connection and transaction
- Higher concurrency = more database connections (ensure your connection pool can handle it)
- For tables with millions of rows, `BatchConcurrency = 2-4` can significantly speed up migration
- Works in combination with `MaxConcurrency` (which controls parallel table migration)
