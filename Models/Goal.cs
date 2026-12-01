namespace TrainerApp.Models;

public class Goal
{
    public static bool IsGeneratedName(string name)
    {
        var parts = name.Split(" · ");
        return parts is [("🏃 Futás" or "🏃 Running" or "🚴 Kerékpározás" or "🚴 Cycling"), var distance]
            && distance.EndsWith(" km", StringComparison.Ordinal)
            && double.TryParse(distance[..^3].Replace(',', '.'), System.Globalization.NumberStyles.AllowDecimalPoint,
                System.Globalization.CultureInfo.InvariantCulture, out _);
    }
    public int Id { get; set; }
    public int UserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public SportType SportType { get; set; }
    public double TargetDistanceKm { get; set; }
    /// <summary>The finish time the athlete would be satisfied with; training paces are planned for it.</summary>
    public TimeSpan? TargetTime { get; set; }
    /// <summary>Optional faster time the athlete would be delighted with.</summary>
    public TimeSpan? StretchTime { get; set; }
    public double? ElevationGainMeters { get; set; }
    public DateTime EventDate { get; set; }
    public bool IsActive { get; set; } = true;
    public bool IsDeleted { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
    // Athlete-entered history for this sport. Null means unknown, not zero.
    public int? WeeklyMinutes { get; set; }
    public int? UsualSessions { get; set; }
    public int? LongestMinutes { get; set; }
    public int? BaseWeeks { get; set; }
    public double? LongestKm { get; set; }
    public int? RecentResultMinutes { get; set; }

    /// <summary>JSON-serialized SchedulePreferences for plan generation.</summary>
    public string? SchedulePreferencesJson { get; set; }

    public AppUser User { get; set; } = null!;
    public TrainingPlan? TrainingPlan { get; set; }

    // Helpers
    public string TargetPacePerKm
    {
        get
        {
            if (TargetTime == null || TargetDistanceKm <= 0) return "--";
            var secsPerKm = TargetTime.Value.TotalSeconds / TargetDistanceKm;
            var mins = (int)(secsPerKm / 60);
            var secs = (int)(secsPerKm % 60);
            return $"{mins}:{secs:D2}";
        }
    }

    public double? TargetSpeedKmh
    {
        get
        {
            if (TargetTime == null || TargetTime.Value.TotalHours <= 0) return null;
            return TargetDistanceKm / TargetTime.Value.TotalHours;
        }
    }
}
