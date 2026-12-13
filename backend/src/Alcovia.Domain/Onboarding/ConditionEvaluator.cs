using System.Globalization;
using System.Text.Json.Nodes;

namespace Alcovia.Domain.Onboarding;

/// <summary>
/// Evaluates showIf conditions against answers. Grammar (one operator per object):
///   {"eq":  [key, value]}      answer equals value (for multi-select: contains value)
///   {"neq": [key, value]}      answered and not equal
///   {"in":  [key, [v1, v2]]}   answer equals any value
///   {"gte": [key, number]}  {"lte": [key, number]}
///   {"answered": key}
///   {"all": [c1, c2]}  {"any": [c1, c2]}  {"not": c}
/// An unanswered key makes eq/neq/in/gte/lte false, so hidden branches stay hidden.
/// </summary>
public static class ConditionEvaluator
{
    public static readonly string[] Operators = { "eq", "neq", "in", "gte", "lte", "answered", "all", "any", "not" };

    public static bool Evaluate(JsonNode? condition, IReadOnlyDictionary<string, JsonNode?> answers)
    {
        if (condition is null) return true;
        if (condition is not JsonObject obj || obj.Count != 1)
            throw new FlowException("A condition must be an object with exactly one operator.");

        var (op, arg) = obj.First();
        switch (op)
        {
            case "all":
                return AsArray(arg, op).All(c => Evaluate(c, answers));
            case "any":
                return AsArray(arg, op).Any(c => Evaluate(c, answers));
            case "not":
                return !Evaluate(arg, answers);
            case "answered":
                return answers.ContainsKey(Scalar(arg));
            case "eq":
            case "neq":
            case "in":
            case "gte":
            case "lte":
            {
                var args = AsArray(arg, op);
                if (args.Count != 2) throw new FlowException($"'{op}' needs [questionKey, value].");
                var key = Scalar(args[0]);
                if (!answers.TryGetValue(key, out var answer)) return false;
                return op switch
                {
                    "eq" => Matches(answer, args[1]),
                    "neq" => !Matches(answer, args[1]),
                    "in" => AsArray(args[1], "in values").Any(v => Matches(answer, v)),
                    "gte" => Number(answer) is { } a1 && Number(args[1]) is { } b1 && a1 >= b1,
                    "lte" => Number(answer) is { } a2 && Number(args[1]) is { } b2 && a2 <= b2,
                    _ => false
                };
            }
            default:
                throw new FlowException($"Unknown condition operator '{op}'.");
        }
    }

    /// <summary>Every question key a condition reads. Used by the validator.</summary>
    public static IEnumerable<string> ReferencedKeys(JsonNode? condition)
    {
        if (condition is not JsonObject obj || obj.Count != 1) yield break;
        var (op, arg) = obj.First();
        switch (op)
        {
            case "all":
            case "any":
                if (arg is JsonArray arr)
                    foreach (var c in arr)
                    foreach (var k in ReferencedKeys(c))
                        yield return k;
                break;
            case "not":
                foreach (var k in ReferencedKeys(arg)) yield return k;
                break;
            case "answered":
                yield return Scalar(arg);
                break;
            default:
                if (arg is JsonArray a && a.Count > 0) yield return Scalar(a[0]);
                break;
        }
    }

    /// <summary>Literal values a condition compares a key with: (key, value). Used to catch typos in option values.</summary>
    public static IEnumerable<(string Key, string Value)> ComparedValues(JsonNode? condition)
    {
        if (condition is not JsonObject obj || obj.Count != 1) yield break;
        var (op, arg) = obj.First();
        switch (op)
        {
            case "all":
            case "any":
                if (arg is JsonArray arr)
                    foreach (var c in arr)
                    foreach (var v in ComparedValues(c))
                        yield return v;
                break;
            case "not":
                foreach (var v in ComparedValues(arg)) yield return v;
                break;
            case "eq":
            case "neq":
                if (arg is JsonArray a && a.Count == 2) yield return (Scalar(a[0]), Scalar(a[1]));
                break;
            case "in":
                if (arg is JsonArray b && b.Count == 2 && b[1] is JsonArray vals)
                    foreach (var v in vals) yield return (Scalar(b[0]), Scalar(v));
                break;
        }
    }

    public static void ValidateShape(JsonNode? condition)
    {
        if (condition is null) return;
        if (condition is not JsonObject obj || obj.Count != 1)
            throw new FlowException("A condition must be an object with exactly one operator.");
        var (op, arg) = obj.First();
        if (!Operators.Contains(op)) throw new FlowException($"Unknown condition operator '{op}'.");
        switch (op)
        {
            case "all":
            case "any":
                foreach (var c in AsArray(arg, op)) ValidateShape(c);
                break;
            case "not":
                ValidateShape(arg);
                break;
            case "answered":
                Scalar(arg);
                break;
            default:
                var args = AsArray(arg, op);
                if (args.Count != 2) throw new FlowException($"'{op}' needs [questionKey, value].");
                if (op == "in") AsArray(args[1], "in values");
                break;
        }
    }

    private static bool Matches(JsonNode? answer, JsonNode? expected)
    {
        var want = Scalar(expected);
        if (answer is JsonArray many) return many.Any(a => string.Equals(Scalar(a), want, StringComparison.OrdinalIgnoreCase));
        return string.Equals(Scalar(answer), want, StringComparison.OrdinalIgnoreCase);
    }

    private static double? Number(JsonNode? node) =>
        double.TryParse(Scalar(node), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    internal static string Scalar(JsonNode? node) => node switch
    {
        null => "",
        JsonValue v => v.ToString(),
        _ => throw new FlowException("Expected a single value, got an object or array.")
    };

    private static JsonArray AsArray(JsonNode? node, string op) =>
        node as JsonArray ?? throw new FlowException($"'{op}' expects an array.");
}

public sealed class FlowException(string message) : Exception(message);
