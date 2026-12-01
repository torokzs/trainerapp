using Microsoft.EntityFrameworkCore;
using TrainerApp.Data;
using TrainerApp.Models;

namespace TrainerApp.Services;

/// <summary>Steps of building a calendar, reported to the progress bar.</summary>
public enum PlanBuildStage { Calculating, AiReview, Refining, AiExplanation, Saving }

/// <summary>What a calendar build produced, for product telemetry (no personal data).</summary>
public sealed record PlanBuildOutcome(int Events, int Workouts, string Methods, string AiReview, string AiExplanation);

public class TrainingPlanGenerator(IDbContextFactory<AppDbContext> factory, AstraPlanningCoach coach)
{
    public bool CoachAvailable => coach.IsConfigured;

    public Task<IReadOnlyList<CrossTrainingSlot>> RecognizeCrossTrainingAsync(IReadOnlyList<CrossTrainingEntry> entries, CancellationToken ct) =>
        coach.RecognizeAsync(entries, ct);

    public async Task<string> RefreshExplanationAsync(int userId, int planId, bool hu, StravaHistory? history, CancellationToken ct)
    {
        string T(string en, string magyar) => hu ? magyar : en;
        var today = DateTime.Today;
        await using var db = await factory.CreateDbContextAsync(ct);
        var owned = db.TrainingPlans.Where(p => p.ManualBaseline && p.UserId == userId && p.Goal.UserId == userId && p.Goal.IsActive);
        var plans = await owned.AsNoTracking().Include(p => p.Goal).Include(p => p.Workouts)
            .Where(p => p.EndDate >= today).ToListAsync(ct);
        var plan = plans.SingleOrDefault(p => p.Id == planId) ??
            throw new PlanInputException(T("Open a current plan to request a new explanation.", "Új magyarázatot aktív, folyamatban lévő tervhez kérhetsz."));
        var previous = PlanExplanation.Read(plan.AiDescription);
        if (plans.Any(p => p.NeedsRebuild))
            throw new PlanInputException(T("Your inputs changed. Rebuild the calendar before refreshing its assessment.",
                "A tervezési adatok megváltoztak. Új értékelés előtt készítsd el az új naptárt."));
        if (!previous.OpeningBlock && plan.Goal.EventDate.Date != plan.EndDate.Date)
            throw new PlanInputException(T("The race date has changed. Rebuild the calendar before requesting a new assessment.",
                "A verseny dátuma megváltozott. Új értékelés előtt tervezd újra a naptárt."));
        var prefs = SchedulePreferences.FromJson(plan.Goal.SchedulePreferencesJson);
        var (status, note) = await coach.ExplainAsync(plan.Goal, plans.Select(p => p.Goal).ToList(), prefs, plan.Methodology, today, hu,
            plan.Workouts, plans.SelectMany(p => p.Workouts), history, previous.PhasePlan, previous.Warnings, plan.StartDate, ct);
        if (status != CoachNoteStatus.Available)
            throw new PlanInputException(T("No new AI explanation was available. Your calendar and previous note are unchanged.",
                "Nem érkezett új AI-magyarázat. A naptárad és a korábbi magyarázatod nem változott."));
        var updated = PlanExplanation.Store(previous.LocalRationale ?? previous.LegacyText ?? TrainingMethodologyInfo.GetDisplayName(plan.Methodology, hu),
            status, note, previous.OpeningBlock, previous.PhasePlan, previous.Warnings, previous.AiReview);
        var saved = await owned.Where(p => p.Id == planId && !p.NeedsRebuild && p.AiDescription == plan.AiDescription && p.EndDate == plan.EndDate)
            .ExecuteUpdateAsync(set => set.SetProperty(p => p.AiDescription, updated), ct);
        if (saved != 1) throw new PlanInputException(T("The plan changed. Reload before refreshing the explanation.",
            "Közben megváltozott a terv. Töltsd újra, mielőtt új magyarázatot kérsz."));
        return updated;
    }

