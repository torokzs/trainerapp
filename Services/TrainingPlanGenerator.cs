using System.ClientModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.AI.OpenAI;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenAI.Chat;
using TrainerApp.Data;
using TrainerApp.Models;

namespace TrainerApp.Services;

// ═══════════════════════════════════════════════════════════════
// DTOs
// ═══════════════════════════════════════════════════════════════

public class FitnessMetrics
{
    public double AverageWeeklyDistanceKm { get; set; }
    public double AveragePaceSecsPerKm { get; set; }
    public double LongestDistanceKm { get; set; }
    public double AverageWeeklyDurationMinutes { get; set; }
    public int WeeksOfData { get; set; }
    public double AverageSpeedKmh { get; set; }
    public int TotalActivities { get; set; }
    public int RunCount { get; set; }
    public int RideCount { get; set; }
    public double EasyPct { get; set; }
    public double ModeratePct { get; set; }
    public double HardPct { get; set; }
    // Trend: positive = improving, negative = declining, ~0 = stable
    public double WeeklyDistanceTrend { get; set; }
    public double RecentPaceSecsPerKm { get; set; }
}

public class MethodologyRecommendation
{
    public TrainingMethodology Methodology { get; set; }
    public string Rationale { get; set; } = string.Empty;
}

// AI structured output DTOs
public class MacroPlanWeek
{
    [JsonPropertyName("week")] public int Week { get; set; }
    [JsonPropertyName("phase")] public string Phase { get; set; } = "Base";
    [JsonPropertyName("volumeKm")] public double VolumeKm { get; set; }
    [JsonPropertyName("focusNote")] public string FocusNote { get; set; } = "";
    [JsonPropertyName("isRecoveryWeek")] public bool IsRecoveryWeek { get; set; }
}

public class MacroPlanOutput
{
    [JsonPropertyName("weeks")] public List<MacroPlanWeek> Weeks { get; set; } = new();
    [JsonPropertyName("reasoning")] public string Reasoning { get; set; } = "";
}

public class AiWorkout
{
    [JsonPropertyName("day")] public int Day { get; set; }
    [JsonPropertyName("sport")] public string Sport { get; set; } = "Run";
    [JsonPropertyName("type")] public string Type { get; set; } = "Easy";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("distanceKm")] public double? DistanceKm { get; set; }
    [JsonPropertyName("durationMinutes")] public int? DurationMinutes { get; set; }
    [JsonPropertyName("targetPace")] public string? TargetPace { get; set; }
}

public class WeekWorkoutsOutput
{
    [JsonPropertyName("week")] public int Week { get; set; }
    [JsonPropertyName("workouts")] public List<AiWorkout> Workouts { get; set; } = new();
}

public class PhaseWorkoutsOutput
{
    [JsonPropertyName("weeks")] public List<WeekWorkoutsOutput> Weeks { get; set; } = new();
}

// ═══════════════════════════════════════════════════════════════
// MAIN SERVICE — 4-Step AI Pipeline
// ═══════════════════════════════════════════════════════════════

