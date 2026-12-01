using System.Text.Json;

namespace TrainerApp.Models;

public class SchedulePreferences
{
    /// <summary>
    /// Which days of the week the athlete is available to train (Mon=0 through Sun=6).
    /// Default: all days available.
    /// </summary>
    public bool[] AvailableDays { get; set; } = [true, true, true, true, true, true, true];

    /// <summary>Preferred day for the long run/ride (0=Mon, 5=Sat, 6=Sun). Default: Saturday.</summary>
    public int PreferredLongRunDay { get; set; } = 5;

    /// <summary>Club training day (0=Mon through 6=Sun), or null if none.</summary>
    public int? ClubTrainingDay { get; set; }

    /// <summary>Type of workout done at club (e.g., Intervals). Only relevant if ClubTrainingDay is set.</summary>
    public WorkoutType? ClubTrainingType { get; set; }

    /// <summary>Maximum training sessions per week (including club). Default: 6 (1 rest day).</summary>
    public int MaxSessionsPerWeek { get; set; } = 6;
    public int? MaxMinutesPerWeek { get; set; }
    // Keep the reviewed estimate for the saved calendar, distinct from an athlete-entered limit.
    public int? CalculatedMinutesPerWeek { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public int? WeeklyLimit => MaxMinutesPerWeek ?? CalculatedMinutesPerWeek;

    internal SchedulePreferences WithEstimate(int? minutes)
    {
        var copy = (SchedulePreferences)MemberwiseClone();
        copy.CalculatedMinutesPerWeek = minutes;
        return copy;
    }

    internal SchedulePreferences WithCross(List<CrossTrainingSlot> slots)
    {
        var copy = (SchedulePreferences)MemberwiseClone();
        copy.CrossTraining = slots;
        return copy;
    }
    /// <summary>Optional manual history for the other sport on a single-sport plan, never training capacity.</summary>
    public int? OtherSportMinutesPerWeek { get; set; }
    /// <summary>Missing goal IDs use the independent recommendation.</summary>
    public Dictionary<int, TrainingMethodology> MethodChoices { get; set; } = [];
    public List<CrossTrainingSlot> CrossTraining { get; set; } = [];
    public DateTime? CrossTrainingFrom { get; set; }
    /// <summary>Recurring Strava sessions were offered once; later edits by the athlete are kept.</summary>
    public bool StravaRoutinesReviewed { get; set; }
    /// <summary>Maximum heart rate for training zones; prefilled from Strava, editable by the athlete.</summary>
    public int? MaxHeartRate { get; set; }
    /// <summary>Best recent Strava run for pace targets.</summary>
    public RunBenchmark? RunReference { get; set; }
    /// <summary>Seasonal sports from Strava (e.g. winter trainer rides) mixed into easy days of a run plan.</summary>
    public List<SeasonalActivity> SeasonalActivities { get; set; } = [];

    // Day name helpers
    public static readonly string[] DayNames = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"];

    public string ToJson() => JsonSerializer.Serialize(this);

    public static SchedulePreferences FromJson(string? json)
    {
        if (string.IsNullOrEmpty(json)) return new SchedulePreferences();
        var result = JsonSerializer.Deserialize<SchedulePreferences>(json);
        if (result?.AvailableDays is not { Length: 7 })
            throw new JsonException("Schedule must have seven available-day flags.");
        result.MethodChoices ??= [];
        result.CrossTraining ??= [];
        result.SeasonalActivities ??= [];
        return result;
    }

    public int TrainingDaysCount => AvailableDays.Count(d => d);

    public List<int> GetAvailableDayIndices() => Enumerable.Range(0, 7).Where(i => AvailableDays[i]).ToList();
}
