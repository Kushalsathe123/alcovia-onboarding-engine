using System.Text.Json.Nodes;
using Alcovia.Domain;
using Alcovia.Domain.Onboarding;
using Alcovia.Infrastructure.Services;
using Xunit;

namespace Alcovia.Tests;

public class QuietHoursTests
{
    private static readonly QuietHoursWindow Ist = QuietHoursWindow.Create("Asia/Kolkata", "08:00", "20:00");

    // IST = UTC+5:30
    private static DateTime Utc(int day, int h, int m) => new(2026, 12, day, h, m, 0, DateTimeKind.Utc);

    [Fact]
    public void Inside_window_is_unchanged()
    {
        var t = Utc(14, 6, 0);   // 11:30 IST
        Assert.True(Ist.IsAllowed(t));
        Assert.Equal(t, Ist.NextAllowedUtc(t));
    }

    [Fact]
    public void Ten_pm_moves_to_eight_am_next_day()
    {
        var tenPmIst = Utc(14, 16, 30);              // 22:00 IST on the 14th
        var eightAmNext = Utc(15, 2, 30);            // 08:00 IST on the 15th
        Assert.False(Ist.IsAllowed(tenPmIst));
        Assert.Equal(eightAmNext, Ist.NextAllowedUtc(tenPmIst));
    }

    [Fact]
    public void Early_morning_moves_to_eight_am_same_day()
    {
        var sixAmIst = Utc(14, 0, 30);               // 06:00 IST
        Assert.Equal(Utc(14, 2, 30), Ist.NextAllowedUtc(sixAmIst));
    }

    [Fact]
    public void Eight_pm_is_excluded_and_eight_am_is_included()
    {
        Assert.False(Ist.IsAllowed(Utc(14, 14, 30)));  // 20:00 IST
        Assert.True(Ist.IsAllowed(Utc(14, 2, 30)));    // 08:00 IST
    }

    [Fact]
    public void Utc_midnight_crossing_uses_the_ist_date()
    {
        // 23:50 UTC on the 14th = 05:20 IST on the 15th -> 08:00 IST on the 15th, not the 16th.
        Assert.Equal(Utc(15, 2, 30), Ist.NextAllowedUtc(Utc(14, 23, 50)));
    }

    [Fact]
    public void Deferral_jitter_is_deterministic_and_bounded()
    {
        var late = Utc(14, 16, 30);
        var a = Ist.Defer(late, 20, "student-1:r3");
        var b = Ist.Defer(late, 20, "student-1:r3");
        Assert.Equal(a, b);
        Assert.InRange(a, Utc(15, 2, 30), Utc(15, 2, 50));
        Assert.Equal(Utc(14, 6, 0), Ist.Defer(Utc(14, 6, 0), 20, "x"));   // no jitter when not deferred
    }
}

public class DecisionEngineTests
{
    private static readonly FlowDefinition Flow = Seeder.DefaultFlow();

    private static Dictionary<string, JsonNode?> A(params (string k, string v)[] pairs) =>
        pairs.ToDictionary(p => p.k, p => (JsonNode?)JsonValue.Create(p.v));

    [Fact]
    public void Default_flow_is_valid() => Assert.Empty(DecisionEngine.Validate(Flow));

    [Fact]
    public void No_exam_never_shows_exam_questions_or_cards()
    {
        var answers = A(("grade", "9"), ("competitive_exam", "no"));
        var seen = new List<string>();
        while (DecisionEngine.Next(Flow, answers) is { } q)
        {
            seen.Add(q.Key);
            answers[q.Key] = q.Type switch
            {
                "number" => JsonValue.Create(2),
                "multi" => new JsonArray("Maths"),
                "text" => JsonValue.Create("idea"),
                _ => JsonValue.Create(q.Options![1])
            };
        }
        Assert.DoesNotContain("which_exam", seen);
        Assert.DoesNotContain("exam_hours", seen);
        Assert.DoesNotContain("coaching", seen);
        Assert.DoesNotContain("business_idea", seen);   // grade 9
        Assert.DoesNotContain(DecisionEngine.VisibleContent(Flow, answers), c => c.Key == "exam_planner_card");
        Assert.False(DecisionEngine.IsAllowed(Flow, "which_exam", answers));
    }

    [Fact]
    public void Exam_yes_branches_into_exam_questions()
    {
        var answers = A(("grade", "11"), ("competitive_exam", "yes"));
        Assert.Equal("which_exam", DecisionEngine.Next(Flow, answers)!.Key);
        answers["which_exam"] = JsonValue.Create("NEET");
        answers["exam_hours"] = JsonValue.Create(3);
        Assert.Equal("coaching", DecisionEngine.Next(Flow, answers)!.Key);
    }

    [Fact]
    public void Changing_an_earlier_answer_drops_answers_that_no_longer_apply()
    {
        var answers = A(("grade", "11"), ("competitive_exam", "no"), ("which_exam", "JEE"));
        Assert.Contains("which_exam", DecisionEngine.AnswersToDrop(Flow, answers));
    }

    [Fact]
    public void Validator_rejects_forward_references_and_impossible_values()
    {
        var bad = new FlowDefinition
        {
            Questions =
            {
                new FlowQuestion { Key = "a", Order = 1, Text = "A?", Type = "single", Options = new() { "yes", "no" }, ShowIf = JsonNode.Parse("""{"eq":["b","yes"]}""") },
                new FlowQuestion { Key = "b", Order = 2, Text = "B?", Type = "single", Options = new() { "yes", "no" }, ShowIf = JsonNode.Parse("""{"eq":["a","maybe"]}""") }
            }
        };
        var errors = DecisionEngine.Validate(bad);
        Assert.Contains(errors, e => e.Contains("not asked before it"));
        Assert.Contains(errors, e => e.Contains("can never match"));
    }

    [Fact]
    public void Answer_validation_rejects_options_not_offered()
    {
        var q = Flow.Questions.First(x => x.Key == "competitive_exam");
        Assert.NotNull(DecisionEngine.ValidateAnswer(q, JsonValue.Create("maybe")));
        Assert.Null(DecisionEngine.ValidateAnswer(q, JsonValue.Create("yes")));
    }
}

public class TemplateTests
{
    [Fact]
    public void Renders_known_and_blanks_unknown_placeholders() =>
        Assert.Equal("Hi Neha, link: ", TemplateRenderer.Render("Hi {{ parent_name }}, link: {{link}}", new Dictionary<string, string> { ["parent_name"] = "Neha" }));
}
