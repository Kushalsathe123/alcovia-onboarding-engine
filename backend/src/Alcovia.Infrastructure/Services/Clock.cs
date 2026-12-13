using Alcovia.Domain;
using Alcovia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Alcovia.Infrastructure.Services;

/// <summary>The only source of "now" in the system. Nothing calls DateTime.UtcNow directly.</summary>
public interface IClock
{
    DateTime UtcNow { get; }
}

/// <summary>
/// Real UTC plus a persisted offset (always 0 in production). The offset lives in the DB, so time
/// travel survives a restart and every worker sees the same "now".
/// </summary>
public sealed class SimulatedClock : IClock
{
    private long _offsetTicks;

    public DateTime UtcNow => DateTime.UtcNow.AddTicks(Interlocked.Read(ref _offsetTicks));

    public TimeSpan Offset => TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks));

    public async Task LoadAsync(AppDbContext db)
    {
        var row = await db.SystemClocks.FindAsync(1);
        Interlocked.Exchange(ref _offsetTicks, TimeSpan.FromSeconds(row?.OffsetSeconds ?? 0).Ticks);
    }

    public async Task SetOffsetAsync(AppDbContext db, TimeSpan offset)
    {
        if (offset < TimeSpan.Zero) throw new AppException(422, "Time can't go backwards", "The demo clock only moves forward, so no scheduled job runs twice.");
        var row = await db.SystemClocks.FindAsync(1);
        if (row is null) db.SystemClocks.Add(row = new SystemClock { Id = 1 });
        row.OffsetSeconds = (long)offset.TotalSeconds;
        await db.SaveChangesAsync();
        Interlocked.Exchange(ref _offsetTicks, TimeSpan.FromSeconds(row.OffsetSeconds).Ticks);
    }
}

/// <summary>Wakes every worker immediately (after a clock jump or a new enrollment) instead of waiting for the next poll.</summary>
public sealed class WorkerSignal
{
    private TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Pulse()
    {
        var previous = Interlocked.Exchange(ref _tcs, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        previous.TrySetResult();
    }

    public async Task WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        var waitFor = Volatile.Read(ref _tcs).Task;
        try { await Task.WhenAny(waitFor, Task.Delay(timeout, ct)); }
        catch (OperationCanceledException) { }
    }
}

/// <summary>An error with an HTTP status, rendered as RFC 7807 problem details by the API.</summary>
public sealed class AppException(int status, string title, string? detail = null) : Exception(detail ?? title)
{
    public int Status { get; } = status;
    public string Title { get; } = title;
    public string? Detail { get; } = detail;
}
