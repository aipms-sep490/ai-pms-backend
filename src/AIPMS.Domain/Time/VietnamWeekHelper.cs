using System;

namespace AIPMS.Domain.Time;

public static class VietnamWeekHelper
{
    public static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    /// <summary>
    /// Returns the ISO Monday (start of week) in Vietnam timezone (UTC+7) for the given UTC timestamp.
    /// </summary>
    public static DateOnly GetMonday(DateTime utcNow)
    {
        var utc = utcNow.Kind == DateTimeKind.Local ? utcNow.ToUniversalTime() : utcNow;
        var vnDate = utc.Add(VietnamOffset).Date;
        var diff = ((int)vnDate.DayOfWeek - (int)DayOfWeek.Monday + 7) % 7;
        return DateOnly.FromDateTime(vnDate.AddDays(-diff));
    }

    /// <summary>
    /// Normalizes any calendar date to the ISO Monday of its week.
    /// </summary>
    public static DateOnly NormalizeToMonday(DateOnly date)
    {
        var diff = ((int)date.DayOfWeek - (int)DayOfWeek.Monday + 7) % 7;
        return date.AddDays(-diff);
    }
}
