namespace TrainerApp.Services;

public sealed class UserSessionService
{
    internal StravaLogins.Login? Login { get; set; }
    public int? CurrentUserId => Login is { Active: true } login ? login.UserId : null;
    public string? UserName => IsLoggedIn ? Login!.Name : null;
    public bool IsLoggedIn => CurrentUserId.HasValue;
    public bool IsGeneratingPlan { get; set; }
}
