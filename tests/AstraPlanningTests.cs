using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TrainerApp.Data;
using TrainerApp.Models;
using TrainerApp.Services;
using Xunit;

namespace TrainerApp.Tests;

public class AstraPlanningTests
{
    const string Origin = "https://ta-ai-api52kum.cognitiveservices.azure.com";
    const string TestNote = "Week two builds on your usual week; the taper leaves more recovery.";
    static string Reply(string text, string model = "gpt-6.2-astra-2026-11-17", string stop = "stop") =>
        JsonSerializer.Serialize(new { model, choices = new[] { new { finish_reason = stop, message = new { content = text } } } });

    sealed class Capture(Func<HttpResponseMessage> respond, Func<HttpResponseMessage>? review = null) : HttpMessageHandler
    {
        public readonly List<JsonElement> Requests = [], Reviews = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal(Origin + "/openai/v1/chat/completions", req.RequestUri?.AbsoluteUri);
            Assert.Equal("test-credential", Assert.Single(req.Headers.GetValues("api-key")));
            var raw = await req.Content!.ReadAsStringAsync(ct);
            Assert.DoesNotContain("private-marker", raw);
            Assert.DoesNotContain("test-credential", raw);
            using var json = JsonDocument.Parse(raw);
            var request = json.RootElement;
            // The plan review (an elite-coach brief returning JSON changes) reasons over the whole calendar.
            bool isReview = request.GetProperty("messages")[0].GetProperty("content").GetString()!.StartsWith("You are an elite endurance coach", StringComparison.Ordinal);
            Assert.Equal("gpt-6.2-astra", request.GetProperty("model").GetString());
            Assert.Equal("medium", request.GetProperty("reasoning_effort").GetString());
            Assert.Equal(isReview ? 12000 : 4000, request.GetProperty("max_completion_tokens").GetInt32());
            Assert.Equal("system", request.GetProperty("messages")[0].GetProperty("role").GetString());
            Assert.Equal("user", request.GetProperty("messages")[1].GetProperty("role").GetString());
            (isReview ? Reviews : Requests).Add(request.Clone());
            return isReview && review != null ? review() : respond();
        }
    }

    sealed class DbFactory(DbContextOptions<AppDbContext> opts) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(opts);
    }

    static AzureOpenAISettings Config()
    {
        // The real appsettings default must win over the obsolete router selector, not endpoint/key.
        return new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory).AddJsonFile("appsettings.json")
            .AddInMemoryCollection(new Dictionary<string, string?> {
                ["AzureOpenAI:Endpoint"] = Origin, ["AzureOpenAI:ApiKey"] = "test-credential",
                ["AzureOpenAI:DeploymentName"] = "model-router"
            }).Build().GetSection("AzureOpenAI").Get<AzureOpenAISettings>()!;
    }

    static TrainingPlanGenerator Planner(HttpClient client, DbFactory factory, AzureOpenAISettings config) =>
        new(factory, new AstraPlanningCoach(client, Options.Create(config), NullLogger<AstraPlanningCoach>.Instance));

    static DbFactory Open(SqliteConnection conn)
    {
        conn.Open();
        return new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(conn).Options);
    }

    static Goal Event(int id, SportType sport, int weeks, int usualMinutes) => new()
    {
        Id = id, UserId = 1, Name = "private-marker: goal title", SportType = sport,
        TargetDistanceKm = sport == SportType.Run ? 10 : 40,
        EventDate = RaceCalendar.Monday(DateTime.Today).AddDays(weeks * 7 + 6),
        UsualSessions = 3, WeeklyMinutes = usualMinutes, LongestMinutes = 75, BaseWeeks = 30,
        LongestKm = sport == SportType.Run ? 12 : 40
    };

    static async Task Seed(AppDbContext db, params Goal[] goals)
    {
        await db.Database.EnsureCreatedAsync();
        db.Users.AddRange(new AppUser { Id = 1, StravaAthleteId = 987654321, FirstName = "private-marker: athlete",
                AccessToken = "private-marker: token" }, new AppUser { Id = 2, StravaAthleteId = 123456789 });
        db.Activities.Add(new Activity { UserId = 1, StravaActivityId = 987654322, Name = "private-marker: activity",
            MovingTimeSeconds = 987654323, DistanceMeters = 987654324 });
        db.Goals.AddRange(goals);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    static HttpResponseMessage Result(string body, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    static JsonElement Profile(JsonElement req) =>
        JsonSerializer.Deserialize<JsonElement>(req.GetProperty("messages")[1].GetProperty("content").GetString()!);

    [Fact]
    public async Task WireRequestUsesChosenMethodManualSportBaselinesAndActualWeeklyCalendar()
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        var factory = Open(conn);
        using var db = factory.CreateDbContext();
        var first = Event(30701, SportType.Run, 12, 180);
        first.TargetTime = TimeSpan.FromMinutes(60); first.RecentResultMinutes = 62;
        var later = Event(30702, SportType.Run, 16, 200);
        var ride = Event(30703, SportType.Ride, 14, 220);
        await Seed(db, first, later, ride);
        var prefs = new SchedulePreferences { MaxMinutesPerWeek = 320, MaxSessionsPerWeek = 4,
            OtherSportMinutesPerWeek = 999, MethodChoices = { [first.Id] = TrainingMethodology.EasyFoundation },
            CrossTraining = [new(2, CrossSport.Pilates, 30, 3)] };
        var capture = new Capture(() => Result(Reply(TestNote)));
        using var http = new HttpClient(capture);
        var planner = Planner(http, factory, Config());
        await planner.GenerateAsync(1, [first.Id, later.Id, ride.Id], prefs, "hu", true, false);

        Assert.Equal(3, capture.Requests.Count);
        var reviewText = Assert.Single(capture.Reviews).GetProperty("messages")[1].GetProperty("content").GetString()!;
        foreach (var secret in new[] { "98765432", "30701", "30702", "30703" }) Assert.DoesNotContain(secret, reviewText);
        var req = Assert.Single(capture.Requests, r => Profile(r).GetProperty("race").GetProperty("targetMinutes").ValueKind == JsonValueKind.Number);
        Assert.Contains("Hungarian", req.GetProperty("messages")[0].GetProperty("content").GetString());
        var profile = Profile(req);
        foreach (var secret in new[] { "98765432", "30701", "30702", "30703", "999", "private-marker" })
            Assert.DoesNotContain(secret, profile.GetRawText());
        Assert.Equal("EasyFoundation", profile.GetProperty("selectedMethod").GetString());
        var history = profile.GetProperty("athleteEnteredHistoryBySport").EnumerateArray()
            .ToDictionary(b => b.GetProperty("sport").GetString()!, b => b.GetProperty("usualWeeklyMinutes").GetInt32());
        Assert.Equal(2, history.Count); Assert.Equal(180, history["Run"]); Assert.Equal(220, history["Ride"]);
        Assert.Equal(320, profile.GetProperty("futureWeeklyLimitsForAllSports").GetProperty("minutes").GetInt32());
        var reservation = Assert.Single(profile.GetProperty("confirmedWeeklyOtherTraining").EnumerateArray());
        Assert.Equal("Pilates", reservation.GetProperty("sport").GetString()); Assert.Equal(3, reservation.GetProperty("selfRatedEffort").GetInt32());

        var workouts = await db.Workouts.AsNoTracking().Include(w => w.TrainingPlan).ToListAsync();
        var weeks = profile.GetProperty("scheduledWeeksForThisEvent").EnumerateArray().ToArray();
        Assert.Equal(13, weeks.Length);
        foreach (var w in weeks)
        {
            var mon = RaceCalendar.Monday(DateTime.Today).AddDays(7 * (w.GetProperty("week").GetInt32() - 1));
            var scheduled = workouts.Where(s => RaceCalendar.Monday(s.ScheduledDate) == mon).ToList();
            var own = scheduled.Where(s => s.TrainingPlan.GoalId == first.Id).OrderBy(s => s.ScheduledDate).ToList();
            var sent = w.GetProperty("sessionsForThisEvent").EnumerateArray().ToArray();
            Assert.Equal(own.Select(s => s.WorkoutType.ToString()), sent.Select(s => s.GetProperty("kind").GetString()));
            Assert.Equal(own.Select(s => s.TargetDurationMinutes), sent.Select(s => s.GetProperty("plannedMinutes").Deserialize<int?>()));
            var sportTotals = w.GetProperty("jointCalendarBySport").EnumerateArray().ToDictionary(
                x => x.GetProperty("sport").GetString()!, x => x.GetProperty("trainingMinutesExcludingRaces").GetInt32());
            foreach (var sport in Enum.GetValues<SportType>())
                Assert.Equal(scheduled.Where(s => s.SportType == sport && s.WorkoutType is not (WorkoutType.Rest or WorkoutType.Race))
                    .Sum(s => s.TargetDurationMinutes ?? 0), sportTotals.GetValueOrDefault(sport.ToString()));
        }
        var saved = await db.TrainingPlans.SingleAsync(p => p.GoalId == first.Id);
        var note = PlanExplanation.Read(saved.AiDescription);
        Assert.Equal(TrainingMethodology.EasyFoundation, saved.Methodology);
        Assert.Equal(CoachNoteStatus.Available, note.Status); Assert.Equal(TestNote, note.CoachNote);
        Assert.False(string.IsNullOrWhiteSpace(note.LocalRationale)); Assert.DoesNotContain(TestNote, note.LocalRationale);
    }

    [Fact]
    public async Task StravaAggregatesReachAstraWithoutDatesOrActivityDetails()
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        var factory = Open(conn); using var db = factory.CreateDbContext();
        var goal = Event(30801, SportType.Run, 12, 180); await Seed(db, goal);
        var capture = new Capture(() => Result(Reply(TestNote))); using var http = new HttpClient(capture);
        var local=RacePlanningTests.History();
        Assert.Equal(26,local.Activities); // Includes a run from 120 days ago, outside the coach's window.
        Assert.Equal(32,local.Weeks.Count);
        await Planner(http, factory, Config()).GenerateAsync(1, [goal.Id], new() { MaxMinutesPerWeek = 400 }, "hu", true, false, local);
        var sent = Profile(Assert.Single(capture.Requests)).GetProperty("stravaHistoryLast90Days");
        Assert.Equal(25, sent.GetProperty("activityCount").GetInt32());
        Assert.Equal(143, sent.GetProperty("run").GetProperty("minutesPerWeekLast4Weeks").GetInt32());
        Assert.Equal(JsonValueKind.Null, sent.GetProperty("ride").ValueKind);
        Assert.Equal(13, sent.GetProperty("weeklyMinutes").GetArrayLength());
        Assert.Equal(new[] { "Pilates:Easy", "Basketball:Hard" }, sent.GetProperty("recurringOtherTraining").EnumerateArray()
            .Select(r => $"{r.GetProperty("sport")}:{r.GetProperty("intensity")}"));
        Assert.DoesNotContain("2027", sent.GetRawText());
    }

    [Theory]
    [InlineData("declined", CoachNoteStatus.NotRequested, 0)]
    [InlineData("wrong-endpoint", CoachNoteStatus.Unconfigured, 0)]
    [InlineData("wrong-deployment", CoachNoteStatus.Unconfigured, 0)]
    [InlineData("unresolved-secret", CoachNoteStatus.Unconfigured, 0)]
    [InlineData("busy", CoachNoteStatus.Unavailable, 1)]
    [InlineData("timeout", CoachNoteStatus.Unavailable, 1)]
    [InlineData("bad-key", CoachNoteStatus.Error, 1)]
    [InlineData("wrong-model", CoachNoteStatus.Error, 1)]
    [InlineData("truncated", CoachNoteStatus.Error, 1)]
    [InlineData("malformed", CoachNoteStatus.Error, 1)]
    public async Task OptionalCoachNeverRoutesAroundFailureOrBlocksCalendar(string scenario, CoachNoteStatus status, int calls)
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        var factory = Open(conn);
        using var db = factory.CreateDbContext();
        var goal = Event(32101, SportType.Ride, 10, 180);
        await Seed(db, goal);
        var settings = Config();
        if (scenario == "wrong-endpoint") settings.Endpoint = "https://other.cognitiveservices.azure.com";
        if (scenario == "wrong-deployment") settings.PlanningDeploymentName = "model-router";
        if (scenario == "unresolved-secret") settings.ApiKey = "@Microsoft.KeyVault(SecretUri=unresolved)";
        var capture = new Capture(() => scenario switch {
            "busy" => Result("", HttpStatusCode.TooManyRequests), "bad-key" => Result("", HttpStatusCode.Unauthorized),
            "timeout" => throw new TaskCanceledException(),
            "wrong-model" => Result(Reply(TestNote, "gpt-5.6-luna")), "truncated" => Result(Reply(TestNote, stop: "length")),
            _ => Result("malformed") });
        using var http = new HttpClient(capture);
        var prefs = new SchedulePreferences { MaxMinutesPerWeek = 260,
            OtherSportMinutesPerWeek = scenario switch { "bad-key" => null, "truncated" => 0, _ => 55 } };
        await Planner(http, factory, settings).GenerateAsync(1, [goal.Id], prefs, "en", scenario != "declined", false);

        Assert.Equal(calls, capture.Requests.Count);
        Assert.Equal(calls, capture.Reviews.Count);
        if (calls > 0) {
            var history = Profile(capture.Requests[0]).GetProperty("athleteEnteredHistoryBySport").EnumerateArray();
            if (prefs.OtherSportMinutesPerWeek is int minutes)
                Assert.Equal(minutes, Assert.Single(history, h => h.GetProperty("sport").GetString() == "Run").GetProperty("usualWeeklyMinutes").GetInt32());
            else
                Assert.DoesNotContain(history, h => h.GetProperty("sport").GetString() == "Run");
        }
        Assert.True(await db.Workouts.AnyAsync(w => w.WorkoutType == WorkoutType.Race));
        var note = PlanExplanation.Read((await db.TrainingPlans.SingleAsync()).AiDescription);
        Assert.Equal(status, note.Status); Assert.Null(note.CoachNote); Assert.False(string.IsNullOrWhiteSpace(note.LocalRationale));
    }

    [Fact]
    public async Task AiReviewChangesTheCalendarOnlyWithinSafetyLimitsAndIsSaved()
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        var factory = Open(conn); using var db = factory.CreateDbContext();
        var goal = Event(33001, SportType.Run, 18, 200);
        goal.TargetDistanceKm = 42.195; goal.TargetTime = TimeSpan.FromHours(4.5); goal.LongestMinutes = 90; goal.LongestKm = 14;
        await Seed(db, goal);
        var prefs = new SchedulePreferences { MaxMinutesPerWeek = 900, MaxSessionsPerWeek = 6 };
        var plain = RaceCalendar.Preview([goal], prefs, DateTime.Today, true).Workouts[goal.Id];
        double? Long(IEnumerable<Workout> rows, int week) =>
            rows.SingleOrDefault(w => w.WeekNumber == week && w.WorkoutType == WorkoutType.Long)?.TargetDistanceKm;
        int build = plain.First(w => w.WorkoutType == WorkoutType.Long && w.WeekNumber > 4 && w.WeekNumber % 4 != 0 && w.Phase != TrainingPhase.Taper).WeekNumber;
        int cutback = plain.First(w => w.WorkoutType == WorkoutType.Long && w.WeekNumber % 4 == 0).WeekNumber;
        int tempo = plain.First(w => w.WorkoutType is WorkoutType.Tempo or WorkoutType.Intervals).WeekNumber;
        const string summary = "Átnéztem a hosszú futásokat, és egy héten hosszabbat kértem.";
        var changes = JsonSerializer.Serialize(new { changes = new object[] {
            new { @event = 1, week = build, longKm = 45.0 }, new { @event = 1, week = cutback, longKm = 45.0 },
            new { @event = 1, week = tempo, quality = "None" } }, summary });
        var capture = new Capture(() => Result(Reply(TestNote)), () => Result(Reply("```json\n" + changes + "\n```")));
        using var http = new HttpClient(capture);
        await Planner(http, factory, Config()).GenerateAsync(1, [goal.Id], prefs, "hu", true, false);

        Assert.DoesNotContain("33001", Assert.Single(capture.Reviews).GetProperty("messages")[1].GetProperty("content").GetString());
        var saved = await db.Workouts.AsNoTracking().Where(w => w.WorkoutType != WorkoutType.Race).ToListAsync();
        double before = saved.Where(w => w.WorkoutType == WorkoutType.Long && w.WeekNumber < build)
            .Select(w => w.TargetDistanceKm!.Value).Append(goal.LongestKm!.Value).Max();
        Assert.True(Long(saved, build) > Long(plain, build));
        Assert.True(Long(saved, build) <= before + 3);
        Assert.Equal(Long(plain, cutback), Long(saved, cutback));
        Assert.DoesNotContain(saved, w => w.WeekNumber == tempo && w.WorkoutType is WorkoutType.Tempo or WorkoutType.Intervals);
        Assert.Equal(summary, PlanExplanation.Read((await db.TrainingPlans.SingleAsync()).AiDescription).AiReview);
    }

    [Theory]
    [InlineData("""{"changes":[{"event":2,"week":3,"longKm":20}],"summary":"x"}""")]
    [InlineData("""{"changes":[{"event":1,"week":3,"quality":"Sprint"}],"summary":"x"}""")]
    [InlineData("""{"changes":[{"event":1,"week":999,"longKm":20}],"summary":"x"}""")]
    [InlineData("""{"changes":[]}""")]
    [InlineData("Longer runs would help.")]
    public async Task UnusableAiReviewKeepsTheCalculatedCalendar(string answer)
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        var factory = Open(conn); using var db = factory.CreateDbContext();
        var goal = Event(33101, SportType.Run, 12, 180);
        await Seed(db, goal);
        var prefs = new SchedulePreferences { MaxMinutesPerWeek = 400 };
        var plain = RaceCalendar.Preview([goal], prefs, DateTime.Today, true).Workouts[goal.Id];
        var capture = new Capture(() => Result(Reply(TestNote)), () => Result(Reply(answer)));
        using var http = new HttpClient(capture);
        await Planner(http, factory, Config()).GenerateAsync(1, [goal.Id], prefs, "hu", true, false);

        var saved = await db.Workouts.AsNoTracking().OrderBy(w => w.ScheduledDate).ThenBy(w => w.WorkoutType).ToListAsync();
        Assert.Equal(plain.OrderBy(w => w.ScheduledDate).ThenBy(w => w.WorkoutType).Select(w => (w.ScheduledDate, w.WorkoutType, w.TargetDurationMinutes)),
            saved.Select(w => (w.ScheduledDate, w.WorkoutType, w.TargetDurationMinutes)));
        var note = PlanExplanation.Read((await db.TrainingPlans.SingleAsync()).AiDescription);
        Assert.Null(note.AiReview); Assert.Equal(TestNote, note.CoachNote);
    }

    [Fact]
    public async Task CurrentAssessmentUsesSavedWorkoutsAndUpdatesOnlyTheOwnersExplanation()
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        var factory = Open(conn); using var db = factory.CreateDbContext();
        var goal = Event(11, SportType.Run, 12, 180);
        await Seed(db, goal);
        var capture = new Capture(() => Result(Reply("Your recent running base.\n\nWhy this week matters.")));
        using var http = new HttpClient(capture);
        var planner = Planner(http, factory, Config());
        await planner.GenerateAsync(1, [goal.Id], new() { MaxMinutesPerWeek = 300 }, "en", false, false);
        var plan = await db.TrainingPlans.SingleAsync();
        plan.StartDate = RaceCalendar.Monday(DateTime.Today).AddDays(-7);
        db.Workouts.Add(new Workout { TrainingPlanId=plan.Id, SportType=SportType.Run, WorkoutType=WorkoutType.Easy,
            ScheduledDate=plan.StartDate, TargetDurationMinutes=33, IsCompleted=true });
        await db.SaveChangesAsync();
        var before = await db.Workouts.AsNoTracking().OrderBy(w => w.Id).Select(w => new { w.Id, w.ScheduledDate, w.TargetDurationMinutes, w.IsCompleted }).ToListAsync();
        await Assert.ThrowsAsync<PlanInputException>(() => planner.RefreshExplanationAsync(2, plan.Id, false, null, default));
        Assert.Empty(capture.Requests);
        var notes = await planner.RefreshExplanationAsync(1, plan.Id, true, RacePlanningTests.History(), default);
        var profile = Profile(Assert.Single(capture.Requests));
        var progress = profile.GetProperty("diaryProgress");
        Assert.Equal(2, progress.GetProperty("currentWeek").GetInt32());
        Assert.Equal(1, progress.GetProperty("markedCompleteBeforeToday").GetInt32());
        Assert.Equal(33, profile.GetProperty("scheduledWeeksForThisEvent")[0].GetProperty("trainingMinutesForThisEvent").GetInt32());
        Assert.Equal(before, await db.Workouts.AsNoTracking().OrderBy(w => w.Id).Select(w => new { w.Id, w.ScheduledDate, w.TargetDurationMinutes, w.IsCompleted }).ToListAsync());
        Assert.Equal(notes, (await db.TrainingPlans.AsNoTracking().SingleAsync()).AiDescription);
        Assert.Equal(DateOnly.FromDateTime(DateTime.Today), PlanExplanation.Read(notes).AsOf);
        using var offline = new HttpClient(new Capture(() => Result("", HttpStatusCode.ServiceUnavailable)));
        await Assert.ThrowsAsync<PlanInputException>(() => Planner(offline, factory, Config()).RefreshExplanationAsync(1, plan.Id, true, null, default));
        Assert.Equal(notes, (await db.TrainingPlans.AsNoTracking().SingleAsync()).AiDescription);
    }

    [Fact]
    public async Task MismatchedPlanOwnerIsNeverReadIntoGeneration()
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        var factory = Open(conn); using var db = factory.CreateDbContext();
        var goal = Event(30123, SportType.Run, 10, 175); await Seed(db, goal);
        db.TrainingPlans.Add(new TrainingPlan { UserId = 2, GoalId = goal.Id, ManualBaseline = true, AiDescription = "private-marker: old note" });
        await db.SaveChangesAsync();
        var capture = new Capture(() => Result(Reply(TestNote))); using var http = new HttpClient(capture);
        await Assert.ThrowsAsync<PlanInputException>(() => Planner(http, factory, Config()).GenerateAsync(1, [goal.Id],
            new() { MaxMinutesPerWeek = 220 }, "en", true, true));
        Assert.Empty(capture.Requests); Assert.Equal("private-marker: old note", await db.TrainingPlans.Select(p => p.AiDescription).SingleAsync());
        var old = PlanExplanation.Read("local? AI?\nNo known provenance.");
        Assert.Equal(CoachNoteStatus.Legacy, old.Status); Assert.Null(old.CoachNote); Assert.Null(old.LocalRationale); Assert.NotNull(old.LegacyText);
    }

    [Theory]
    [InlineData("observed")]
    [InlineData("invented")]
    [InlineData("wrong-intensity")]
    [InlineData("not-json")]
    [InlineData("unavailable")]
    public async Task RecognitionUsesOnlyRelativeManualEntriesAndReturnsObservedSlotsOrActionableFailure(string scenario)
    {
        var mon = RaceCalendar.Monday(DateTime.Today).AddDays(-14);
        CrossTrainingEntry[] entries = [new(mon, CrossSport.Pilates, 40, 3), new(mon.AddDays(7), CrossSport.Pilates, 40, 3),
            new(mon.AddDays(2), CrossSport.Basketball, 90, 8)];
        var text = scenario switch
        {
            "invented" => """{"slots":[{"day":2,"sport":"Basketball","minutes":90,"effort":8}]}""",
            "wrong-intensity" => """{"slots":[{"day":0,"sport":"Pilates","minutes":40,"effort":8}]}""",
            "not-json" => "Probably Pilates.",
            _ => """{"slots":[{"day":0,"sport":"Pilates","minutes":40,"effort":3}]}"""
        };
        var capture = new Capture(() => scenario == "unavailable" ? Result("", HttpStatusCode.ServiceUnavailable) : Result(Reply(text)));
        using var http = new HttpClient(capture);
        var planner = Planner(http, new(new DbContextOptions<AppDbContext>()), Config());
        if (scenario == "observed")
            Assert.Equal(new CrossTrainingSlot(0, CrossSport.Pilates, 40, 3),
                Assert.Single(await planner.RecognizeCrossTrainingAsync(entries, CancellationToken.None)));
        else
            Assert.Contains("local recognition", (await Assert.ThrowsAsync<PlanInputException>(() =>
                planner.RecognizeCrossTrainingAsync(entries, CancellationToken.None))).Message);
        var profile = Profile(Assert.Single(capture.Requests));
        Assert.Equal(new[] { "samples", "candidates" }, profile.EnumerateObject().Select(p => p.Name));
        var samples = profile.GetProperty("samples").EnumerateArray().ToArray();
        Assert.Equal(new[] { 0, 0, 1 }, samples.Select(s => s.GetProperty("week").GetInt32()));
        Assert.All(samples, s => Assert.Equal(new[] { "sport", "week", "day", "minutes", "effort" }, s.EnumerateObject().Select(p => p.Name)));
        Assert.Equal(8, samples[1].GetProperty("effort").GetInt32());
        Assert.Single(profile.GetProperty("candidates").EnumerateArray());
    }

    [Fact]
    public async Task RecognitionRejectsUnboundedOrUnconfiguredRequestsBeforeNetwork()
    {
        var old = new CrossTrainingEntry(DateTime.Today.AddDays(-60), CrossSport.Other, 40, 6);
        var capture = new Capture(() => Result(Reply("unused"))); using var http = new HttpClient(capture);
        var settings = Config();
        var planner = Planner(http, new(new DbContextOptions<AppDbContext>()), settings);
        await Assert.ThrowsAsync<PlanInputException>(() => planner.RecognizeCrossTrainingAsync([old, old], CancellationToken.None));
        await Assert.ThrowsAsync<PlanInputException>(() => planner.RecognizeCrossTrainingAsync(Enumerable.Repeat(old, 33).ToArray(), CancellationToken.None));
        settings.ApiKey = "";
        var recent = old with { Date = DateTime.Today };
        Assert.Contains("not configured", (await Assert.ThrowsAsync<PlanInputException>(() => planner.RecognizeCrossTrainingAsync(
            [recent, recent with { Date = recent.Date.AddDays(-7) }], CancellationToken.None))).Message);
        Assert.Empty(capture.Requests);
    }
}
