namespace TrainerApp.Models;

public sealed record CalendarSetup(Goal? Race, Goal? MissingHistory, bool ReviewedSchedule, Goal? MissingTarget = null)
{
    public int NextStep => Race == null || MissingTarget != null ? 1 : MissingHistory != null ? 2 : !ReviewedSchedule ? 3 : 4;

    public static CalendarSetup From(IEnumerable<Goal> goals, DateTime today)
    {
        var races = goals.Where(g => g.IsActive && g.EventDate.Date > today.Date)
            .OrderBy(g => g.EventDate).ThenBy(g => g.Id).ToList();
        var missing = races.FirstOrDefault(g => g.WeeklyMinutes is not (>= 15 and <= 3600) ||
            g.UsualSessions is not (>= 1 and <= 14) || g.LongestMinutes is not (>= 5 and <= 1440) ||
            g.BaseWeeks is not (>= 1 and <= 5200));
        var schedule = races.FirstOrDefault()?.SchedulePreferencesJson;
        var reviewed = false;
        if (!string.IsNullOrEmpty(schedule) && races.All(g => g.SchedulePreferencesJson == schedule))
        {
            try { reviewed = SchedulePreferences.FromJson(schedule).WeeklyLimit is >= 15 and <= 3600; }
            catch (System.Text.Json.JsonException) { /* The schedule editor reports unreadable settings and offers re-entry. */ }
        }
        // Running plans are paced from the "satisfied" finish time, so a run goal without one is incomplete.
        return new(races.FirstOrDefault(), missing, reviewed,
            races.FirstOrDefault(g => g.SportType == SportType.Run && g.TargetTime is not { TotalMinutes: > 0 }));
    }

    public static string Path(int step) => step switch
    {
        1 => "/goals/race", 2 => "/goals/history", 3 => "/goals/schedule", 4 => "/goals/method",
        _ => throw new ArgumentOutOfRangeException(nameof(step))
    };
}
