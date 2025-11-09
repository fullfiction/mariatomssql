namespace DbMigrator.Models.State;

public class TableProgress
{
    public string TableName { get; set; } = string.Empty;
    public long TotalRows { get; set; }
    public long ProcessedRows { get; set; }
    public int PercentageComplete => TotalRows > 0 ? (int)Math.Min(100, (ProcessedRows * 100) / TotalRows) : 0;
    public DateTime LastUpdated { get; set; } = DateTime.UtcNow;
}