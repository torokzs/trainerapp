namespace TrainerApp.Services;

/// <summary>
/// Simple session state to track the logged-in user across Blazor circuits.
/// </summary>
public class UserSessionService
{
    public int? CurrentUserId { get; set; }
    public string? UserName { get; set; }
    public string? ProfileImageUrl { get; set; }
    public bool IsLoggedIn => CurrentUserId.HasValue;
    public bool IsGeneratingPlan { get; set; }
}
