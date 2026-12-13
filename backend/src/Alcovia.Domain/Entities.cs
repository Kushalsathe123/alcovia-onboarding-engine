namespace Alcovia.Domain;

// All DateTime values are UTC. IST is applied only when scheduling and displaying.

public class Student
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string? Phone { get; set; }
    public Guid? CroId { get; set; }
    public AdminUser? Cro { get; set; }
    public Parent? Parent { get; set; }

    public Stage Stage { get; set; }
    public DateTime StageEnteredAt { get; set; }
    public TriggerSource Source { get; set; }

    public bool AutomationPaused { get; set; }
    public string? PauseReason { get; set; }
    public DateTime? EscalatedAt { get; set; }
    public string? EscalationReason { get; set; }

    /// <summary>Bumped whenever a reminder ladder (re)starts. Part of every job and message dedupe key.</summary>
    public int ReminderCycle { get; set; }

    public Guid? FlowId { get; set; }

    // Filled by the parent form
    public DateOnly? DateOfBirth { get; set; }
    public string? School { get; set; }
    public string? Grade { get; set; }
    public string? City { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime? FormCompletedAt { get; set; }
    public DateTime? FirstLoginAt { get; set; }
    public DateTime? ActivatedAt { get; set; }

    /// <summary>Optimistic concurrency token, bumped on every save.</summary>
    public int Version { get; set; }
}

public class Parent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StudentId { get; set; }
    public string Name { get; set; } = "";
    public string Phone { get; set; } = "";
    public string Email { get; set; } = "";
    public ContactStatus PhoneStatus { get; set; } = ContactStatus.Ok;
    public ContactStatus EmailStatus { get; set; } = ContactStatus.Ok;
}

public class AdminUser
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public AdminRole Role { get; set; }
    public string? Phone { get; set; }
    public bool Active { get; set; } = true;
}

public class EnrollmentTrigger
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public TriggerSource Source { get; set; }
    /// <summary>Razorpay payment id, or the admin's Idempotency-Key for trials. UNIQUE with Source.</summary>
    public string ExternalRef { get; set; } = "";
    public Guid StudentId { get; set; }
    public string PayloadJson { get; set; } = "{}";
    public bool StartedOnboarding { get; set; }
    public DateTime ReceivedAt { get; set; }
}

public class StageEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StudentId { get; set; }
    public Stage? FromStage { get; set; }
    public Stage ToStage { get; set; }
    public string Reason { get; set; } = "";
    public string Actor { get; set; } = "system";
    public DateTime OccurredAt { get; set; }
}

public class AuditEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StudentId { get; set; }
    public string Actor { get; set; } = "system";
    public string Action { get; set; } = "";
    public string? Detail { get; set; }
    public DateTime At { get; set; }
}

public class AccessLink
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StudentId { get; set; }
    public LinkPurpose Purpose { get; set; }
    /// <summary>SHA-256 of the raw token. Lookups use this. UNIQUE.</summary>
    public string TokenHash { get; set; } = "";
    /// <summary>Raw token encrypted with ASP.NET Data Protection, so reminders can resend the same link.</summary>
    public string ProtectedToken { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? UsedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public DateTime? FirstClickedAt { get; set; }
    public int ClickCount { get; set; }
}

public class Job
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StudentId { get; set; }
    public Student? Student { get; set; }
    public JobType Type { get; set; }
    public Stage Stage { get; set; }
    public int Cycle { get; set; }
    public int ReminderNumber { get; set; }
    /// <summary>UNIQUE. e.g. "{student}:AwaitingParentForm:c1:r3".</summary>
    public string DedupeKey { get; set; } = "";
    public DateTime RunAt { get; set; }
    public JobStatus Status { get; set; } = JobStatus.Pending;
    public int Attempts { get; set; }
    public DateTime? LockedUntil { get; set; }
    public string? LastError { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
}

public class Notification
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StudentId { get; set; }
    public Student? Student { get; set; }
    public Recipient Recipient { get; set; }
    public Channel Channel { get; set; }
    public string ToAddress { get; set; } = "";
    public string TemplateKey { get; set; } = "";
    public string? Subject { get; set; }
    public string Body { get; set; } = "";
    /// <summary>Key without the channel; fallbacks reuse it with the next channel.</summary>
    public string DedupeBase { get; set; } = "";
    /// <summary>UNIQUE. DedupeBase + recipient + channel.</summary>
    public string DedupeKey { get; set; } = "";
    public NotificationStatus Status { get; set; } = NotificationStatus.Queued;
    public int Attempts { get; set; }
    public DateTime NextAttemptAt { get; set; }
    public DateTime? LockedUntil { get; set; }
    public string? LastError { get; set; }
    public string? ProviderMessageId { get; set; }
    public Guid? FallbackOfId { get; set; }
    /// <summary>Admin override: sent even while automation is paused.</summary>
    public bool IsOverride { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? SentAt { get; set; }
    public DateTime? DeliveredAt { get; set; }
    public List<NotificationAttempt> AttemptLog { get; set; } = new();
}

public class NotificationAttempt
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid NotificationId { get; set; }
    public int AttemptNo { get; set; }
    public DateTime At { get; set; }
    public string Outcome { get; set; } = "";   // sent | delivered | transient_error | permanent_error | deferred_quiet_hours
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
}

public class Setting
{
    public string Key { get; set; } = "";
    public string ValueJson { get; set; } = "{}";
    public int Version { get; set; }
    public string? UpdatedBy { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public class MessageTemplate
{
    public string Key { get; set; } = "";
    public string Description { get; set; } = "";
    public string? Subject { get; set; }
    public string Body { get; set; } = "";
    public int Version { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public class OnboardingFlow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>0 for the draft; 1, 2, 3... for published versions.</summary>
    public int Version { get; set; }
    public FlowStatus Status { get; set; }
    public string DefinitionJson { get; set; } = "{}";
    public int EditVersion { get; set; }
    public DateTime? PublishedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public class OnboardingAnswer
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StudentId { get; set; }
    public string QuestionKey { get; set; } = "";
    public string ValueJson { get; set; } = "null";
    public DateTime AnsweredAt { get; set; }
}

public class AppLogin
{
    public Guid StudentId { get; set; }
    public DateTime FirstLoginAt { get; set; }
    public string DeviceId { get; set; } = "";
    public string AppVersion { get; set; } = "";
    public DateTime LastSeenAt { get; set; }
}

public class DailyLog
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StudentId { get; set; }
    /// <summary>IST calendar date. UNIQUE with StudentId.</summary>
    public DateOnly LogDate { get; set; }
    public int Minutes { get; set; }
    public string Subjects { get; set; } = "";
    public string? Notes { get; set; }
    public DateTime SubmittedAt { get; set; }
}

public class Session
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StudentId { get; set; }
    public SessionKind Kind { get; set; }
    public string Title { get; set; } = "";
    public DateTime ScheduledAt { get; set; }
    public SessionStatus Status { get; set; } = SessionStatus.Scheduled;
}

public class SystemClock
{
    public int Id { get; set; } = 1;
    public long OffsetSeconds { get; set; }
}

public class IdempotencyRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Scope { get; set; } = "";
    public string Key { get; set; } = "";
    public int StatusCode { get; set; }
    public string ResponseJson { get; set; } = "null";
    public DateTime CreatedAt { get; set; }
}
