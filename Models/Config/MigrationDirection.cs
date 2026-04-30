namespace DbMigrator.Models.Config;

/// <summary>
/// Specifies the direction of migration
/// </summary>
public enum MigrationDirection
{
    /// <summary>
    /// MariaDB to SQL Server migration
    /// </summary>
    MariaDbToSqlServer,

    /// <summary>
    /// SQL Server to MariaDB migration
    /// </summary>
    SqlServerToMariaDb
}
