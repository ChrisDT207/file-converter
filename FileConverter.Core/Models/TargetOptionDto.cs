namespace FileConverter.Core.Models;

public class TargetOptionDto
{
    public string Extension { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty; // see FormatDefinition.Category
    public string Description { get; set; } = string.Empty;
}
