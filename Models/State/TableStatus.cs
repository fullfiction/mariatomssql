namespace DbMigrator.Models.State;

public class TableStatus
{
    public string TableName { get; set; } = string.Empty;
    public string Schema { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public string? ErrorMessage { get; set; }
    public long RowCount { get; set; }
    public TimeSpan Duration { get; set; }
}