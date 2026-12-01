namespace TrainerApp.Models;

public class TrainingPlan
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public int GoalId { get; set; }
    public bool ManualBaseline { get; set; }
    public bool NeedsRebuild { get; set; }
    public string Name { get; set; } = string.Empty;
    public TrainingMethodology Methodology { get; set; } = TrainingMethodology.Polarized;
    public string? AiDescription { get; set; }
    /// <summary>JSON-serialized weekly volume targets (km per week) from the macro plan.</summary>
    public string? WeeklyVolumes { get; set; }
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public AppUser User { get; set; } = null!;
    public Goal Goal { get; set; } = null!;
    public List<Workout> Workouts { get; set; } = new();

    public int TotalWeeks => ((EndDate.Date - StartDate.Date).Days + ((int)StartDate.DayOfWeek + 6) % 7) / 7 + 1;

    public string MethodologyDisplay => TrainingMethodologyInfo.GetDisplayName(Methodology);
}
