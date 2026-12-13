using Alcovia.Domain;

namespace Alcovia.Api.Controllers;

public record PageResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);

public record NotificationDto(
    Guid Id, Guid StudentId, string? StudentName, Recipient Recipient, Channel Channel, string ToAddress,
    string TemplateKey, string? Subject, string Body, NotificationStatus Status, int Attempts,
    DateTime NextAttemptAt, string? LastError, string? ProviderMessageId, Guid? FallbackOfId, bool IsOverride,
    DateTime CreatedAt, DateTime? SentAt, DateTime? DeliveredAt, IReadOnlyList<AttemptDto>? AttemptLog)
{
    public static NotificationDto From(Notification n, string? studentName = null, bool withAttempts = false) => new(
        n.Id, n.StudentId, studentName ?? n.Student?.Name, n.Recipient, n.Channel, n.ToAddress, n.TemplateKey, n.Subject, n.Body,
        n.Status, n.Attempts, n.NextAttemptAt, n.LastError, n.ProviderMessageId, n.FallbackOfId, n.IsOverride,
        n.CreatedAt, n.SentAt, n.DeliveredAt,
        withAttempts ? n.AttemptLog.OrderBy(a => a.At).Select(AttemptDto.From).ToList() : null);
}

public record AttemptDto(int AttemptNo, DateTime At, string Outcome, string? ErrorCode, string? ErrorMessage)
{
    public static AttemptDto From(NotificationAttempt a) => new(a.AttemptNo, a.At, a.Outcome, a.ErrorCode, a.ErrorMessage);
}

public record StudentRowDto(
    Guid Id, string Name, Stage Stage, DateTime StageEnteredAt, double HoursInStage, bool Stuck,
    bool Paused, bool Escalated, string? EscalationReason, TriggerSource Source, string? CroName,
    string? ParentName, string? ParentPhone, ContactStatus? PhoneStatus, ContactStatus? EmailStatus,
    DateTime? NextActionAt, string? NextAction, DateTime? LastMessageAt, DateTime CreatedAt);

public record ParentDto(Guid Id, string Name, string Phone, string Email, ContactStatus PhoneStatus, ContactStatus EmailStatus);

public record JobDto(Guid Id, JobType Type, int ReminderNumber, Stage Stage, int Cycle, DateTime RunAt, JobStatus Status, int Attempts, string? LastError)
{
    public static JobDto From(Job j) => new(j.Id, j.Type, j.ReminderNumber, j.Stage, j.Cycle, j.RunAt, j.Status, j.Attempts, j.LastError);
}

public record StudentDetailDto(
    Guid Id, string Name, string? Phone, Stage Stage, DateTime StageEnteredAt, double HoursInStage, TriggerSource Source,
    bool Paused, string? PauseReason, DateTime? EscalatedAt, string? EscalationReason, int ReminderCycle,
    Guid? CroId, string? CroName, ParentDto? Parent, string? School, string? Grade, string? City, DateOnly? DateOfBirth,
    DateTime CreatedAt, DateTime? FormCompletedAt, DateTime? FirstLoginAt, DateTime? ActivatedAt,
    IReadOnlyList<JobDto> UpcomingJobs, int RemindersSentThisStage, AppLinkInfo? AppLink);

public record AppLinkInfo(DateTime? FirstClickedAt, int ClickCount, DateTime ExpiresAt);

public record TimelineItem(DateTime At, string Kind, string Title, string? Detail, string? Status, Guid? NotificationId);

public record NeedsAttentionItem(string Type, Guid StudentId, string StudentName, Stage Stage, string Detail, DateTime At, string SuggestedFix, Guid? NotificationId);
