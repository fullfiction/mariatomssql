using Microsoft.Extensions.Logging;
using DbMigrator.Models;
using DbMigrator.Models.Config;
using DbMigrator.Core.Interfaces;

namespace DbMigrator.Services.Common;

/// <summary>
/// Factory for creating the appropriate migrator based on migration direction
/// </summary>
public static class MigrationFactory
{
    /// <summary>
    /// Creates a migrator instance based on the configured direction
    /// </summary>
    public static IMigrationOrchestrator CreateMigrator(
        MigrationConfig config,
        ILoggerFactory loggerFactory)
    {
        return config.Migration.Direction switch
        {
            MigrationDirection.MariaDbToSqlServer => new MariaDbToSqlServerMigrator(
                config,
                loggerFactory.CreateLogger<MariaDbToSqlServerMigrator>()),

            MigrationDirection.SqlServerToMariaDb => new SqlServerToMariaDbMigrator(
                config,
                loggerFactory.CreateLogger<SqlServerToMariaDbMigrator>()),

            _ => throw new ArgumentException($"Unsupported migration direction: {config.Migration.Direction}")
        };
    }

    /// <summary>
    /// Gets the migration direction description
    /// </summary>
    public static string GetDirectionDescription(MigrationDirection direction)
    {
        return direction switch
        {
            MigrationDirection.MariaDbToSqlServer => "MariaDB → SQL Server",
            MigrationDirection.SqlServerToMariaDb => "SQL Server → MariaDB",
            _ => "Unknown"
        };
    }
}
