namespace DbMigrator.Models;

public class MigrationConfig
{
    public DatabaseConfig MariaDb { get; set; } = new();
    public DatabaseConfig SqlServer { get; set; } = new();
    public MigrationSettings Migration { get; set; } = new();
}

public class DatabaseConfig
{
    public string ConnectionString { get; set; } = string.Empty;
}

public class MigrationSettings
{
    public int BatchSize { get; set; } = 10000;
    public int MaxConcurrency { get; set; } = 4;
    public bool EnableParallelMigration { get; set; } = true;
    public List<string> BlacklistedTables { get; set; } = new();
    public List<string> WhitelistedTables { get; set; } = new();
    public bool ResumeMode { get; set; } = false;
    public string StateFile { get; set; } = "migration_state.json";
    public string LogLevel { get; set; } = "Information";
    public int CommandTimeoutSeconds { get; set; } = 300; // 5 minutes default
    public int ConnectionTimeoutSeconds { get; set; } = 30; // 30 seconds default
}

public class TableInfo
{
    public string Name { get; set; } = string.Empty;
    public string Schema { get; set; } = string.Empty;
    public List<ColumnInfo> Columns { get; set; } = new();
    public long RowCount { get; set; }
}

public class ColumnInfo
{
    public string Name { get; set; } = string.Empty;
    public string DataType { get; set; } = string.Empty;
    public bool IsNullable { get; set; }
    public bool IsIdentity { get; set; }
    public bool IsComputed { get; set; }
    public int? MaxLength { get; set; }
    public byte? Precision { get; set; }
    public byte? Scale { get; set; }
}

public class MigrationState
{
    public string MigrationId { get; set; } = Guid.NewGuid().ToString();
    public DateTime StartedAt { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAt { get; set; }
    public string Status { get; set; } = "NotStarted";
    public List<TableStatus> CompletedTables { get; set; } = new();
    public List<TableStatus> FailedTables { get; set; } = new();
    public List<TableStatus> SkippedTables { get; set; } = new();
    public string? CurrentTable { get; set; } // Legacy single table tracking
    public List<string> CurrentTables { get; set; } = new(); // Multi-threaded current tables
    public Dictionary<string, TableProgress> TableProgress { get; set; } = new(); // Real-time table progress
    public long TotalRowsMigrated { get; set; }
    public TimeSpan ElapsedTime { get; set; }
    public int TotalTablesToProcess { get; set; }
}

public class TableProgress
{
    public string TableName { get; set; } = string.Empty;
    public long TotalRows { get; set; }
    public long ProcessedRows { get; set; }
    public int PercentageComplete => TotalRows > 0 ? (int)Math.Min(100, (ProcessedRows * 100) / TotalRows) : 0;
    public DateTime LastUpdated { get; set; } = DateTime.UtcNow;
}

public class TableStatus
{
    public string TableName { get; set; } = string.Empty;
    public string Schema { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public string? ErrorMessage { get; set; }
    public long RowCount { get; set; }
    public TimeSpan Duration { get; set; }
}