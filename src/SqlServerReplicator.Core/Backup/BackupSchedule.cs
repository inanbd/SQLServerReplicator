using System.Globalization;

namespace SqlServerReplicator.Core.Backup;

/// <summary>
/// When a plan makes its backups: full ones on certain days at a set time, and differential ones every few hours in
/// between, counted from that time. The clock is that of the computer the Sync Agent runs on.
/// </summary>
public sealed record BackupSchedule
{
    /// <summary>The hours that divide a day evenly, so backups come at the same times every day.</summary>
    public static readonly IReadOnlyList<int> AllowedHours = [1, 2, 3, 4, 6, 8, 12, 24];

    public IReadOnlyList<DayOfWeek> FullDays { get; init; } = [DayOfWeek.Sunday];
    public TimeOnly Time { get; init; } = new(1, 0);

    /// <summary>Hours between backups; null makes only the full ones.</summary>
    public int? DifferentialHours { get; init; } = 4;

    public string? Problem =>
        FullDays.Count == 0 ? "Choose at least one day for full backups."
        : DifferentialHours is { } hours && !AllowedHours.Contains(hours) ? $"Choose {string.Join(", ", AllowedHours)} hours between differential backups."
        : null;

    /// <summary>The longest time between two full backups.</summary>
    public int DaysBetweenFulls
    {
        get
        {
            var days = FullDays.Distinct().Select(d => (int)d).Order().ToList();
            return days.Count == 0 ? 7 : days.Select((d, i) => (i + 1 < days.Count ? days[i + 1] : days[0] + 7) - d).Max();
        }
    }

    /// <summary>How much work can be lost: everything since the last backup. "4 hours", "7 days".</summary>
    public string LossText => (DifferentialHours ?? DaysBetweenFulls * 24) switch
    {
        1 => "1 hour",
        < 24 and var hours => $"{hours} hours",
        24 => "1 day",
        var hours => $"{hours / 24} days",
    };

    /// <summary>The first backup after <paramref name="after"/>, full or differential.</summary>
    public DateTimeOffset Next(DateTimeOffset after, TimeZoneInfo zone) => Slots(after, zone).First(s => s.Time > after).Time;

    /// <summary>The first full backup after <paramref name="after"/>.</summary>
    public DateTimeOffset NextFull(DateTimeOffset after, TimeZoneInfo zone) => Slots(after, zone).First(s => s.IsFull && s.Time > after).Time;

    /// <summary>
    /// Whether it's time for a full backup: there is none yet, or one was planned since the last one started. So a
    /// computer that was off on Sunday makes it on Monday, not a week later.
    /// </summary>
    public bool IsFullDue(DateTimeOffset? lastFull, DateTimeOffset now, TimeZoneInfo zone) =>
        DifferentialHours is null || lastFull is not { } last || NextFull(last, zone) <= now;

    /// <summary>The planned moments around a time, in order: at least a week back and a week ahead.</summary>
    private IEnumerable<(DateTimeOffset Time, bool IsFull)> Slots(DateTimeOffset around, TimeZoneInfo zone)
    {
        var first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(around, zone).DateTime).AddDays(-1);
        var slots = new List<(DateTimeOffset Time, bool IsFull)>();
        for (var i = 0; i <= 9; i++)
        {
            var day = first.AddDays(i);
            if (DifferentialHours is not { } hours)
            {
                if (FullDays.Contains(day.DayOfWeek))
                {
                    slots.Add((Moment(day.ToDateTime(Time), zone), true));
                }

                continue;
            }

            for (var time = Time.ToTimeSpan(); time < Time.ToTimeSpan() + TimeSpan.FromDays(1); time += TimeSpan.FromHours(hours))
            {
                var isFull = time == Time.ToTimeSpan() && FullDays.Contains(day.DayOfWeek);
                slots.Add((Moment(day.ToDateTime(TimeOnly.MinValue) + time, zone), isFull));
            }
        }

        // When the clocks go back, two times of day can fall on the same moment or change places.
        return slots.OrderBy(s => s.Time).ThenByDescending(s => s.IsFull);
    }

    /// <summary>The moment the wall clock shows a time. One the clocks skip in spring comes an hour later.</summary>
    private static DateTimeOffset Moment(DateTime local, TimeZoneInfo zone)
    {
        if (zone.IsInvalidTime(local))
        {
            local = local.AddHours(1);
        }

        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    /// <summary>"Full every Sunday at 01:00, differential every 4 hours".</summary>
    public string Describe()
    {
        var days = FullDays.Count switch
        {
            7 => "every day",
            _ => "every " + string.Join(", ", FullDays.OrderBy(WeekOrder).Select(d => CultureInfo.InvariantCulture.DateTimeFormat.GetDayName(d))),
        };
        var between = DifferentialHours switch
        {
            null => string.Empty,
            1 => ", differential every hour",
            24 => FullDays.Count == 7 ? string.Empty : ", differential on the other days",
            { } hours => $", differential every {hours} hours",
        };
        return $"Full {days} at {Time.ToString("HH:mm", CultureInfo.InvariantCulture)}{between}";
    }

    /// <summary>Monday first.</summary>
    public static int WeekOrder(DayOfWeek day) => ((int)day + 6) % 7;

    public bool Equals(BackupSchedule? other) =>
        other is not null && Time == other.Time && DifferentialHours == other.DifferentialHours && FullDays.ToHashSet().SetEquals(other.FullDays);

    public override int GetHashCode() => HashCode.Combine(Time, DifferentialHours, FullDays.Distinct().Sum(d => 1 << (int)d));
}
