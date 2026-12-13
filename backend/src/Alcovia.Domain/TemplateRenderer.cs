using System.Text.RegularExpressions;

namespace Alcovia.Domain;

public static partial class TemplateRenderer
{
    [GeneratedRegex(@"\{\{\s*([a-zA-Z0-9_]+)\s*\}\}")]
    private static partial Regex Placeholder();

    /// <summary>Replaces {{placeholders}}. Unknown placeholders render as empty, never as raw braces.</summary>
    public static string Render(string template, IReadOnlyDictionary<string, string> model) =>
        Placeholder().Replace(template, m => model.TryGetValue(m.Groups[1].Value, out var v) ? v : "");

    public static IReadOnlyList<string> Placeholders(string template) =>
        Placeholder().Matches(template).Select(m => m.Groups[1].Value).Distinct().ToList();
}
