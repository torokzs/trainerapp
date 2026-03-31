namespace TrainerApp.Models;

public enum WorkoutType
{
    Easy,
    Tempo,
    Intervals,
    Long,
    Recovery,
    Rest,
    Race
}

public enum TrainingPhase
{
    Base,
    Build,
    Peak,
    Taper
}

public class Workout
{
    public int Id { get; set; }
    public int TrainingPlanId { get; set; }
    public DateTime ScheduledDate { get; set; }
    public SportType SportType { get; set; }
    public WorkoutType WorkoutType { get; set; }
    public TrainingPhase Phase { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public double? TargetDistanceKm { get; set; }
    public int? TargetDurationMinutes { get; set; }
    public string? TargetPace { get; set; }
    public bool IsCompleted { get; set; }
    public DateTime? CompletedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public int WeekNumber { get; set; }
    public int DayOfWeek { get; set; }

    public TrainingPlan TrainingPlan { get; set; } = null!;

    public string WorkoutTypeDisplay => WorkoutType switch
    {
        WorkoutType.Easy => "🟢 Easy",
        WorkoutType.Tempo => "🟡 Tempo",
        WorkoutType.Intervals => "🔴 Intervals",
        WorkoutType.Long => "🔵 Long",
        WorkoutType.Recovery => "⚪ Recovery",
        WorkoutType.Rest => "😴 Rest",
        WorkoutType.Race => "🏁 Race",
        _ => WorkoutType.ToString()
    };
}