public class TrainingPlanGenerator
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ChatClient _chatClient;
    private readonly ILogger<TrainingPlanGenerator> _logger;

    public TrainingPlanGenerator(IServiceScopeFactory scopeFactory,
        IOptions<AzureOpenAISettings> aiSettings, ILogger<TrainingPlanGenerator> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        var settings = aiSettings.Value;
        var azureClient = new AzureOpenAIClient(
            new Uri(settings.Endpoint),
            new ApiKeyCredential(settings.ApiKey));
        _chatClient = azureClient.GetChatClient(settings.DeploymentName);
    }

    // ── Step 1: Enhanced Fitness Analysis ───────────────────────

    public async Task<FitnessMetrics> CalculateFitnessMetrics(int userId, SportType? sportType = null)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var cutoff = DateTime.UtcNow.AddDays(-90);
        var query = db.Activities.Where(a => a.UserId == userId && a.StartDate >= cutoff);
        if (sportType.HasValue) query = query.Where(a => a.SportType == sportType.Value);
        var activities = await query.OrderByDescending(a => a.StartDate).ToListAsync();

        if (activities.Count == 0)
        {
            var ds = sportType ?? SportType.Run;
            return new FitnessMetrics
            {
                AverageWeeklyDistanceKm = ds == SportType.Run ? 10 : 30,
                AveragePaceSecsPerKm = ds == SportType.Run ? 360 : 120,
                RecentPaceSecsPerKm = ds == SportType.Run ? 360 : 120,
                LongestDistanceKm = ds == SportType.Run ? 5 : 20,
                AverageWeeklyDurationMinutes = ds == SportType.Run ? 60 : 90,
                AverageSpeedKmh = ds == SportType.Run ? 10 : 25,
                EasyPct = 80, ModeratePct = 15, HardPct = 5
            };
        }

        var totalKm = activities.Sum(a => a.DistanceKm);
        var totalSecs = activities.Sum(a => a.MovingTimeSeconds);
        var weeks = Math.Max(1, (DateTime.UtcNow - activities.Min(a => a.StartDate)).TotalDays / 7.0);

        // HR-based intensity distribution
        double easyPct = 80, modPct = 15, hardPct = 5;
        var hrActs = activities.Where(a => a.AverageHeartRate.HasValue).ToList();
        if (hrActs.Count > 2)
        {
            var maxHr = hrActs.Max(a => a.MaxHeartRate ?? a.AverageHeartRate!.Value * 1.15);
            var easy = hrActs.Count(a => a.AverageHeartRate!.Value < maxHr * 0.75);
            var hard = hrActs.Count(a => a.AverageHeartRate!.Value > maxHr * 0.85);
            var tot = (double)hrActs.Count;
            easyPct = Math.Round(easy / tot * 100);
            hardPct = Math.Round(hard / tot * 100);
            modPct = 100 - easyPct - hardPct;
        }

        // Weekly distance trend (linear regression over 4-week windows)
        double trend = 0;
        var weeklyGroups = activities.GroupBy(a =>
        {
            var daysDiff = (DateTime.UtcNow.Date - a.StartDate.Date).Days;
            return daysDiff / 7;
        }).Where(g => g.Key < 12).OrderBy(g => g.Key).ToList();

        if (weeklyGroups.Count >= 3)
        {
            var recentHalf = weeklyGroups.Take(weeklyGroups.Count / 2).Average(g => g.Sum(a => a.DistanceKm));
            var olderHalf = weeklyGroups.Skip(weeklyGroups.Count / 2).Average(g => g.Sum(a => a.DistanceKm));
            trend = olderHalf > 0 ? (recentHalf - olderHalf) / olderHalf * 100 : 0;
        }

        // Recent pace (last 4 weeks) vs overall
        var recentCutoff = DateTime.UtcNow.AddDays(-28);
        var recentActs = activities.Where(a => a.StartDate >= recentCutoff && a.DistanceKm > 0).ToList();
        var recentPace = recentActs.Count > 0
            ? recentActs.Sum(a => a.MovingTimeSeconds) / recentActs.Sum(a => a.DistanceKm)
            : totalSecs / totalKm;

        return new FitnessMetrics
        {
            AverageWeeklyDistanceKm = totalKm / weeks,
            AveragePaceSecsPerKm = totalSecs / totalKm,
            RecentPaceSecsPerKm = recentPace,
            LongestDistanceKm = activities.Max(a => a.DistanceKm),
            AverageWeeklyDurationMinutes = totalSecs / 60.0 / weeks,
            WeeksOfData = (int)weeks,
            AverageSpeedKmh = totalKm / (totalSecs / 3600.0),
            TotalActivities = activities.Count,
            RunCount = activities.Count(a => a.SportType == SportType.Run),
            RideCount = activities.Count(a => a.SportType == SportType.Ride),
            EasyPct = easyPct, ModeratePct = modPct, HardPct = hardPct,
            WeeklyDistanceTrend = Math.Round(trend, 1)
        };
    }

    // ── AI Methodology Recommendation ──────────────────────────

    public async Task<MethodologyRecommendation> RecommendMethodology(int userId, Goal goal)
    {
        var metrics = await CalculateFitnessMetrics(userId);

        var fitnessLevel = metrics.AverageWeeklyDistanceKm switch
        {
            < 15 => "beginner",
            < 40 => "intermediate",
            < 70 => "advanced",
            _ => "elite"
        };

        var trendDesc = metrics.WeeklyDistanceTrend switch
        {
            > 10 => "rapidly building volume",
            > 3 => "gradually increasing volume",
            > -3 => "stable volume",
            > -10 => "gradually decreasing volume",
            _ => "significantly reducing volume"
        };

        var prompt = $@"You are an evidence-based sports scientist. Recommend ONE training methodology for this athlete.

ATHLETE PROFILE:
- Level: {fitnessLevel} ({metrics.TotalActivities} activities over {metrics.WeeksOfData} weeks)
- Sports: {metrics.RunCount} runs, {metrics.RideCount} rides
- Weekly volume: {metrics.AverageWeeklyDistanceKm:F1} km/week (trend: {trendDesc}, {metrics.WeeklyDistanceTrend:+0.0;-0.0}%)
- Current pace: {Pace(metrics.AveragePaceSecsPerKm)}/km (recent 4wk: {Pace(metrics.RecentPaceSecsPerKm)}/km)
- Longest single effort: {metrics.LongestDistanceKm:F1} km
- Intensity distribution: {metrics.EasyPct:F0}% easy / {metrics.ModeratePct:F0}% moderate / {metrics.HardPct:F0}% hard

GOAL: {goal.SportType} — {goal.TargetDistanceKm}km{(goal.TargetTime.HasValue ? $" in {goal.TargetTime.Value:h\\:mm\\:ss}" : "")}{(goal.ElevationGainMeters.HasValue ? $", {goal.ElevationGainMeters:F0}m elevation" : "")}
Event date: {goal.EventDate:yyyy-MM-dd} ({(goal.EventDate - DateTime.UtcNow).Days} days away)

METHODOLOGY OPTIONS (pick ONE):
1. Polarized — 80% easy / 20% hard (Seiler 2010). Best for intermediate-advanced athletes with adequate training time.
2. Pyramidal — High easy volume, moderate threshold, less intensity (Stöggl & Sperlich 2014). Safe for all levels.
3. Threshold — Maximize time at lactate threshold (Coggan/Daniels). Time-efficient but less effective for advanced athletes.
4. HighVolume — Lydiard base-building with massive easy mileage. Requires significant time commitment.
5. BlockPeriodization — Concentrated 2-4 week blocks focusing one quality (Issurin 2010). Best for plateau-breaking.

Consider: athlete level, available time until event, current intensity distribution, goal distance, volume trends.
Respond with ONLY valid JSON: {{""methodology"":""<ExactEnumName>"",""rationale"":""<2-3 sentences explaining why>""}}";

        try
        {
            var resp = await _chatClient.CompleteChatAsync(
                [new SystemChatMessage("Evidence-based sports scientist. Respond with valid JSON only, no markdown."),
                 new UserChatMessage(prompt)],
                new ChatCompletionOptions { Temperature = 0.3f });
            var json = CleanJson(resp.Value.Content[0].Text);
            var doc = JsonDocument.Parse(json);
            if (Enum.TryParse<TrainingMethodology>(doc.RootElement.GetProperty("methodology").GetString(), true, out var m))
                return new MethodologyRecommendation
                {
                    Methodology = m,
                    Rationale = doc.RootElement.GetProperty("rationale").GetString() ?? ""
                };
        }
        catch (Exception ex) { _logger.LogWarning(ex, "AI recommendation failed"); }

        return new MethodologyRecommendation { Methodology = TrainingMethodology.Polarized, Rationale = "Default recommendation based on broad evidence (Seiler, 2010)." };
    }

    // ── Main Entry Point: Generate Combined Plan (4-step pipeline) ──

    public async Task GenerateCombinedPlan(int userId, List<Goal> goals, TrainingMethodology methodology,
        string language = "en", SchedulePreferences? schedule = null)
    {
        if (goals.Count == 0) return;
        schedule ??= new SchedulePreferences();

        // Step 1: Collect fitness metrics per sport
        var allMetrics = new Dictionary<SportType, FitnessMetrics>();
        foreach (var sport in goals.Select(g => g.SportType).Distinct())
            allMetrics[sport] = await CalculateFitnessMetrics(userId, sport);
        var primaryMetrics = allMetrics.Values.First();

        // Calculate date range
        var now = DateTime.UtcNow.Date;
        var startDate = now.AddDays(((int)System.DayOfWeek.Monday - (int)now.DayOfWeek + 7) % 7);
        if (startDate <= now) startDate = startDate.AddDays(7);
        var endDate = goals.Max(g => g.EventDate.Date);
        var totalWeeks = Math.Clamp((int)((endDate - startDate).TotalDays / 7.0), 4, 24);
        startDate = endDate.AddDays(-totalWeeks * 7);
        // Snap startDate to previous Monday — day indexing assumes week starts on Monday
        var startDow = (int)startDate.DayOfWeek;
        var daysFromMonday = startDow == 0 ? 6 : startDow - 1; // Sun→6, Mon→0, Tue→1, ...
        if (daysFromMonday > 0)
        {
            startDate = startDate.AddDays(-daysFromMonday);
            totalWeeks = Math.Clamp((int)Math.Ceiling((endDate - startDate).TotalDays / 7.0), 4, 24);
        }
        _logger.LogInformation("Plan dates: start={Start} ({Dow}), end={End}, weeks={W}",
            startDate.ToString("yyyy-MM-dd"), startDate.DayOfWeek, endDate.ToString("yyyy-MM-dd"), totalWeeks);

        // Step 2: AI Macro Periodization
        MacroPlanOutput macroPlan;
        try
        {
            macroPlan = await Step2_CreateMacroPlan(goals, allMetrics, methodology, totalWeeks, schedule);
            _logger.LogInformation("Macro plan: {Weeks} weeks, reasoning: {R}",
                macroPlan.Weeks.Count, macroPlan.Reasoning[..Math.Min(200, macroPlan.Reasoning.Length)]);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AI macro plan failed, using fallback");
            macroPlan = BuildFallbackMacroPlan(primaryMetrics, totalWeeks);
        }

        // Step 3: AI Weekly Workout Details (batched by phase)
        List<Workout> workouts;
        try
        {
            workouts = await Step3_GenerateWorkouts(goals, allMetrics, methodology, macroPlan, startDate, schedule);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AI workout generation failed, using fallback");
            workouts = BuildFallbackWorkouts(goals[0].SportType, primaryMetrics, totalWeeks, startDate, schedule);
        }

        // Post-process: inject Race day on event date
        foreach (var goal in goals)
        {
            var raceDate = goal.EventDate.Date;
            var raceDayOfWeek = ((int)raceDate.DayOfWeek + 6) % 7; // Convert Sun=0..Sat=6 → Mon=0..Sun=6
            var existingOnRaceDay = workouts.FirstOrDefault(w => w.ScheduledDate.Date == raceDate);
            if (existingOnRaceDay != null)
            {
                existingOnRaceDay.WorkoutType = WorkoutType.Race;
                existingOnRaceDay.SportType = goal.SportType;
                existingOnRaceDay.Title = $"🏁 {goal.Name}";
                existingOnRaceDay.Description = $"Race day! {goal.TargetDistanceKm}km" +
                    (goal.TargetTime.HasValue ? $" — target {goal.TargetTime.Value:h\\:mm\\:ss}" : "");
                existingOnRaceDay.TargetDistanceKm = goal.TargetDistanceKm;
                existingOnRaceDay.TargetPace = goal.TargetPacePerKm != "--" ? $"{goal.TargetPacePerKm} /km" : null;
                existingOnRaceDay.Phase = TrainingPhase.Taper;
            }
            else
            {
                // Race date might be beyond the last week — add it
                var weekNum = (int)((raceDate - startDate).TotalDays / 7) + 1;
                workouts.Add(new Workout
                {
                    ScheduledDate = raceDate,
                    SportType = goal.SportType,
                    WorkoutType = WorkoutType.Race,
                    Phase = TrainingPhase.Taper,
                    WeekNumber = weekNum,
                    DayOfWeek = raceDayOfWeek,
                    Title = $"🏁 {goal.Name}",
                    Description = $"Race day! {goal.TargetDistanceKm}km" +
                        (goal.TargetTime.HasValue ? $" — target {goal.TargetTime.Value:h\\:mm\\:ss}" : ""),
                    TargetDistanceKm = goal.TargetDistanceKm,
                    TargetPace = goal.TargetPacePerKm != "--" ? $"{goal.TargetPacePerKm} /km" : null,
                    IsCompleted = false
                });
            }
        }

        // Build plan
        var weeklyVolumes = macroPlan.Weeks.Select(w => new { w.Week, w.VolumeKm, w.Phase, w.IsRecoveryWeek });
        var plan = new TrainingPlan
        {
            UserId = userId,
            GoalId = goals[0].Id,
            Name = goals.Count == 1
                ? $"Training Plan: {goals[0].Name}"
                : $"Combined Plan: {string.Join(" + ", goals.Select(g => g.Name))}",
            Methodology = methodology,
            StartDate = startDate,
            EndDate = endDate,
            WeeklyVolumes = JsonSerializer.Serialize(weeklyVolumes),
            Workouts = workouts
        };

        // Step 4: AI Coach Description
        plan.AiDescription = await Step4_GenerateDescription(goals, primaryMetrics, methodology, totalWeeks, workouts, macroPlan, schedule, language);

        // Save (replace existing plans for these goals)
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        foreach (var goal in goals)
        {
            var existing = await db.TrainingPlans.Include(p => p.Workouts).FirstOrDefaultAsync(p => p.GoalId == goal.Id);
            if (existing != null) { db.Workouts.RemoveRange(existing.Workouts); db.TrainingPlans.Remove(existing); }
        }
        db.TrainingPlans.Add(plan);
        await db.SaveChangesAsync();
    }

    // ═══════════════════════════════════════════════════════════════
    // STEP 2: AI Macro Periodization
    // ═══════════════════════════════════════════════════════════════

    private async Task<MacroPlanOutput> Step2_CreateMacroPlan(
        List<Goal> goals, Dictionary<SportType, FitnessMetrics> metrics,
        TrainingMethodology methodology, int totalWeeks, SchedulePreferences schedule)
    {
        var methodDesc = TrainingMethodologyInfo.GetPromptDescription(methodology);
        var fitnessDesc = string.Join("\n", metrics.Select(kv =>
            $"  {kv.Key}: {kv.Value.AverageWeeklyDistanceKm:F1} km/week, " +
            $"pace {Pace(kv.Value.AveragePaceSecsPerKm)}/km (recent: {Pace(kv.Value.RecentPaceSecsPerKm)}/km), " +
            $"longest {kv.Value.LongestDistanceKm:F1}km, " +
            $"trend {kv.Value.WeeklyDistanceTrend:+0.0;-0.0}%, " +
            $"intensity {kv.Value.EasyPct:F0}%E/{kv.Value.ModeratePct:F0}%M/{kv.Value.HardPct:F0}%H"));
        var goalsDesc = string.Join("\n", goals.Select(g =>
            $"  {g.SportType}: {g.Name}, {g.TargetDistanceKm}km" +
            (g.TargetTime.HasValue ? $" in {g.TargetTime.Value:h\\:mm\\:ss} (pace: {g.TargetPacePerKm}/km)" : "") +
            (g.ElevationGainMeters.HasValue ? $", elevation: {g.ElevationGainMeters:F0}m" : "") +
            $", event: {g.EventDate:yyyy-MM-dd}"));

        var systemPrompt = @"You are an elite endurance coach creating a macro-level periodization plan.
You must respond with ONLY valid JSON matching this exact structure:
{
  ""reasoning"": ""<2-4 sentences explaining your periodization rationale>"",
  ""weeks"": [
    { ""week"": 1, ""phase"": ""Base""|""Build""|""Peak""|""Taper"", ""volumeKm"": <number>, ""focusNote"": ""<brief focus for this week>"", ""isRecoveryWeek"": false|true },
    ...
  ]
}

PERIODIZATION SCIENCE RULES:
- Base phase: build aerobic foundation. Volume increases 5-10% per week. ~30-40% of total plan.
- Build phase: introduce race-specific intensity. Volume peaks. ~30-35% of total plan.
- Peak phase: highest intensity, volume stabilizes or slightly decreases. ~15-20% of total plan.
- Taper phase: reduce volume 40-60% while maintaining intensity. 1-3 weeks before race.
- Recovery weeks: every 3rd or 4th week, reduce volume by 20-30%. Mark isRecoveryWeek=true.
- Starting volume should be at or slightly below the athlete's current weekly average.
- For the given methodology, adjust the intensity distribution within each phase accordingly.
- Total volumeKm per week is the SUM across ALL sports if multiple goals exist.";

        var userPrompt = $@"Create a {totalWeeks}-week macro periodization plan.

CURRENT FITNESS:
{fitnessDesc}

GOALS:
{goalsDesc}

METHODOLOGY: {methodDesc}

TRAINING SCHEDULE: {schedule.MaxSessionsPerWeek} sessions/week maximum, {schedule.TrainingDaysCount} available training days.

Generate exactly {totalWeeks} week entries. Volumes should be realistic and progressive based on the athlete's current fitness.
Start near their current weekly volume and build from there.";

        var resp = await _chatClient.CompleteChatAsync(
            [new SystemChatMessage(systemPrompt), new UserChatMessage(userPrompt)],
            new ChatCompletionOptions { Temperature = 0.3f });

        var json = CleanJson(resp.Value.Content[0].Text);
        _logger.LogInformation("Macro plan JSON ({Len} chars): {Preview}", json.Length, json[..Math.Min(500, json.Length)]);

        var result = JsonSerializer.Deserialize<MacroPlanOutput>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("Failed to parse macro plan");

        // Ensure we have exactly totalWeeks entries
        while (result.Weeks.Count < totalWeeks)
        {
            var last = result.Weeks.LastOrDefault();
            result.Weeks.Add(new MacroPlanWeek
            {
                Week = result.Weeks.Count + 1,
                Phase = last?.Phase ?? "Taper",
                VolumeKm = (last?.VolumeKm ?? 20) * 0.8,
                FocusNote = "Auto-filled week",
                IsRecoveryWeek = false
            });
        }
        if (result.Weeks.Count > totalWeeks)
            result.Weeks = result.Weeks.Take(totalWeeks).ToList();

        return result;
    }

    // ═══════════════════════════════════════════════════════════════
    // STEP 3: AI Weekly Workout Generation (batched by phase)
    // ═══════════════════════════════════════════════════════════════

    private async Task<List<Workout>> Step3_GenerateWorkouts(
        List<Goal> goals, Dictionary<SportType, FitnessMetrics> metrics,
        TrainingMethodology methodology, MacroPlanOutput macroPlan,
        DateTime startDate, SchedulePreferences schedule)
    {
        var allWorkouts = new List<Workout>();

        // Group macro plan weeks by phase for batched generation
        var phaseGroups = macroPlan.Weeks
            .GroupBy(w => w.Phase)
            .OrderBy(g => PhaseOrder(g.Key))
            .ToList();

        foreach (var phaseGroup in phaseGroups)
        {
            var phaseWeeks = phaseGroup.OrderBy(w => w.Week).ToList();
            _logger.LogInformation("Generating workouts for {Phase} phase: weeks {Start}-{End}",
                phaseGroup.Key, phaseWeeks.First().Week, phaseWeeks.Last().Week);

            var phaseWorkouts = await GeneratePhaseWorkouts(
                goals, metrics, methodology, phaseGroup.Key, phaseWeeks, startDate, schedule);
            allWorkouts.AddRange(phaseWorkouts);
        }

        return allWorkouts;
    }

    private async Task<List<Workout>> GeneratePhaseWorkouts(
        List<Goal> goals, Dictionary<SportType, FitnessMetrics> metrics,
        TrainingMethodology methodology, string phaseName,
        List<MacroPlanWeek> phaseWeeks, DateTime startDate,
        SchedulePreferences schedule)
    {
        var methodDesc = TrainingMethodologyInfo.GetPromptDescription(methodology);
        var fitnessDesc = string.Join("; ", metrics.Select(kv =>
            $"{kv.Key}: {kv.Value.AverageWeeklyDistanceKm:F1}km/wk, pace {Pace(kv.Value.AveragePaceSecsPerKm)}/km"));
        var goalsDesc = string.Join("; ", goals.Select(g =>
            $"{g.SportType} {g.TargetDistanceKm}km" +
            (g.TargetTime.HasValue ? $" in {g.TargetTime.Value:h\\:mm\\:ss}" : "")));

        // Build schedule context
        var availableDays = schedule.GetAvailableDayIndices();
        var dayNames = SchedulePreferences.DayNames;
        var availableDayNames = string.Join(", ", availableDays.Select(d => dayNames[d]));
        var sessionsPerWeek = Math.Min(schedule.MaxSessionsPerWeek, availableDays.Count);
        var restDayCount = 7 - sessionsPerWeek;

        var scheduleContext = $"SCHEDULE CONSTRAINTS:\n" +
            $"- Available training days: {availableDayNames}\n" +
            $"- Sessions per week: {sessionsPerWeek} training + {restDayCount} rest = 7 days\n" +
            $"- Preferred long run/ride day: {dayNames[schedule.PreferredLongRunDay]}\n";

        if (schedule.ClubTrainingDay.HasValue)
            scheduleContext += $"- Club training on {dayNames[schedule.ClubTrainingDay.Value]}: {schedule.ClubTrainingType?.ToString() ?? "Intervals"} session (fixed)\n";

        // Build per-week volume targets
        var weekTargets = string.Join("\n", phaseWeeks.Select(w =>
            $"  Week {w.Week}: {w.VolumeKm:F0} km total{(w.IsRecoveryWeek ? " (RECOVERY WEEK — reduce intensity)" : "")} — {w.FocusNote}"));

        var systemPrompt = $@"You are an elite endurance coach designing specific daily workouts for the {phaseName} training phase.
Respond with ONLY valid JSON matching this structure:
{{
  ""weeks"": [
    {{
      ""week"": <weekNumber>,
      ""workouts"": [
        {{
          ""day"": 0-6 (0=Monday, 6=Sunday),
          ""sport"": ""Run""|""Ride"",
          ""type"": ""Easy""|""Tempo""|""Intervals""|""Long""|""Recovery""|""Rest""|""Race"",
          ""title"": ""<concise title>"",
          ""description"": ""<specific session details with paces/power and recovery>"",
          ""distanceKm"": <number or null for Rest>,
          ""durationMinutes"": <number or null for Rest>,
          ""targetPace"": ""<e.g. 5:30 /km or 28 km/h or null>""
        }},
        ... (exactly 7 workouts per week, one for each day Mon-Sun)
      ]
    }}
  ]
}}

WORKOUT DESIGN RULES:
- Each week MUST have exactly 7 workout entries (Mon=0 through Sun=6), one per day.
- Rest days: assign to days NOT in the athlete's available training days, or distribute to create recovery.
- Long run/ride: place on the athlete's preferred long day.
- Non-Rest workouts MUST have distanceKm (use round numbers: 5, 8, 10, 12, 15, 20, 25, 30), targetPace, and durationMinutes.
- Descriptions must be SPECIFIC: ""4×1km at 4:20/km with 90s jog recovery, 2km warmup, 1km cooldown""
- For running paces: use min:sec /km format (e.g. ""5:30 /km"", ""4:15 /km"")
- For cycling: use km/h format (e.g. ""28 km/h"", ""32 km/h"")
- Progressive overload within the phase, but respect recovery week volumes.
- {phaseName} phase intensity guidance:
{GetPhaseGuidance(phaseName, methodology)}";

        var userPrompt = $@"Design {phaseWeeks.Count} weeks of {phaseName} phase workouts.

ATHLETE: {fitnessDesc}
GOALS: {goalsDesc}
METHODOLOGY: {methodDesc}

{scheduleContext}
WEEKLY TARGETS FOR THIS PHASE:
{weekTargets}

{(goals.Count > 1 ? "MIXED PLAN: include BOTH Run and Ride workouts each week, split volume proportionally.\n" : $"SINGLE SPORT: ALL workouts must be {goals[0].SportType} only. Do NOT include any other sport.\n")}
Generate exactly {phaseWeeks.Count} weeks with exactly 7 workouts each. Respect the volume targets. No markdown.";

        var resp = await _chatClient.CompleteChatAsync(
            [new SystemChatMessage(systemPrompt), new UserChatMessage(userPrompt)],
            new ChatCompletionOptions { Temperature = 0.4f });

        var json = CleanJson(resp.Value.Content[0].Text);
        _logger.LogInformation("{Phase} phase workouts JSON ({Len} chars)", phaseName, json.Length);

        var output = JsonSerializer.Deserialize<PhaseWorkoutsOutput>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException($"Failed to parse {phaseName} workouts");

        return ConvertToWorkouts(output, phaseWeeks, startDate, goals[0].SportType, goals.Count == 1, schedule);
    }

    private List<Workout> ConvertToWorkouts(PhaseWorkoutsOutput output, List<MacroPlanWeek> phaseWeeks,
        DateTime startDate, SportType defaultSport, bool singleSport, SchedulePreferences schedule)
    {
        var workouts = new List<Workout>();

        foreach (var weekOutput in output.Weeks)
        {
            var macroWeek = phaseWeeks.FirstOrDefault(w => w.Week == weekOutput.Week);
            if (macroWeek == null) continue;
            Enum.TryParse<TrainingPhase>(macroWeek.Phase, true, out var phase);
            var weekStart = startDate.AddDays((macroWeek.Week - 1) * 7);

            // Parse AI workouts into a typed pool (ignore AI day assignments — we assign deterministically)
            var pool = weekOutput.Workouts.Select(ai =>
            {
                Enum.TryParse<WorkoutType>(ai.Type, true, out var wtype);
                // If single sport goal, force all workouts to that sport regardless of AI output
                var sport = singleSport ? defaultSport
                    : ai.Sport?.Equals("Ride", StringComparison.OrdinalIgnoreCase) == true
                        ? SportType.Ride : defaultSport;
                return (sport, wtype, ai.Title ?? "", ai.Description ?? "",
                    km: wtype == WorkoutType.Rest ? (double?)null : ai.DistanceKm,
                    mins: ai.DurationMinutes, pace: ai.TargetPace);
            }).ToList();

            // Deterministic day assignment using schedule preferences
            var assigned = AssignWeekDays(pool, macroWeek.Week, phase, weekStart, defaultSport, schedule);
            workouts.AddRange(assigned);
        }

        // Fill any missing weeks entirely
        foreach (var macroWeek in phaseWeeks)
        {
            if (workouts.Any(w => w.WeekNumber == macroWeek.Week)) continue;
            Enum.TryParse<TrainingPhase>(macroWeek.Phase, true, out var phase);
            var weekStart = startDate.AddDays((macroWeek.Week - 1) * 7);
            var emptyPool = new List<(SportType sport, WorkoutType wtype, string title, string desc,
                double? km, int? mins, string? pace)>();
            workouts.AddRange(AssignWeekDays(emptyPool, macroWeek.Week, phase, weekStart, defaultSport, schedule));
        }

        return workouts;
    }

    /// <summary>
    /// Deterministic day assignment. The AI gives us workouts per week as an unordered pool.
    /// We place them on specific days following schedule preferences:
    ///   1. Non-available days → Rest
    ///   2. PreferredLongRunDay → Long run/ride
    ///   3. ClubTrainingDay → Club workout type
    ///   4. Remaining available days → fill from pool (prioritize: Intervals, Tempo, Easy, Recovery)
    ///   5. Excess days beyond MaxSessionsPerWeek → Rest
    /// </summary>
    private List<Workout> AssignWeekDays(
        List<(SportType sport, WorkoutType wtype, string title, string desc, double? km, int? mins, string? pace)> pool,
        int weekNumber, TrainingPhase phase, DateTime weekStart,
        SportType defaultSport, SchedulePreferences schedule)
    {
        var slots = new (SportType sport, WorkoutType wtype, string title, string desc, double? km, int? mins, string? pace)?[7];
        var usedFromPool = new bool[pool.Count];

        // Helper: find first unused pool item matching predicate
        int FindInPool(Func<(SportType sport, WorkoutType wtype, string title, string desc, double? km, int? mins, string? pace), bool> pred)
        {
            for (int i = 0; i < pool.Count; i++)
                if (!usedFromPool[i] && pred(pool[i])) return i;
            return -1;
        }

        (SportType, WorkoutType, string, string, double?, int?, string?) TakeFromPool(int idx)
        {
            usedFromPool[idx] = true;
            return pool[idx];
        }

        // STEP 1: Non-available days → Rest
        for (int d = 0; d < 7; d++)
        {
            if (!schedule.AvailableDays[d])
                slots[d] = (defaultSport, WorkoutType.Rest, $"W{weekNumber} - Rest", "Rest day", null, null, null);
        }

        // STEP 2: PreferredLongRunDay → Long workout
        var longDay = schedule.PreferredLongRunDay;
        if (slots[longDay] == null) // not already rest
        {
            var idx = FindInPool(x => x.wtype == WorkoutType.Long && x.sport == SportType.Run);
            if (idx < 0) idx = FindInPool(x => x.wtype == WorkoutType.Long);
            if (idx >= 0)
                slots[longDay] = TakeFromPool(idx);
            else
            {
                // No Long in pool — create a generic one
                var anyLong = pool.Where((_, i) => !usedFromPool[i]).OrderByDescending(x => x.km ?? 0).FirstOrDefault();
                if (anyLong != default)
                {
                    var li = pool.IndexOf(anyLong);
                    if (li >= 0 && !usedFromPool[li]) slots[longDay] = TakeFromPool(li);
                }
                slots[longDay] ??= (defaultSport, WorkoutType.Long, $"W{weekNumber} - Long Run", "Long run — steady easy pace", null, null, null);
            }
        }

        // STEP 3: ClubTrainingDay → Club workout
        if (schedule.ClubTrainingDay.HasValue)
        {
            var clubDay = schedule.ClubTrainingDay.Value;
            if (slots[clubDay] == null)
            {
                var clubType = schedule.ClubTrainingType ?? WorkoutType.Intervals;
                var idx = FindInPool(x => x.wtype == clubType);
                if (idx < 0) idx = FindInPool(x => x.wtype == WorkoutType.Intervals || x.wtype == WorkoutType.Tempo);
                if (idx >= 0)
                {
                    var item = TakeFromPool(idx);
                    // Override type to match club workout type
                    slots[clubDay] = (item.Item1, clubType, item.Item3, item.Item4, item.Item5, item.Item6, item.Item7);
                }
                else
                    slots[clubDay] = (defaultSport, clubType, $"W{weekNumber} - Club {clubType}", "Club training session", null, null, null);
            }
        }

        // STEP 4: Count how many training slots remain
        var filledTrainingSlots = Enumerable.Range(0, 7).Count(d => slots[d] != null && slots[d]!.Value.wtype != WorkoutType.Rest);
        var remainingSlots = schedule.MaxSessionsPerWeek - filledTrainingSlots;

        // STEP 5: Fill remaining available days from pool, prioritizing quality sessions
        var priorityOrder = new[] { WorkoutType.Intervals, WorkoutType.Tempo, WorkoutType.Easy, WorkoutType.Recovery };
        for (int d = 0; d < 7; d++)
        {
            if (slots[d] != null) continue;
            if (remainingSlots <= 0)
            {
                // Exceeded max sessions — rest
                slots[d] = (defaultSport, WorkoutType.Rest, $"W{weekNumber} - Rest", "Rest day", null, null, null);
                continue;
            }

            // Try to find a matching workout from the pool
            int idx = -1;
            foreach (var pType in priorityOrder)
            {
                idx = FindInPool(x => x.wtype == pType);
                if (idx >= 0) break;
            }
            // Fallback: take any non-rest, non-long workout
            if (idx < 0) idx = FindInPool(x => x.wtype != WorkoutType.Rest && x.wtype != WorkoutType.Long && x.wtype != WorkoutType.Race);
            // Fallback: take anything
            if (idx < 0) idx = FindInPool(x => x.wtype != WorkoutType.Rest);

            if (idx >= 0)
            {
                slots[d] = TakeFromPool(idx);
                remainingSlots--;
            }
            else
            {
                // Pool exhausted — fill with Easy
                slots[d] = (defaultSport, WorkoutType.Easy, $"W{weekNumber} - Easy", "Easy run", null, null, null);
                remainingSlots--;
            }
        }

        // Build workout objects
        var workouts = new List<Workout>();
        string[] dayLabels = { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" };
        _logger.LogInformation("Week {W} assigned: {Assignment}", weekNumber,
            string.Join(", ", Enumerable.Range(0, 7).Select(d => $"{dayLabels[d]}={slots[d]?.wtype ?? WorkoutType.Rest}")));

        for (int d = 0; d < 7; d++)
        {
            var s = slots[d] ?? (defaultSport, WorkoutType.Rest, $"W{weekNumber} - Rest", "Rest day", null, null, null);
            workouts.Add(new Workout
            {
                ScheduledDate = weekStart.AddDays(d),
                SportType = s.sport,
                WorkoutType = s.wtype,
                Phase = phase,
                WeekNumber = weekNumber,
                DayOfWeek = d,
                Title = string.IsNullOrEmpty(s.title) ? $"W{weekNumber} - {s.wtype}" : s.title,
                Description = s.desc ?? "",
                TargetDistanceKm = s.km,
                TargetDurationMinutes = s.mins,
                TargetPace = s.pace,
                IsCompleted = false
            });
        }
        return workouts;
    }

    // ═══════════════════════════════════════════════════════════════
    // STEP 4: AI Coach Description
    // ═══════════════════════════════════════════════════════════════

    private async Task<string?> Step4_GenerateDescription(
        List<Goal> goals, FitnessMetrics metrics,
        TrainingMethodology methodology, int totalWeeks,
        List<Workout> workouts, MacroPlanOutput macroPlan,
        SchedulePreferences schedule, string language)
    {
        try
        {
            var totalDist = workouts.Sum(w => w.TargetDistanceKm ?? 0);
            var phaseSummary = string.Join(", ", workouts.GroupBy(w => w.Phase)
                .Select(g => $"{g.Key}: {g.Count(x => x.WorkoutType != WorkoutType.Rest)} sessions"));
            var goalsText = string.Join(", ", goals.Select(g =>
                $"{g.SportType} {g.TargetDistanceKm}km" +
                (g.TargetTime.HasValue ? $" in {g.TargetTime.Value:h\\:mm\\:ss}" : "")));
            var methodName = TrainingMethodologyInfo.GetDisplayName(methodology);
            var dayNames = SchedulePreferences.DayNames;

            var scheduleDesc = $"Long run/ride on {dayNames[schedule.PreferredLongRunDay]}. " +
                $"{schedule.MaxSessionsPerWeek} sessions/week.";
            if (schedule.ClubTrainingDay.HasValue)
                scheduleDesc += $" Club {schedule.ClubTrainingType?.ToString() ?? "training"} on {dayNames[schedule.ClubTrainingDay.Value]}.";

            var peakVolumeWeek = macroPlan.Weeks.OrderByDescending(w => w.VolumeKm).FirstOrDefault();
            var volumeProgression = $"Starting at {macroPlan.Weeks.First().VolumeKm:F0}km/week, " +
                $"peaking at {peakVolumeWeek?.VolumeKm:F0}km/week (week {peakVolumeWeek?.Week}), " +
                $"tapering to {macroPlan.Weeks.Last().VolumeKm:F0}km/week.";

            var prompt = $@"Write a personalized coaching explanation for this training plan.

ATHLETE: {metrics.AverageWeeklyDistanceKm:F1} km/week average, {Pace(metrics.AveragePaceSecsPerKm)}/km pace, trend: {metrics.WeeklyDistanceTrend:+0.0;-0.0}%
GOALS: {goalsText}
METHODOLOGY: {methodName}
PLAN SUMMARY: {totalWeeks} weeks, {totalDist:F0} km total, {phaseSummary}
VOLUME: {volumeProgression}
PERIODIZATION REASONING: {macroPlan.Reasoning}
SCHEDULE: {scheduleDesc}

Write 5-6 paragraphs covering:
1) Why this methodology was chosen and how it fits the athlete's profile and goals
2) Phase structure: what happens in Base, Build, Peak, Taper — with specific week ranges
3) Volume progression: how weekly distance builds, when recovery weeks occur, peak volume
4) Key workout types and their purpose (why intervals, tempo, long runs matter for this goal)
5) Weekly schedule rationale (why certain workouts are placed on certain days)
6) Injury prevention, recovery tips, and signs to watch for overtraining

