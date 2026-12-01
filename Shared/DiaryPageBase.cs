using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using TrainerApp.Data;
using TrainerApp.Models;
using TrainerApp.Services;

namespace TrainerApp.Shared;

public abstract class DiaryPageBase : ComponentBase
{
    [Inject] protected UserSessionService Session { get; set; } = null!;
    [Inject] protected LocalizationService L { get; set; } = null!;
    [Inject] protected IDbContextFactory<AppDbContext> DbFactory { get; set; } = null!;

    protected string T(string en, string hu) => L.CurrentLanguage == "hu" ? hu : en;
    protected CultureInfo Culture => CultureInfo.GetCultureInfo(T("en-GB", "hu-HU"));
    protected string Sport(SportType sport) => sport == SportType.Run ? T("Run", "Futás") : T("Ride", "Kerékpározás");
    protected string Kind(WorkoutType type) => type switch
    {
        WorkoutType.Easy => T("Easy", "Könnyű"),
        WorkoutType.Tempo => T("Tempo", "Tempó"),
        WorkoutType.Intervals => T("Intervals", "Résztáv"),
        WorkoutType.Long => T("Long", "Hosszú"),
        WorkoutType.Recovery => T("Recovery", "Regeneráló"),
        WorkoutType.Race => T("Race", "Verseny"),
        _ => T("Rest", "Pihenő")
    };

    protected string WorkoutTitle(Workout w) => string.IsNullOrWhiteSpace(w.Title) ? Kind(w.WorkoutType) : w.Title;
    protected string Minutes(int minutes) => $"{minutes} {T("min", "perc")}";
    protected string DateLabel(DateTime date, string en, string hu) => date.ToString(T(en, hu), Culture);
    protected static string IsoDate(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    protected static DateTime Monday(DateTime date) => date.Date.AddDays(-((int)date.DayOfWeek + 6) % 7);

    protected static IQueryable<TrainingPlan> OwnedPlans(AppDbContext db, int athleteId) =>
        db.TrainingPlans.Where(p => p.ManualBaseline && p.UserId == athleteId && p.Goal.UserId == athleteId);

    protected static IQueryable<Workout> OwnedWorkouts(AppDbContext db, int athleteId)
    {
        var planIds = OwnedPlans(db, athleteId).Select(p => p.Id);
        return db.Workouts.Where(w => planIds.Contains(w.TrainingPlanId));
    }

    protected async Task<bool> SetCompletionAsync(Workout workout)
    {
        if (Session.CurrentUserId is not int athleteId) return false;
        var completed = !workout.IsCompleted;
        var now = DateTime.UtcNow;
        await using var db = await DbFactory.CreateDbContextAsync();
        var rows = await OwnedWorkouts(db, athleteId)
            .Where(w => w.Id == workout.Id && w.WorkoutType != WorkoutType.Rest)
            .ExecuteUpdateAsync(set => set
                .SetProperty(w => w.IsCompleted, completed)
                .SetProperty(w => w.CompletedAt, completed ? now : (DateTime?)null)
                .SetProperty(w => w.UpdatedAt, now));
        if (rows != 1) return false;
        workout.IsCompleted = completed;
        return true;
    }
}
