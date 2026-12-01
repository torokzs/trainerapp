namespace TrainerApp.Models;

public class AppUser
{
    public int Id { get; set; }
    public long StravaAthleteId { get; set; }
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string? ProfileImageUrl { get; set; }
    public string AccessToken { get; set; } = string.Empty;
    public string RefreshToken { get; set; } = string.Empty;
    public DateTime TokenExpiresAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime LastSyncAt { get; set; }
    /// <summary>Gift layer: 0 follows the configured recipient list, 1 is switched on, 2 is switched off.</summary>
    public int GiftMode { get; set; }
    public DateTime? GiftWelcomedAt { get; set; }

    public List<Activity> Activities { get; set; } = new();
    public List<Goal> Goals { get; set; } = new();
    public List<TrainingPlan> TrainingPlans { get; set; } = new();
}