Be encouraging but scientifically grounded. Reference specific training principles.
{(language == "hu" ? "\nWRITE ENTIRELY IN HUNGARIAN (Magyar nyelven). Use Hungarian sports terminology." : "")}";

            var sysMsg = language == "hu"
                ? "Expert endurance coach. Write in Hungarian."
                : "Expert endurance coach.";
            var resp = await _chatClient.CompleteChatAsync(
                [new SystemChatMessage(sysMsg), new UserChatMessage(prompt)],
                new ChatCompletionOptions { Temperature = 0.5f });
            return resp.Value.Content[0].Text.Trim();
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Description generation failed"); return null; }
    }

    // ═══════════════════════════════════════════════════════════════
    // HELPERS
    // ═══════════════════════════════════════════════════════════════

    private static string GetPhaseGuidance(string phase, TrainingMethodology methodology) => phase switch
    {
        "Base" => methodology switch
        {
            TrainingMethodology.Polarized =>
                "  - 85-90% of sessions at easy pace (Z1-Z2). Only 1-2 strides or light fartlek sessions per week.\n" +
                "  - Focus: aerobic base, running economy, injury-proof tissues.",
            TrainingMethodology.Pyramidal =>
                "  - Majority easy runs. Introduce 1-2 moderate tempo sessions per week.\n" +
                "  - Focus: progressive long run distance, build overall volume safely.",
            TrainingMethodology.Threshold =>
                "  - Begin with easy base, introduce sweet-spot/tempo sessions early.\n" +
                "  - Focus: build lactate threshold capacity from week 1.",
            TrainingMethodology.HighVolume =>
                "  - All easy mileage. Volume is king. Maximize weekly distance at conversational pace.\n" +
                "  - Focus: build the largest aerobic engine possible.",
            TrainingMethodology.BlockPeriodization =>
                "  - Accumulation block: high volume, low intensity. Build the aerobic foundation.\n" +
                "  - Focus: volume loading with minimal intensity stress.",
            _ => "  - Build aerobic base with progressive volume increases."
        },
        "Build" => methodology switch
        {
            TrainingMethodology.Polarized =>
                "  - 80% easy, 20% hard (intervals, VO2max). Skip moderate/tempo work.\n" +
                "  - Key sessions: VO2max intervals (3-5min repeats), tempo fartlek. Keep easy days truly easy.",
            TrainingMethodology.Pyramidal =>
                "  - Increase threshold work to 2-3 sessions/week. Add some high-intensity intervals.\n" +
                "  - Key sessions: tempo runs, progressive long runs, threshold intervals.",
            TrainingMethodology.Threshold =>
                "  - 3-4 threshold sessions per week. Maximize time at lactate threshold.\n" +
                "  - Key sessions: tempo runs, cruise intervals, sweet spot rides.",
            TrainingMethodology.HighVolume =>
                "  - Transition from pure volume to hill resistance and fartlek.\n" +
                "  - Key sessions: hill repeats, fartlek, maintaining high volume.",
            TrainingMethodology.BlockPeriodization =>
                "  - Transmutation block: concentrate on threshold/tempo quality.\n" +
                "  - Key sessions: 2-3 threshold workouts per week, maintain base volume.",
            _ => "  - Increase intensity while maintaining volume."
        },
        "Peak" => methodology switch
        {
            TrainingMethodology.Polarized =>
                "  - Highest proportion of hard sessions (but still ~80/20). Race-pace specificity.\n" +
                "  - Key sessions: race-pace intervals, VO2max repeats, race simulation.",
            TrainingMethodology.Pyramidal =>
                "  - Peak intensity with race-specific sessions. Volume plateaus or slightly decreases.\n" +
                "  - Key sessions: race-pace tempo, sharpening intervals.",
            TrainingMethodology.Threshold =>
                "  - Peak threshold work. Add race-pace specificity.\n" +
                "  - Key sessions: extended tempo at goal pace, race simulations.",
            TrainingMethodology.HighVolume =>
                "  - Sharpening phase: anaerobic intervals, race-pace work. Volume decreases.\n" +
                "  - Key sessions: speed work, race-pace intervals, time trials.",
            TrainingMethodology.BlockPeriodization =>
                "  - Realization block: race-specific intensity, reduced volume.\n" +
                "  - Key sessions: race-pace repeats, sharpening intervals.",
            _ => "  - Race-specific intensity with tapering volume."
        },
        "Taper" =>
            "  - Reduce volume 40-60% from peak. MAINTAIN intensity (shorter intervals, fewer reps).\n" +
            "  - 1-2 short, sharp sessions per week. Extra rest. Carb loading final 3 days if >21km.\n" +
            "  - Final week: very light 2-3 runs, rest 2 days before race.",
        _ => "  - Balanced training week."
    };

    private static int PhaseOrder(string phase) => phase switch
    {
        "Base" => 0, "Build" => 1, "Peak" => 2, "Taper" => 3, _ => 4
    };

    private static string CleanJson(string text)
    {
        var json = text.Trim();
        if (json.StartsWith("```"))
        {
            var lines = json.Split('\n');
            json = string.Join('\n', lines.Skip(1));
            if (json.EndsWith("```"))
                json = json[..^3].Trim();
        }
        return json;
    }

    private static string Pace(double secsPerKm) => $"{(int)(secsPerKm / 60)}:{(int)(secsPerKm % 60):D2}";

    // ═══════════════════════════════════════════════════════════════
    // FALLBACKS (no AI)
    // ═══════════════════════════════════════════════════════════════

    private MacroPlanOutput BuildFallbackMacroPlan(FitnessMetrics metrics, int totalWeeks)
    {
        var weeks = new List<MacroPlanWeek>();
        for (int w = 1; w <= totalWeeks; w++)
        {
            var pct = (double)w / totalWeeks;
            var phase = pct < 0.35 ? "Base" : pct < 0.65 ? "Build" : pct < 0.85 ? "Peak" : "Taper";
            var isRecovery = w % 4 == 0 && phase != "Taper";
            var volumeMultiplier = phase switch
            {
                "Base" => 1.0 + (w - 1) * 0.05,
                "Build" => 1.3 + (w - (int)(totalWeeks * 0.35)) * 0.04,
                "Peak" => 1.5,
                "Taper" => 0.7 - (w - (int)(totalWeeks * 0.85)) * 0.1,
                _ => 1.0
            };
            if (isRecovery) volumeMultiplier *= 0.75;

            weeks.Add(new MacroPlanWeek
            {
                Week = w,
                Phase = phase,
                VolumeKm = Math.Round(metrics.AverageWeeklyDistanceKm * volumeMultiplier, 1),
                FocusNote = isRecovery ? "Recovery week" : $"{phase} phase",
                IsRecoveryWeek = isRecovery
            });
        }
        return new MacroPlanOutput { Weeks = weeks, Reasoning = "Fallback plan: standard periodization." };
    }

    private List<Workout> BuildFallbackWorkouts(SportType sport, FitnessMetrics metrics,
        int totalWeeks, DateTime startDate, SchedulePreferences schedule)
    {
        var macroPlan = BuildFallbackMacroPlan(metrics, totalWeeks);
        var workouts = new List<Workout>();
        var availableDays = schedule.GetAvailableDayIndices();

        for (int w = 0; w < totalWeeks; w++)
        {
            var macroWeek = macroPlan.Weeks[w];
            Enum.TryParse<TrainingPhase>(macroWeek.Phase, true, out var phase);
            var weekDist = macroWeek.VolumeKm;
            var weekStart = startDate.AddDays(w * 7);

            for (int d = 0; d < 7; d++)
            {
                WorkoutType type;
                double pct;
                string desc;

                if (!availableDays.Contains(d))
                {
                    type = WorkoutType.Rest; pct = 0; desc = "Rest day";
                }
                else if (d == schedule.PreferredLongRunDay)
                {
                    type = WorkoutType.Long; pct = 0.30; desc = "Long run — steady easy pace";
                }
                else if (schedule.ClubTrainingDay.HasValue && d == schedule.ClubTrainingDay.Value)
                {
                    type = schedule.ClubTrainingType ?? WorkoutType.Intervals;
                    pct = 0.15; desc = "Club training session";
                }
                else
                {
                    // Distribute remaining types across available days
                    var remainingTypes = new[] { WorkoutType.Easy, WorkoutType.Tempo, WorkoutType.Easy, WorkoutType.Recovery };
                    var dayIndex = availableDays.IndexOf(d);
                    type = remainingTypes[dayIndex % remainingTypes.Length];
                    pct = type == WorkoutType.Tempo ? 0.15 : 0.10;
                    desc = type == WorkoutType.Tempo ? "Tempo run" : type == WorkoutType.Recovery ? "Recovery run" : "Easy run";
                }

                workouts.Add(new Workout
                {
                    ScheduledDate = weekStart.AddDays(d),
                    SportType = sport,
                    WorkoutType = type,
                    Phase = phase,
                    WeekNumber = w + 1,
                    DayOfWeek = d,
                    Title = $"W{w + 1} - {type}",
                    Description = desc,
                    TargetDistanceKm = type == WorkoutType.Rest ? null : Math.Round(weekDist * pct, 1),
                    IsCompleted = false
                });
            }
        }
        return workouts;
    }
}
