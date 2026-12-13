using System.Security.Cryptography;
using Alcovia.Domain;
using Alcovia.Domain.Onboarding;
using Alcovia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Alcovia.Infrastructure.Services;

public static class Passwords
{
    // PBKDF2-SHA256, 100k iterations: format "pbkdf2$<iterations>$<salt b64>$<hash b64>"
    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, 100_000, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2$100000${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool Verify(string password, string stored)
    {
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2") return false;
        var iterations = int.Parse(parts[1]);
        var salt = Convert.FromBase64String(parts[2]);
        var expected = Convert.FromBase64String(parts[3]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}

/// <summary>Idempotent: safe to run on every startup. Only adds what is missing.</summary>
public static class Seeder
{
    public static async Task SeedAsync(AppDbContext db, IClock clock)
    {
        var now = clock.UtcNow;

        if (!await db.AdminUsers.AnyAsync())
        {
            db.AdminUsers.AddRange(
                new AdminUser { Name = "Ops Admin", Email = "admin@alcovia.test", PasswordHash = Passwords.Hash("admin123"), Role = AdminRole.Admin },
                new AdminUser { Name = "Priya Sharma", Email = "priya.cro@alcovia.test", PasswordHash = Passwords.Hash("cro123"), Role = AdminRole.Cro, Phone = "+919800000001" },
                new AdminUser { Name = "Rahul Mehta", Email = "rahul.cro@alcovia.test", PasswordHash = Passwords.Hash("cro123"), Role = AdminRole.Cro, Phone = "+919800000002" });
        }

        var existingTemplates = await db.MessageTemplates.Select(t => t.Key).ToListAsync();
        foreach (var t in DefaultTemplates.Where(t => !existingTemplates.Contains(t.Key)))
        {
            t.UpdatedAt = now;
            t.Version = 1;
            db.MessageTemplates.Add(t);
        }

        if (!await db.OnboardingFlows.AnyAsync())
        {
            var json = DefaultFlow().ToJson();
            db.OnboardingFlows.Add(new OnboardingFlow { Version = 1, Status = FlowStatus.Published, DefinitionJson = json, PublishedAt = now, UpdatedAt = now, EditVersion = 1 });
            db.OnboardingFlows.Add(new OnboardingFlow { Version = 0, Status = FlowStatus.Draft, DefinitionJson = json, UpdatedAt = now, EditVersion = 1 });
        }

        if (!await db.SystemClocks.AnyAsync()) db.SystemClocks.Add(new SystemClock { Id = 1, OffsetSeconds = 0 });

        await db.SaveChangesAsync();
    }

    public static List<MessageTemplate> DefaultTemplates => new()
    {
        T("parent_form_link", "Stage 2: first message to the parent with the onboarding form link",
            "Welcome to Alcovia, {{parent_name}}",
            "Hi {{parent_name}}, welcome to Alcovia! Please complete {{student_first_name}}'s onboarding form (about 3 minutes): {{link}}\nYour counsellor is {{cro_name}}."),
        T("parent_form_reminder", "Stage 3: reminder while the form is not completed",
            "Reminder: {{student_first_name}}'s onboarding form",
            "Hi {{parent_name}}, a quick reminder ({{reminder_number}}/{{max_reminders}}) to complete {{student_first_name}}'s onboarding form. It takes about 3 minutes: {{link}}"),
        T("cro_new_student", "Stage 2: CRO alert for a new student",
            "New student in onboarding: {{student_name}}",
            "{{student_name}} entered onboarding ({{source}}). Parent: {{parent_name}}, {{parent_phone}}, {{parent_email}}. The form link has been sent."),
        T("cro_reminder_sent", "Stages 3-4: CRO copy of each reminder",
            "Reminder {{reminder_number}} sent to {{parent_name}}",
            "{{student_name}} is still {{stage}} after {{hours_waiting}} h. Reminder {{reminder_number}}/{{max_reminders}} was sent to {{parent_name}} ({{parent_phone}})."),
        T("cro_call_parent", "Stages 3-4: CRO asked to call at the configured reminder",
            "Please call {{parent_name}} today",
            "{{student_name}} is still {{stage}} after {{hours_waiting}} h and {{reminder_number}} reminders. Please call {{parent_name}} on {{parent_phone}} today."),
        T("cro_escalation", "Stages 3-4: escalation after the last reminder",
            "Escalated: {{student_name}}",
            "{{student_name}} has been escalated. {{reason}} Days in this stage: {{days_in_stage}}. Parent: {{parent_name}}, {{parent_phone}}, {{parent_email}}. Automated reminders have stopped."),
        T("cro_form_completed", "Stage 4: CRO told the form is done",
            "Form completed: {{student_name}}",
            "{{parent_name}} completed {{student_name}}'s onboarding form. The app link has been sent."),
        T("cro_manual_alert", "Admin override: manual CRO alert",
            "Action needed: {{student_name}}",
            "An admin asked you to follow up on {{student_name}} (stage: {{stage}}). Parent: {{parent_name}}, {{parent_phone}}."),
        T("app_link", "Stage 4: app download link to the parent",
            "Download the Alcovia app for {{student_first_name}}",
            "Thanks {{parent_name}}! Download the Alcovia app for {{student_first_name}}: {{link}}\nLog in with {{otp_hint}}."),
        T("app_link_student", "Stage 4: app download link to the student",
            null,
            "Hi {{student_first_name}}, welcome to Alcovia! Download the app and log in with your mobile number: {{link}}"),
        T("app_link_reminder", "Stage 4: reminder until the first login",
            "Reminder: set up the Alcovia app",
            "Hi {{parent_name}}, {{student_first_name}} hasn't logged into the Alcovia app yet ({{reminder_number}}/{{max_reminders}}). Download: {{link}}"),
        T("app_link_reminder_student", "Stage 4: reminder to the student",
            null,
            "Hi {{student_first_name}}, your Alcovia app is waiting! Download and log in: {{link}}"),
        T("daily_log_student", "Stage 6: daily log not submitted",
            null,
            "Hi {{student_first_name}}, you haven't logged today's study yet ({{date}}). It takes 1 minute in the Alcovia app."),
        T("daily_log_parent", "Stage 6: parent nudge after a missed day",
            "{{student_first_name}} missed a daily log",
            "Hi {{parent_name}}, {{student_first_name}} didn't log their study for {{date}}. A gentle nudge helps keep the streak going."),
        T("cro_engagement_escalation", "Stage 6: repeated inactivity escalated to the CRO",
            "Inactive: {{student_name}}",
            "{{student_name}}: {{reason}} Last log: {{last_log}}. Parent: {{parent_name}}, {{parent_phone}}."),
        T("session_reminder_student", "Stage 6: upcoming class or mentor session",
            null,
            "Hi {{student_first_name}}, your {{session_kind}} \"{{session_title}}\" starts at {{session_time}}. See you there!"),
        T("session_reminder_parent", "Stage 6: parent told about an upcoming session",
            "Upcoming {{session_kind}} for {{student_first_name}}",
            "Hi {{parent_name}}, {{student_first_name}} has a {{session_kind}} \"{{session_title}}\" at {{session_time}}."),
        T("session_missed_student", "Stage 6: session missed",
            null,
            "Hi {{student_first_name}}, we missed you at your {{session_kind}} \"{{session_title}}\" ({{session_time}}). Reply to reschedule with {{cro_name}}."),
        T("session_missed_parent", "Stage 6: parent told a session was missed",
            "{{student_first_name}} missed a {{session_kind}}",
            "Hi {{parent_name}}, {{student_first_name}} missed the {{session_kind}} \"{{session_title}}\" at {{session_time}}. {{cro_name}} will help reschedule."),
        T("cro_session_missed", "Stage 6: CRO told a session was missed",
            "Missed {{session_kind}}: {{student_name}}",
            "{{student_name}} missed the {{session_kind}} \"{{session_title}}\" at {{session_time}}. Parent: {{parent_name}}, {{parent_phone}}. Please reschedule.")
    };

    private static MessageTemplate T(string key, string description, string? subject, string body) =>
        new() { Key = key, Description = description, Subject = subject, Body = body };

    public static FlowDefinition DefaultFlow()
    {
        static System.Text.Json.Nodes.JsonNode? C(string json) => System.Text.Json.Nodes.JsonNode.Parse(json);
        return new FlowDefinition
        {
            Questions =
            {
                new FlowQuestion { Key = "grade", Order = 10, Type = "single", Text = "Which grade are you in?", Options = new() { "8", "9", "10", "11", "12" } },
                new FlowQuestion { Key = "competitive_exam", Order = 20, Type = "single", Text = "Are you preparing for a competitive exam?", Options = new() { "yes", "no" } },
                new FlowQuestion { Key = "which_exam", Order = 30, Type = "single", Text = "Which exam are you preparing for?", Options = new() { "JEE", "NEET", "CUET", "Other" },
                    ShowIf = C("""{"eq":["competitive_exam","yes"]}""") },
                new FlowQuestion { Key = "exam_hours", Order = 40, Type = "number", Text = "How many hours a day do you spend on exam prep?",
                    ShowIf = C("""{"eq":["competitive_exam","yes"]}""") },
                new FlowQuestion { Key = "coaching", Order = 45, Type = "single", Text = "Do you attend a coaching institute?", Options = new() { "yes", "no" },
                    ShowIf = C("""{"all":[{"eq":["competitive_exam","yes"]},{"in":["which_exam",["JEE","NEET"]]}]}""") },
                new FlowQuestion { Key = "favourite_subjects", Order = 50, Type = "multi", Text = "Which subjects do you enjoy most?",
                    Options = new() { "Maths", "Science", "English", "Social Studies", "Computers", "Arts" } },
                new FlowQuestion { Key = "business_idea", Order = 60, Type = "single", Text = "Do you already have an idea for a business?", Options = new() { "yes", "no", "not sure" },
                    ShowIf = C("""{"in":["grade",["10","11","12"]]}""") },
                new FlowQuestion { Key = "business_idea_text", Order = 70, Type = "text", Text = "Tell us about your idea in one or two lines.",
                    ShowIf = C("""{"eq":["business_idea","yes"]}""") },
                new FlowQuestion { Key = "study_goal_hours", Order = 80, Type = "number", Text = "How many hours a day do you want to study at home?" }
            },
            Content =
            {
                new FlowContent { Key = "exam_planner_card", Title = "Exam planner", Body = "We'll build your weekly exam-prep plan with your mentor.",
                    ShowIf = C("""{"eq":["competitive_exam","yes"]}""") },
                new FlowContent { Key = "explore_careers_card", Title = "Explore careers", Body = "Not preparing for an exam? Great time to explore what you love.",
                    ShowIf = C("""{"eq":["competitive_exam","no"]}""") },
                new FlowContent { Key = "founder_track_card", Title = "Founder track", Body = "You'll meet a mentor to shape your business idea.",
                    ShowIf = C("""{"eq":["business_idea","yes"]}""") }
            }
        };
    }
}
