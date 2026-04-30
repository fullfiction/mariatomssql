using DbMigrator.Models.Domain;
using DbMigrator.Models.State;
namespace DbMigrator.Core.Interfaces;

/// <summary>
/// Main orchestrator interface for database migration
/// </summary>
public interface IMigrationOrchestrator
{
    /// <summary>
    /// Executes the migration process
    /// </summary>
    Task<bool> MigrateAsync(CancellationToken cancellationToken = default);
}
