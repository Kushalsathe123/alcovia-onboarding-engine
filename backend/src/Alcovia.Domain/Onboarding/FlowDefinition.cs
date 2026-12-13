using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Alcovia.Domain.Onboarding;

public sealed class FlowDefinition
{
    public List<FlowQuestion> Questions { get; set; } = new();
    public List<FlowContent> Content { get; set; } = new();

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static FlowDefinition Parse(string json) =>
        JsonSerializer.Deserialize<FlowDefinition>(json, Json) ?? new FlowDefinition();

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public IEnumerable<FlowQuestion> Ordered => Questions.OrderBy(q => q.Order).ThenBy(q => q.Key, StringComparer.Ordinal);
}

public sealed class FlowQuestion
{
    public string Key { get; set; } = "";
    public string Text { get; set; } = "";
    /// <summary>single | multi | text | number</summary>
    public string Type { get; set; } = "single";
    public List<string>? Options { get; set; }
    public int Order { get; set; }
    public string? HelpText { get; set; }
    /// <summary>Condition over earlier answers, e.g. {"eq": ["competitive_exam", "yes"]}. Null = always shown.</summary>
    public JsonNode? ShowIf { get; set; }
}

public sealed class FlowContent
{
    public string Key { get; set; } = "";
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public JsonNode? ShowIf { get; set; }
}
