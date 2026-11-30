using System.ClientModel;
using System.Text.Json;
using Azure.AI.OpenAI;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenAI.Chat;
using TrainerApp.Data;
using TrainerApp.Models;

namespace TrainerApp.Services;

public class TrainingPlanGenerator(IDbContextFactory<AppDbContext> factory, IOptions<AzureOpenAISettings> settings,
    ILogger<TrainingPlanGenerator> logger)
{
    public bool CoachAvailable => Uri.TryCreate(settings.Value.Endpoint, UriKind.Absolute, out var u) &&
        u.Scheme == "https" && !string.IsNullOrWhiteSpace(settings.Value.DeploymentName) && !string.IsNullOrWhiteSpace(settings.Value.ApiKey);

    public async Task GenerateAsync(int userId, IReadOnlyCollection<int> ids, SchedulePreferences prefs, string language,
        bool requestCoach, bool replaceLegacy)
    {
        var hu = language == "hu";
        string T(string en, string magyar) => hu ? magyar : en;
        using var db = await factory.CreateDbContextAsync();
        var all = await db.Goals.Where(g => g.UserId == userId).Include(g => g.TrainingPlan)!.ThenInclude(p => p!.Workouts).ToListAsync();
        var selected = all.Where(g => ids.Contains(g.Id)).OrderBy(g => g.EventDate).ToList();
        if (selected.Count == 0 || selected.Count != ids.Count)
            throw new PlanInputException(T("Select your events again.", "Válaszd ki újra az eseményeidet."));
        if (!replaceLegacy && selected.Any(g => g.TrainingPlan is { ManualBaseline: false }))
            throw new PlanInputException(T("Confirm replacement of the old Strava-derived plan.", "Erősítsd meg a régi, Strava-alapú terv lecserélését."));
        var today = DateTime.Today;
        var completed = all.Where(g => g.TrainingPlan is { ManualBaseline: true })
            .SelectMany(g => g.TrainingPlan!.Workouts).Where(w => w.IsCompleted).ToList();
        var schedule = RaceCalendar.Build(selected, prefs, today, hu, completed);
        foreach (var g in all)
        {
            g.IsActive = ids.Contains(g.Id);
            if (!g.IsActive)
            {
                if (g.TrainingPlan is { ManualBaseline: true } paused)
                    db.Workouts.RemoveRange(paused.Workouts.Where(w => !w.IsCompleted && w.ScheduledDate >= today));
                continue;
            }
            var advice = RaceAdvisor.Assess(g, prefs, today, hu);
            var plan = g.TrainingPlan;
            if (plan == null)
            {
                plan = new TrainingPlan { UserId = userId, GoalId = g.Id };
                db.TrainingPlans.Add(plan);
            }
            else
            {
                // Old generated text and activities must never become input to the manual planner.
                db.Workouts.RemoveRange(plan.Workouts.Where(w => !plan.ManualBaseline || (!w.IsCompleted && w.ScheduledDate >= today)).ToList());
            }
            var keepStart = plan.ManualBaseline && plan.Workouts.Any(w => w.IsCompleted || w.ScheduledDate < today);
            plan.ManualBaseline = true;
            plan.Methodology = advice.Method!.Value;
            plan.Name = g.Name;
            if (!keepStart) plan.StartDate = today;
            plan.EndDate = g.EventDate.Date;
            plan.WeeklyVolumes = null;
            plan.AiDescription = advice.Reason + "\n" + advice.Limitation;
            if (requestCoach)
                plan.AiDescription += "\n" + await CoachNote(g, prefs, advice.Method.Value, language);
            g.SchedulePreferencesJson = prefs.ToJson();
            plan.Workouts.AddRange(schedule[g.Id]);
        }
        // EF persists removals and replacements together; no partial calendar on error.
        await db.SaveChangesAsync();
    }

    private async Task<string> CoachNote(Goal g, SchedulePreferences prefs, TrainingMethodology method, string lang)
    {
        var hu = lang == "hu";
        var unavailable = hu ? "Az AI-magyarázat nem érhető el. A naptár a helyi szabályokkal készült." :
            "The AI note is unavailable. The calendar uses the local planning rules.";
        if (!CoachAvailable) return unavailable;
        var cfg = settings.Value;
        var client = new AzureOpenAIClient(new Uri(cfg.Endpoint), new ApiKeyCredential(cfg.ApiKey)).GetChatClient(cfg.DeploymentName);
        var profile = new
        {
            sport = g.SportType.ToString(),
            g.TargetDistanceKm,
            targetMinutes = g.TargetTime?.TotalMinutes,
            daysUntilRace = (g.EventDate.Date - DateTime.Today).Days,
            usualMinutes = g.WeeklyMinutes,
            g.BaseWeeks,
            g.UsualSessions,
            g.LongestMinutes,
            g.LongestKm,
            g.RecentResultMinutes,
            futureWeeklyMinuteLimit = prefs.MaxMinutesPerWeek,
            method = method.ToString()
        };
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var reply = await client.CompleteChatAsync([new SystemChatMessage(
                $"Write in {(hu ? "Hungarian" : "English")}. In two short sentences explain one benefit and one tradeoff of the chosen preparation for this athlete. Do not prescribe sessions, change the plan, infer measurements or promise outcomes."),
                new UserChatMessage(JsonSerializer.Serialize(profile))], cancellationToken: timeout.Token);
            var text = reply.Value.Content.FirstOrDefault()?.Text?.Trim();
            if (!string.IsNullOrWhiteSpace(text)) return text;
            logger.LogWarning("Coach returned no text");
        }
        catch (ClientResultException e) { logger.LogWarning("Optional coach request failed with status {Status}", e.Status); }
        catch (HttpRequestException) { logger.LogWarning("Optional coach connection failed"); }
        catch (OperationCanceledException) { logger.LogWarning("Optional coach timed out"); }
        return unavailable;
    }
}
