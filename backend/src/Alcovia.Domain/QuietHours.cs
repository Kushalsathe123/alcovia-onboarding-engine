namespace Alcovia.Domain;

/// <summary>
/// Sending window in a fixed time zone (IST by default). Works the same whatever zone the server runs in,
/// because every input and output is UTC and the zone is explicit.
/// Window is [Start, End): 08:00 is allowed, 20:00 is not.
/// </summary>
public sealed class QuietHoursWindow
{
    public TimeZoneInfo Zone { get; }
    public TimeOnly Start { get; }
    public TimeOnly End { get; }

    public QuietHoursWindow(TimeZoneInfo zone, TimeOnly start, TimeOnly end)
    {
        if (end <= start) throw new ArgumentException("Quiet-hours window must start before it ends on the same day.");
        Zone = zone;
        Start = start;
        End = end;
    }

    public static QuietHoursWindow Create(string timeZoneId, string start, string end) =>
        new(ResolveZone(timeZoneId), TimeOnly.Parse(start), TimeOnly.Parse(end));

    public DateTime ToLocal(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zone);

    public DateOnly LocalDate(DateTime utc) => DateOnly.FromDateTime(ToLocal(utc));

    public DateTime LocalToUtc(DateOnly date, TimeOnly time) =>
        TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(time, DateTimeKind.Unspecified), Zone);

    public bool IsAllowed(DateTime utc)
    {
        var t = TimeOnly.FromDateTime(ToLocal(utc));
        return t >= Start && t < End;
    }

    /// <summary>
    /// The earliest moment at or after <paramref name="utc"/> that is inside the window.
    /// Before 08:00 -> 08:00 the same day. At or after 20:00 -> 08:00 the next day. Never skipped.
    /// </summary>
    public DateTime NextAllowedUtc(DateTime utc)
    {
        utc = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        var local = ToLocal(utc);
        var t = TimeOnly.FromDateTime(local);
        if (t >= Start && t < End) return utc;

        var date = DateOnly.FromDateTime(local);
        if (t >= End) date = date.AddDays(1);
        return LocalToUtc(date, Start);
    }

    /// <summary>
    /// NextAllowedUtc plus a deterministic 0..jitterMinutes spread when the time had to move,
    /// so thousands of deferred messages don't all hit providers at exactly 08:00:00.
    /// </summary>
    public DateTime Defer(DateTime desiredUtc, int jitterMinutes, string seed)
    {
        var allowed = NextAllowedUtc(desiredUtc);
        if (allowed == DateTime.SpecifyKind(desiredUtc, DateTimeKind.Utc) || jitterMinutes <= 0) return allowed;
        var seconds = Fnv1a(seed) % (uint)(jitterMinutes * 60);
        return allowed.AddSeconds(seconds);
    }

    public static TimeZoneInfo ResolveZone(string id)
    {
        foreach (var candidate in new[] { id, "Asia/Kolkata", "India Standard Time" })
        {
            if (TimeZoneInfo.TryFindSystemTimeZoneById(candidate, out var tz)) return tz;
        }
        // Last resort for minimal containers without tzdata. IST has no DST, so a fixed offset is exact.
        return TimeZoneInfo.CreateCustomTimeZone("IST", TimeSpan.FromMinutes(330), "India Standard Time", "IST");
    }

    /// <summary>Stable across processes, unlike string.GetHashCode().</summary>
    public static uint Fnv1a(string s)
    {
        uint hash = 2166136261;
        foreach (var c in s)
        {
            hash ^= c;
            hash *= 16777619;
        }
        return hash;
    }
}