    public async Task<PlanBuildOutcome> GenerateAsync(int userId, IReadOnlyCollection<int> ids, SchedulePreferences prefs, string language,
        bool requestCoach, bool replaceLegacy, StravaHistory? history = null, Func<PlanBuildStage, Task>? progress = null)
    {
        async Task Report(PlanBuildStage stage) { if (progress != null) await progress(stage); }
        var hu = language == "hu";
        string T(string en, string magyar) => hu ? magyar : en;
        using var db = await factory.CreateDbContextAsync();
        var all = await db.Goals.Where(g => g.UserId == userId && (g.TrainingPlan == null || g.TrainingPlan.UserId == userId))
            .Include(g => g.TrainingPlan)!.ThenInclude(p => p!.Workouts).ToListAsync();
        var selected = all.Where(g => ids.Contains(g.Id)).OrderBy(g => g.EventDate).ThenBy(g => g.Id).ToList();
        if (selected.Count == 0 || selected.Count != ids.Count)
            throw new PlanInputException(T("Select your events again.", "Válaszd ki újra az eseményeidet."));
        if (!replaceLegacy && selected.Any(g => g.TrainingPlan is { ManualBaseline: false }))
            throw new PlanInputException(T("Confirm replacement of the old Strava-derived plan.", "Erősítsd meg a régi, Strava-alapú terv lecserélését."));
        var today = DateTime.Today;
        prefs = RaceAdvisor.ResolveBudget(prefs, selected);
        var completed = all.Where(g => g.TrainingPlan is { ManualBaseline: true })
            .SelectMany(g => g.TrainingPlan!.Workouts).Where(w => w.IsCompleted).ToList();
        await Report(PlanBuildStage.Calculating);
        var draft = RaceCalendar.Preview(selected, prefs, today, hu, completed);
        string? aiReview = null;
        var reviewState = requestCoach && coach.IsConfigured ? "unavailable" : "off";
        if (requestCoach && coach.IsConfigured)
        {
            // The AI coach checks the calculated calendar; its changes are applied within the calendar's safety limits.
            await Report(PlanBuildStage.AiReview);
            var review = await coach.ReviewAsync(selected, prefs, today, hu, draft, history);
            if (review != null)
            {
                aiReview = review.Summary;
                reviewState = review.Overrides.IsEmpty ? "unchanged" : "changed";
                if (!review.Overrides.IsEmpty)
                {
                    await Report(PlanBuildStage.Refining);
                    draft = RaceCalendar.Preview(selected, prefs, today, hu, completed, review.Overrides);
                }
            }
        }
        if (requestCoach) await Report(PlanBuildStage.AiExplanation);
        var schedule = draft.Workouts;
        prefs.CrossTrainingFrom = prefs.CrossTraining.Count > 0 ? today : null;
        var retained = completed.Where(w => w.ScheduledDate >= today && ids.Contains(w.TrainingPlan.GoalId))
            .ToLookup(w => w.TrainingPlan.GoalId);
        var jointCalendar = schedule.Values.SelectMany(rows => rows).Concat(retained.SelectMany(rows => rows)).ToList();
        var methods = new List<string>();
        var explanations = new List<CoachNoteStatus>();
        foreach (var g in all)
        {
            g.IsActive = ids.Contains(g.Id);
            if (!g.IsActive)
            {
                if (g.TrainingPlan is { ManualBaseline: true } paused)
                    db.Workouts.RemoveRange(paused.Workouts.Where(w => !w.IsCompleted && w.ScheduledDate >= today));
                continue;
            }
            var advice = RaceAdvisor.Choose(g, prefs, today, hu);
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
            plan.NeedsRebuild = false;
            plan.Methodology = advice.Method!.Value;
            plan.Name = g.Name;
            if (!keepStart) plan.StartDate = today;
            plan.EndDate = g.EventDate.Date;
            plan.WeeklyVolumes = null;
            var (status, note) = requestCoach
                ? await coach.ExplainAsync(g, selected, prefs, advice.Method.Value, today, hu,
                    schedule[g.Id].Concat(retained[g.Id]), jointCalendar, history, advice.PhasePlan, draft.Warnings)
                : (CoachNoteStatus.NotRequested, null);
            methods.Add(advice.Method.Value.ToString());
            explanations.Add(status);
            plan.AiDescription = PlanExplanation.Store(advice.Reason + "\n" + advice.Limitation, status, note,
                phasePlan: advice.PhasePlan, warnings: draft.Warnings, aiReview: aiReview);
            g.SchedulePreferencesJson = prefs.ToJson();
            plan.Workouts.AddRange(schedule[g.Id]);
        }
        // EF persists removals and replacements together; no partial calendar on error.
        await Report(PlanBuildStage.Saving);
        await db.SaveChangesAsync();
        return new PlanBuildOutcome(selected.Count, schedule.Values.Sum(rows => rows.Count), string.Join(",", methods), reviewState,
            string.Join(",", explanations.Distinct()));
    }
}
