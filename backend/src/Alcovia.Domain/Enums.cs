namespace Alcovia.Domain;

/// <summary>Where a student really is. Pause and escalation are flags beside this, never stages.</summary>
public enum Stage
{
    AwaitingParentForm,
    AwaitingAppLogin,
    InAppOnboarding,
    Active
}

public enum TriggerSource { Razorpay, Trial }

public enum Channel { WhatsApp, Sms, Email }

public enum Recipient { Parent, Student, Cro }

public enum NotificationStatus
{
    Queued,     // waiting for NextAttemptAt
    Sending,    // claimed by the dispatcher, lease in LockedUntil
    Sent,       // provider accepted, no receipt yet
    Delivered,  // provider receipt says delivered
    Failed,     // gave up on this channel; a fallback row may exist
    Dead,       // failed and nothing left to fall back to -> Needs attention
    Cancelled
}

public enum JobStatus { Pending, Running, Done, Cancelled, Failed }

public enum JobType { ParentFormReminder, AppLoginReminder, Escalate }

public enum LinkPurpose { ParentForm, AppDownload }

public enum ContactStatus { Ok, Invalid, Bounced }

public enum AdminRole { Admin, Cro }

public enum SessionKind { Class, Mentor }

public enum SessionStatus { Scheduled, Attended, Missed }

public enum FlowStatus { Draft, Published, Archived }

public static class StageRules
{
    /// <summary>The pipeline only moves forward, one stage at a time.</summary>
    public static bool CanTransition(Stage from, Stage to) => (int)to == (int)from + 1;

    public static bool HasReminderLadder(Stage s) => s is Stage.AwaitingParentForm or Stage.AwaitingAppLogin;

    public static string Describe(Stage s) => s switch
    {
        Stage.AwaitingParentForm => "waiting for the parent form",
        Stage.AwaitingAppLogin => "waiting for the first app login",
        Stage.InAppOnboarding => "in in-app onboarding",
        _ => "active"
    };
}
