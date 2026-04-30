namespace DbMigrator.Models.Domain;

public class CheckConstraintInfo
{
    public string ConstraintName { get; set; } = string.Empty;
    public string SchemaName { get; set; } = string.Empty;
    public string TableName { get; set; } = string.Empty;
    public string Definition { get; set; } = string.Empty;
    public string CreateStatement { get; set; } = string.Empty;
}