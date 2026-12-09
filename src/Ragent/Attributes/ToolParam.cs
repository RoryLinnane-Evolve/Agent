namespace Ragent.Attributes;

[AttributeUsage(AttributeTargets.Parameter)]
public class ToolParam: Attribute {
    public required string Description { get; set; }
}