using System.Globalization;
using System.Text.Json.Nodes;

namespace Alcovia.Domain.Onboarding;

/// <summary>
/// Deterministic, rule-based question picker.
/// Guarantee: a question or content card is shown only if its condition holds for answers the student
/// already gave, and conditions may only read earlier questions (enforced at publish).
/// So a student who said "no exam" can never be shown an exam question.
/// </summary>
public static class DecisionEngine
{
    public static FlowQuestion? Next(FlowDefinition flow, IReadOnlyDictionary<string, JsonNode?> answers) =>
        flow.Ordered.FirstOrDefault(q => !answers.ContainsKey(q.Key) && ConditionEvaluator.Evaluate(q.ShowIf, answers));

    public static bool IsAllowed(FlowDefinition flow, string questionKey, IReadOnlyDictionary<string, JsonNode?> answers)
    {
        var q = flow.Questions.FirstOrDefault(x => x.Key == questionKey);
        return q is not null && ConditionEvaluator.Evaluate(q.ShowIf, answers);
    }

    public static IReadOnlyList<FlowContent> VisibleContent(FlowDefinition flow, IReadOnlyDictionary<string, JsonNode?> answers) =>
        flow.Content.Where(c => ConditionEvaluator.Evaluate(c.ShowIf, answers)).ToList();

    /// <summary>
    /// After an earlier answer changes, returns answers whose question is no longer shown.
    /// One pass in order is enough because conditions only read earlier questions.
    /// </summary>
    public static IReadOnlyList<string> AnswersToDrop(FlowDefinition flow, IReadOnlyDictionary<string, JsonNode?> answers)
    {
        var kept = new Dictionary<string, JsonNode?>();
        var drop = new List<string>();
        foreach (var q in flow.Ordered)
        {
            if (!answers.TryGetValue(q.Key, out var value)) continue;
            if (ConditionEvaluator.Evaluate(q.ShowIf, kept)) kept[q.Key] = value;
            else drop.Add(q.Key);
        }
        // Answers to keys that no longer exist in the flow are left alone (harmless, kept for history).
        return drop;
    }

    public static string? ValidateAnswer(FlowQuestion q, JsonNode? value)
    {
        switch (q.Type)
        {
            case "single":
                if (value is not JsonValue) return "Pick one option.";
                return q.Options!.Contains(ConditionEvaluator.Scalar(value), StringComparer.OrdinalIgnoreCase) ? null : "That option is not available.";
            case "multi":
                if (value is not JsonArray arr || arr.Count == 0) return "Pick at least one option.";
                return arr.All(v => v is JsonValue && q.Options!.Contains(ConditionEvaluator.Scalar(v), StringComparer.OrdinalIgnoreCase))
                    ? null : "One of the options is not available.";
            case "number":
                return value is JsonValue && double.TryParse(ConditionEvaluator.Scalar(value), NumberStyles.Float, CultureInfo.InvariantCulture, out _)
                    ? null : "Enter a number.";
            case "text":
                return value is JsonValue && ConditionEvaluator.Scalar(value).Trim().Length is > 0 and <= 1000
                    ? null : "Enter an answer (up to 1000 characters).";
            default:
                return $"Unknown question type '{q.Type}'.";
        }
    }

    public static readonly string[] QuestionTypes = { "single", "multi", "text", "number" };

    /// <summary>Errors that block publishing. Empty list = publishable.</summary>
    public static List<string> Validate(FlowDefinition flow)
    {
        var errors = new List<string>();
        if (flow.Questions.Count == 0) errors.Add("The flow has no questions.");

        var byKey = new Dictionary<string, FlowQuestion>();
        foreach (var q in flow.Questions)
        {
            if (string.IsNullOrWhiteSpace(q.Key)) { errors.Add("A question has an empty key."); continue; }
            if (!byKey.TryAdd(q.Key, q)) errors.Add($"Duplicate question key '{q.Key}'.");
            if (string.IsNullOrWhiteSpace(q.Text)) errors.Add($"'{q.Key}' has no text.");
            if (!QuestionTypes.Contains(q.Type)) errors.Add($"'{q.Key}' has unknown type '{q.Type}'.");
            if (q.Type is "single" or "multi" && (q.Options is null || q.Options.Count < 2))
                errors.Add($"'{q.Key}' needs at least two options.");
        }

        var orderOf = flow.Ordered.Select((q, i) => (q.Key, i)).GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.First().i);

        void CheckCondition(string owner, JsonNode? cond, int? ownerIndex)
        {
            try { ConditionEvaluator.ValidateShape(cond); }
            catch (FlowException ex) { errors.Add($"'{owner}': {ex.Message}"); return; }

            foreach (var key in ConditionEvaluator.ReferencedKeys(cond).Distinct())
            {
                if (!byKey.ContainsKey(key)) { errors.Add($"'{owner}' depends on unknown question '{key}'."); continue; }
                if (ownerIndex is { } oi && orderOf[key] >= oi)
                    errors.Add($"'{owner}' depends on '{key}', which is not asked before it. Conditions may only use earlier answers.");
            }
            foreach (var (key, value) in ConditionEvaluator.ComparedValues(cond))
            {
                if (byKey.TryGetValue(key, out var target) && target.Options is { Count: > 0 } opts &&
                    !opts.Contains(value, StringComparer.OrdinalIgnoreCase))
                    errors.Add($"'{owner}' compares '{key}' with '{value}', which is not one of its options, so it can never match.");
            }
        }

        foreach (var q in flow.Questions.Where(q => !string.IsNullOrWhiteSpace(q.Key)))
            CheckCondition(q.Key, q.ShowIf, orderOf.GetValueOrDefault(q.Key));

        var contentKeys = new HashSet<string>();
        foreach (var c in flow.Content)
        {
            if (string.IsNullOrWhiteSpace(c.Key) || !contentKeys.Add(c.Key)) errors.Add($"Content card key '{c.Key}' is empty or duplicated.");
            CheckCondition($"content:{c.Key}", c.ShowIf, null);
        }
        return errors;
    }

    /// <summary>Plays a flow with a set of answers, for the admin preview.</summary>
    public static SimulationResult Simulate(FlowDefinition flow, IReadOnlyDictionary<string, JsonNode?> proposed)
    {
        var given = new Dictionary<string, JsonNode?>();
        var path = new List<SimulatedStep>();
        while (true)
        {
            var next = Next(flow, given);
            if (next is null)
                return new SimulationResult(path, null, true, VisibleContent(flow, given).Select(c => c.Key).ToList());
            if (!proposed.TryGetValue(next.Key, out var answer))
                return new SimulationResult(path, next, false, VisibleContent(flow, given).Select(c => c.Key).ToList());
            var error = ValidateAnswer(next, answer);
            path.Add(new SimulatedStep(next.Key, next.Text, answer?.DeepClone(), error));
            if (error is not null)
                return new SimulationResult(path, next, false, VisibleContent(flow, given).Select(c => c.Key).ToList());
            given[next.Key] = answer;
        }
    }
}

public sealed record SimulatedStep(string Key, string Text, JsonNode? Answer, string? Error);

public sealed record SimulationResult(List<SimulatedStep> Path, FlowQuestion? Next, bool Complete, List<string> VisibleContent);
