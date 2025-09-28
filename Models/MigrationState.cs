namespace DbMigrator.Models;

public class MigrationState
{
    public string MigrationId { get; set; } = Guid.NewGuid().ToString();
    public DateTime StartedAt { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAt { get; set; }
    public string Status { get; set; } = "NotStarted";
    public List<TableStatus> CompletedTables { get; set; } = new();
    public List<TableStatus> FailedTables { get; set; } = new();
    public List<TableStatus> SkippedTables { get; set; } = new();
    public List<string> CurrentTables { get; set; } = new();
    public Dictionary<string, TableProgress> TableProgress { get; set; } = new(); // Real-time table progress
    public long TotalRowsMigrated { get; set; }
    public TimeSpan ElapsedTime { get; set; }
    public int TotalTablesToProcess { get; set; }
}