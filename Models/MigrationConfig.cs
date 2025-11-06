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
    public bool DisableEnableIndexes { get; set; }
    public bool DisableEnableChecks { get; set; }
    public bool DisableEnableForeignKeys { get; set; }
    public bool DisableEnableTriggers { get; set; }
    public int CommandTimeoutSeconds { get; set; } = 300;
    public int ConnectionTimeoutSeconds { get; set; } = 30;
}
