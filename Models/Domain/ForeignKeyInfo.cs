namespace DbMigrator.Models.Domain;

public class ForeignKeyInfo
{
    public string ConstraintName { get; set; } = string.Empty;
    public string ReferencingSchema { get; set; } = string.Empty;
    public string ReferencingTable { get; set; } = string.Empty;
    public string ReferencedSchema { get; set; } = string.Empty;
    public string ReferencedTable { get; set; } = string.Empty;
    public string ReferencingColumns { get; set; } = string.Empty;
    public string ReferencedColumns { get; set; } = string.Empty;
    public string DeleteAction { get; set; } = string.Empty;
    public string UpdateAction { get; set; } = string.Empty;
    public string CreateStatement { get; set; } = string.Empty;
}