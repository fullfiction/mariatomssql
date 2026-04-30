namespace DbMigrator.Models.Domain;

public class TableInfo
{
    public string Name { get; set; } = string.Empty;
    public string Schema { get; set; } = string.Empty;
    public List<ColumnInfo> Columns { get; set; } = new();
    public long RowCount { get; set; }
    public bool HasCheckConstraints { get; set; }
    public List<CheckConstraintInfo> CheckConstraints { get; set; } = new();
}