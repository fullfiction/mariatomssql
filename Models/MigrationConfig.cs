using DbMigrator.Models.Config;

namespace DbMigrator.Models;

public class MigrationConfig
{
    public DatabaseConfig MariaDb { get; set; } = new();
    public DatabaseConfig SqlServer { get; set; } = new();
    public MigrationSettings Migration { get; set; } = new();

    /// <summary>
    /// Gets the source database configuration based on migration direction
    /// </summary>
    public DatabaseConfig GetSourceConfig() =>
        Migration.Direction == MigrationDirection.MariaDbToSqlServer ? MariaDb : SqlServer;

    /// <summary>
    /// Gets the target database configuration based on migration direction
    /// </summary>
    public DatabaseConfig GetTargetConfig() =>
        Migration.Direction == MigrationDirection.MariaDbToSqlServer ? SqlServer : MariaDb;
}

public class DatabaseConfig
{
    public string ConnectionString { get; set; } = string.Empty;
}

public class MigrationSettings
{
    public MigrationDirection Direction { get; set; } = MigrationDirection.MariaDbToSqlServer;
    public int BatchSize { get; set; } = 10000;
    public int MaxConcurrency { get; set; } = 4;
    public int BatchConcurrency { get; set; } = 1;
    public bool EnableParallelMigration { get; set; } = true;
    public List<string> BlacklistedTables { get; set; } = new();
    public List<string> WhitelistedTables { get; set; } = new();
    public bool ResumeMode { get; set; } = false;
    public string StateFile { get; set; } = "migration_state.json";
    public bool DisableEnableIndexes { get; set; }
    public bool DisableEnableChecks { get; set; }
    public bool DisableEnableForeignKeys { get; set; }
    public bool DisableEnableTriggers { get; set; }
    public bool TruncateData { get; set; } = true;
    public int CommandTimeoutSeconds { get; set; } = 300;
    public int ConnectionTimeoutSeconds { get; set; } = 30;
}
