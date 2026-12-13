using Alcovia.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Alcovia.Infrastructure.Data;

/// <summary>
/// Provider-neutral model: no SQLite- or Postgres-specific column types, raw SQL or functions.
/// Enums are stored as strings, timestamps as UTC, JSON as text. The same model runs on both providers.
/// </summary>
public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Student> Students => Set<Student>();
    public DbSet<Parent> Parents => Set<Parent>();
    public DbSet<AdminUser> AdminUsers => Set<AdminUser>();
    public DbSet<EnrollmentTrigger> EnrollmentTriggers => Set<EnrollmentTrigger>();
    public DbSet<StageEvent> StageEvents => Set<StageEvent>();
    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();
    public DbSet<AccessLink> AccessLinks => Set<AccessLink>();
    public DbSet<Job> Jobs => Set<Job>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<NotificationAttempt> NotificationAttempts => Set<NotificationAttempt>();
    public DbSet<Setting> Settings => Set<Setting>();
    public DbSet<MessageTemplate> MessageTemplates => Set<MessageTemplate>();
    public DbSet<OnboardingFlow> OnboardingFlows => Set<OnboardingFlow>();
    public DbSet<OnboardingAnswer> OnboardingAnswers => Set<OnboardingAnswer>();
    public DbSet<AppLogin> AppLogins => Set<AppLogin>();
    public DbSet<DailyLog> DailyLogs => Set<DailyLog>();
    public DbSet<Session> Sessions => Set<Session>();
    public DbSet<SystemClock> SystemClocks => Set<SystemClock>();
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();

    protected override void ConfigureConventions(ModelConfigurationBuilder c)
    {
        c.Properties<Enum>().HaveConversion<string>().HaveMaxLength(40);
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Student>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.Version).IsConcurrencyToken();
            e.HasOne(x => x.Cro).WithMany().HasForeignKey(x => x.CroId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.Parent).WithOne().HasForeignKey<Parent>(p => p.StudentId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.Stage, x.StageEnteredAt });
        });
        b.Entity<Parent>(e =>
        {
            e.HasIndex(x => x.Phone);
        });
        b.Entity<AdminUser>(e => e.HasIndex(x => x.Email).IsUnique());

        // Idempotency: one payment id / trial key can start onboarding exactly once.
        b.Entity<EnrollmentTrigger>(e => e.HasIndex(x => new { x.Source, x.ExternalRef }).IsUnique());

        b.Entity<StageEvent>(e => e.HasIndex(x => new { x.StudentId, x.OccurredAt }));
        b.Entity<AuditEntry>(e => e.HasIndex(x => new { x.StudentId, x.At }));

        b.Entity<AccessLink>(e =>
        {
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => new { x.StudentId, x.Purpose });
        });

        b.Entity<Job>(e =>
        {
            e.HasIndex(x => x.DedupeKey).IsUnique();
            e.HasIndex(x => new { x.Status, x.RunAt });
            e.HasOne(x => x.Student).WithMany().HasForeignKey(x => x.StudentId);
        });

        b.Entity<Notification>(e =>
        {
            e.HasIndex(x => x.DedupeKey).IsUnique();
            e.HasIndex(x => new { x.Status, x.NextAttemptAt });
            e.HasIndex(x => new { x.StudentId, x.CreatedAt });
            e.HasOne(x => x.Student).WithMany().HasForeignKey(x => x.StudentId);
            e.HasMany(x => x.AttemptLog).WithOne().HasForeignKey(a => a.NotificationId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Setting>(e => e.HasKey(x => x.Key));
        b.Entity<MessageTemplate>(e => e.HasKey(x => x.Key));
        b.Entity<OnboardingFlow>(e => e.HasIndex(x => new { x.Status, x.Version }));
        b.Entity<OnboardingAnswer>(e => e.HasIndex(x => new { x.StudentId, x.QuestionKey }).IsUnique());
        b.Entity<AppLogin>(e => e.HasKey(x => x.StudentId));
        b.Entity<DailyLog>(e => e.HasIndex(x => new { x.StudentId, x.LogDate }).IsUnique());
        b.Entity<Session>(e => e.HasIndex(x => new { x.StudentId, x.ScheduledAt }));
        b.Entity<SystemClock>(e => e.HasKey(x => x.Id));
        b.Entity<IdempotencyRecord>(e => e.HasIndex(x => new { x.Scope, x.Key }).IsUnique());

        ApplyUtcConverters(b);
    }

    /// <summary>
    /// Every DateTime is written and read back as UTC. SQLite stores text with no kind, and Npgsql
    /// requires Kind=Utc for timestamptz, so this makes both behave the same.
    /// </summary>
    private static void ApplyUtcConverters(ModelBuilder b)
    {
        var utc = new ValueConverter<DateTime, DateTime>(
            v => v.Kind == DateTimeKind.Utc ? v : v.Kind == DateTimeKind.Local ? v.ToUniversalTime() : DateTime.SpecifyKind(v, DateTimeKind.Utc),
            v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
        var utcNullable = new ValueConverter<DateTime?, DateTime?>(
            v => v == null ? v : v.Value.Kind == DateTimeKind.Utc ? v : v.Value.Kind == DateTimeKind.Local ? v.Value.ToUniversalTime() : DateTime.SpecifyKind(v.Value, DateTimeKind.Utc),
            v => v == null ? v : DateTime.SpecifyKind(v.Value, DateTimeKind.Utc));

        foreach (var entity in b.Model.GetEntityTypes())
        foreach (var prop in entity.GetProperties())
        {
            if (prop.ClrType == typeof(DateTime)) prop.SetValueConverter(utc);
            else if (prop.ClrType == typeof(DateTime?)) prop.SetValueConverter(utcNullable);
        }
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        BumpVersions();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken ct = default)
    {
        BumpVersions();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, ct);
    }

    private void BumpVersions()
    {
        foreach (var entry in ChangeTracker.Entries<Student>())
            if (entry.State == EntityState.Modified) entry.Entity.Version++;
    }
}
