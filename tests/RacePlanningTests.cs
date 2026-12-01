using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TrainerApp.Data;
using TrainerApp.Models;
using TrainerApp.Services;
using Xunit;

namespace TrainerApp.Tests;

public class RacePlanningTests
{
    static readonly DateTime Start=new(2027,1,6); // partial first week
    static Goal Event(SportType sport=SportType.Run, bool timed=false, int id=1) => new() {
        Id=id, Name=sport.ToString(), SportType=sport, EventDate=Start.AddDays(124),
        TargetDistanceKm=sport==SportType.Run ? 42.195 : 120, TargetTime=timed ? TimeSpan.FromMinutes(180) : null,
        UsualSessions=3, WeeklyMinutes=225, LongestMinutes=95, BaseWeeks=20
    };
    static SchedulePreferences Schedule()=>new(){ MaxMinutesPerWeek=320,MaxSessionsPerWeek=3,
        AvailableDays=[false,true,false,true,false,true,false], PreferredLongRunDay=5 };

    [Fact]
    public void CalendarChecklistResumesFromSavedInputsAcrossSelectedUpcomingEvents()
    {
        var old = Event(); old.EventDate = Start;
        var paused = Event(id: 2); paused.IsActive = false;
        Assert.Equal(1, CalendarSetup.From([old, paused], Start).NextStep);
        var race = Event(id: 3); race.BaseWeeks = null;
        Assert.Same(race, CalendarSetup.From([old, paused, race], Start).MissingHistory);
        // A run needs the finish time the athlete would be satisfied with before history is asked for.
        Assert.Equal(1, CalendarSetup.From([race], Start).NextStep);
        race.TargetTime = TimeSpan.FromHours(4.5);
        Assert.Equal(2, CalendarSetup.From([race], Start).NextStep);
        race.BaseWeeks = 12;
        Assert.Equal(3, CalendarSetup.From([race], Start).NextStep);
        race.SchedulePreferencesJson = "{}";
        Assert.Equal(3, CalendarSetup.From([race], Start).NextStep);
        race.SchedulePreferencesJson = Schedule().ToJson();
        Assert.Equal(4, CalendarSetup.From([race], Start).NextStep);
        Assert.Equal(3, CalendarSetup.From([race, Event(timed: true, id: 4)], Start).NextStep);
    }

    [Theory]
    [InlineData(SportType.Run,false,"hu")]
    [InlineData(SportType.Ride,false,"en")]
    [InlineData(SportType.Run,true,"en")]
    [InlineData(SportType.Ride,true,"hu")]
    public void WholeCycleHonorsHistoryScheduleAndTaper(SportType sport,bool timed,string language)
    {
        var goal=Event(sport,timed); var prefs=Schedule();
        var advice=RaceAdvisor.Assess(goal,prefs,Start,language=="hu");
        Assert.Equal(timed?TrainingMethodology.Pyramidal:TrainingMethodology.EasyFoundation,advice.Method);
        Assert.True(advice.Alternatives.Count>=2);
        var training=RaceCalendar.Build([goal],prefs,Start,language=="hu")[1];
        var race=Assert.Single(training,w=>w.WorkoutType==WorkoutType.Race);
        Assert.Equal(goal.EventDate,race.ScheduledDate);
        Assert.All(training,w=>{Assert.Equal(sport,w.SportType);Assert.InRange(w.ScheduledDate,Start,goal.EventDate);});
        Assert.Equal(training.Count,training.Select(w=>w.ScheduledDate).Distinct().Count());
        var ordinary=training.Where(w=>w!=race).ToList();
        Assert.All(ordinary,w=>Assert.True(prefs.AvailableDays[w.DayOfWeek] && w.TargetDurationMinutes>0));
        Assert.All(ordinary.Where(w=>w.WorkoutType==WorkoutType.Long),w=>Assert.Equal(5,w.DayOfWeek));
        Assert.True(ordinary.Select(w=>w.Description).Distinct().Count()>=4);
        var weeks=ordinary.GroupBy(w=>RaceCalendar.Monday(w.ScheduledDate)).OrderBy(g=>g.Key).ToList();
        Assert.All(training.GroupBy(w=>RaceCalendar.Monday(w.ScheduledDate)),g=>{
            Assert.True(g.Count()<=3); Assert.True(g.Sum(w=>w.TargetDurationMinutes??0)<=320); });
        Assert.True(weeks[^1].Sum(w=>w.TargetDurationMinutes)<weeks.Max(g=>g.Sum(w=>w.TargetDurationMinutes)));
        Assert.Contains(ordinary,w=>w.Phase==TrainingPhase.Taper);
        if (!timed) Assert.DoesNotContain(ordinary,w=>w.WorkoutType is WorkoutType.Tempo or WorkoutType.Intervals);
    }

    // Six weeks of Monday Pilates, Thursday basketball and two runs, plus rows that must be ignored.
    internal static StravaHistory History()
    {
        var today = new DateTime(2027, 3, 14); // Sunday: the last four weeks are whole weeks
        var rows = new List<StravaHistoryActivity>
        {
            new("Tennis", today.AddDays(-11).AddHours(10), 0, 3600, null, null, 0, null),
            new("Run", today.AddDays(-120), 10000, 3600, null, null, 0, null),
            new("Walk", today.AddHours(-2), 100, 30, null, null, 0, null)
        };
        for (int w = 0; w < 6; w++)
        {
            var mon = StravaHistory.Monday(today).AddDays(-7 * w);
            rows.Add(new("Pilates", mon.AddHours(18), 0, 40 * 60, null, null, 0, null));
            rows.Add(new("Run", mon.AddDays(1).AddHours(7), 8000, 48 * 60, null, null, 0, null));
            rows.Add(new("Basketball", mon.AddDays(3).AddHours(19), 0, 90 * 60, null, null, 0, null));
            rows.Add(new("Run", mon.AddDays(5).AddHours(8), 15000, 95 * 60, null, null, 0, null));
        }
        return StravaHistory.Build(rows, today, false);
    }

    [Fact]
    public void StravaHistoryFindsRecurringOtherTrainingAndRunBaseline()
    {
        var h = History();
        Assert.Equal(26, h.Activities);
        Assert.Equal(32, h.Weeks.Count);
        Assert.Collection(h.Routines,
            r => { Assert.Equal(new CrossTrainingSlot(0, CrossSport.Pilates, 40, 3), r.Slot); Assert.Equal(Intensity.Easy, r.Intensity); Assert.Equal(6, r.Weeks); },
            r => { Assert.Equal(new CrossTrainingSlot(3, CrossSport.Basketball, 90, 9), r.Slot); Assert.Equal(Intensity.Hard, r.Intensity); });
        Assert.True(h.Run.Recent);
        Assert.Equal((143, 23.0, 2.0, 95, 6, (int?)373),
            (h.Run.MinutesPerWeek, h.Run.KmPerWeek, h.Run.SessionsPerWeek, h.Run.LongestMinutes, h.Run.RegularWeeks, h.Run.PaceSecondsPerKm));
        Assert.Equal(0, h.Ride.Sessions);
        Assert.Equal(145, h.OtherMinutesPerWeek);
        Assert.Equal(SportType.Run, h.Mix[0].Sport);
        Assert.Equal(13, h.CrossEntries.Count);
        Assert.Equal((143, 130), (h.Weeks[^1].RunMinutes, h.Weeks[^1].OtherMinutes));
    }

    [Fact]
    public void ThirtyTwoWeeksProveConsistencyWithoutInflatingTheStartingLoad()
    {
        var today=new DateTime(2027,3,14);
        var runs=Enumerable.Range(0,32).Select(w=>new StravaHistoryActivity("Run",today.AddDays(-7*w),5000,
            w>=8 ? 9000 : 1800,null,null,0,null)).ToList();
        runs.Add(new("Ride",today.AddDays(-224),50000,7200,null,null,0,null));
        runs.Add(new("Ride",today.AddDays(-223),50000,7200,null,null,0,null));
        var h=StravaHistory.Build(runs,today,false);
        Assert.Equal((32,30,30),(h.Run.RegularWeeks,h.Run.MinutesPerWeek,h.Run.LongestMinutes));
        Assert.Equal(1,h.Ride.Sessions);
        Assert.Equal(150,h.Weeks[0].RunMinutes);
        runs.RemoveAt(16);
        Assert.Equal(16,StravaHistory.Build(runs,today,false).Run.RegularWeeks);
    }

    [Theory]
    [InlineData(SportType.Run)]
    [InlineData(SportType.Ride)]
    public void OlderSportHistoryCanUnlockTheActualBlockCalendarWithoutIncreasingRecentMinutes(SportType sport)
    {
        var today=new DateTime(2027,3,14);
        var rows=Enumerable.Range(0,32).SelectMany(w=>new[]{0,2,4,6}.Select(d=>
            new StravaHistoryActivity(sport.ToString(),today.AddDays(-7*w-d),10000,(d==6?80:50)*60,null,null,0,null))).ToArray();
        var goal=Event(sport);
        goal.TargetDistanceKm=sport==SportType.Run?10:50;
        goal.EventDate=today.AddDays(112);
        var prefs=new SchedulePreferences();
        var method=TrainingMethodology.BlockPeriodization;
        var shortHistory=StravaHistory.Build(rows.Where(r=>r.LocalStart>today.AddDays(-91)).ToArray(),today,false).For(sport);
        var fullHistory=StravaHistory.Build(rows,today,false).For(sport);
        goal.BaseWeeks=shortHistory.RegularWeeks; goal.WeeklyMinutes=shortHistory.MinutesPerWeek;
        goal.LongestMinutes=shortHistory.LongestMinutes; goal.UsualSessions=(int)shortHistory.SessionsPerWeek;
        Assert.False(RaceAdvisor.CanChoose(goal,prefs,today,method));
        Assert.Equal(shortHistory.MinutesPerWeek,fullHistory.MinutesPerWeek);
        goal.BaseWeeks=fullHistory.RegularWeeks;
        Assert.True(RaceAdvisor.CanChoose(goal,prefs,today,method));
        prefs.MethodChoices[goal.Id]=method;
        var built=RaceCalendar.Build([goal],prefs,today,true)[goal.Id];
        Assert.Contains(built,w=>w.WorkoutType==WorkoutType.Tempo);
        Assert.Contains(built,w=>w.WorkoutType==WorkoutType.Intervals);
    }

    [Fact]
    public void RecurringStravaSessionsMoveTheLongDayOnlyWhenRaceSessionsSurvive()
    {
        var goal = Event(); goal.EventDate = Start.AddDays(130); // Sunday
        var routines = History().Routines;
        var open = new SchedulePreferences { MaxMinutesPerWeek = 400, MaxSessionsPerWeek = 6, PreferredLongRunDay = 4 };
        var placed = RaceAdvisor.PlaceRoutines(open, routines, [goal]);
        Assert.Equal(2, placed.Added.Count); Assert.Empty(placed.Skipped);
        Assert.Equal(4, placed.MovedLongDayFrom); Assert.Equal(6, open.PreferredLongRunDay);
        Assert.Equal(routines.Select(r => r.Slot), open.CrossTraining);
        var training = RaceCalendar.Build([goal], open, Start, true)[goal.Id];
        // Fixed sessions thin out near the race; a run may only take a fixed day in a week when that session is off.
        var phases = RaceCalendar.Phases([(goal, RaceAdvisor.Choose(goal, open, Start, true).Method!.Value)], Start);
        Assert.DoesNotContain(training, w => CrossSchedule.Week(RaceCalendar.Monday(w.ScheduledDate), open, phases).Any(s => s.Day == w.DayOfWeek));
        Assert.All(training.Where(w => w.WorkoutType == WorkoutType.Long), w => Assert.Equal(6, w.DayOfWeek));

        var tight = Schedule(); tight.MaxSessionsPerWeek = 4;
        var strength = new HistoryRoutine(new(5, CrossSport.Strength, 45, 5), 4, Intensity.Moderate);
        var skipped = RaceAdvisor.PlaceRoutines(tight, [strength], [goal]);
        Assert.Same(strength, Assert.Single(skipped.Skipped)); Assert.Empty(skipped.Added); Assert.Null(skipped.MovedLongDayFrom);
        Assert.Empty(tight.CrossTraining); Assert.Equal(5, tight.PreferredLongRunDay);
    }

    [Fact]
    public void SuggestedBudgetLeavesRoomForGrowthAndTheLongRehearsal()
    {
        var goal = Event(); goal.EventDate = Start.AddDays(130); // Sunday
        var prefs = new SchedulePreferences { MaxSessionsPerWeek = 6, PreferredLongRunDay = 4 };
        RaceAdvisor.PlaceRoutines(prefs, History().Routines, [goal]);
        Assert.Equal(585, RaceAdvisor.SuggestedBudget(prefs, [goal])); // fixed sessions + room for the marathon's growing long run
        goal.WeeklyMinutes = 60;
        prefs.MaxMinutesPerWeek = RaceAdvisor.SuggestedBudget(prefs, [goal]);
        Assert.Equal(585, prefs.MaxMinutesPerWeek); // a small usual week still needs room for the 32 km peak long run
        Assert.NotNull(RaceAdvisor.Assess(goal, prefs, Start, true).Method);
        goal.TargetTime = TimeSpan.FromMinutes(255);
        prefs.MaxMinutesPerWeek = RaceAdvisor.SuggestedBudget(prefs, [goal]);
        Assert.InRange(prefs.MaxMinutesPerWeek!.Value, 255, 584); // a faster runner covers the same 32 km in fewer minutes
        Assert.NotNull(RaceAdvisor.Assess(goal, prefs, Start, true).Method);
        goal.WeeklyMinutes = null;
        Assert.Null(RaceAdvisor.SuggestedBudget(prefs, [goal]));
    }

    [Fact]
    public void MissingHistoryStopsButAShortRunwayStillPlansWithWarnings()
    {
        var g=Event();g.WeeklyMinutes=null;
        Assert.Null(RaceAdvisor.Assess(g,Schedule(),Start,false).Method);
        Assert.Throws<PlanInputException>(()=>RaceCalendar.Build([g],Schedule(),Start,true));
        g.WeeklyMinutes=30;g.LongestMinutes=30;g.LongestKm=5;g.EventDate=Start.AddDays(13);
        Assert.Equal(TrainingMethodology.EasyFoundation,RaceAdvisor.Assess(g,Schedule(),Start,true).Method);
        var draft=RaceCalendar.Preview([g],Schedule(),Start,true);
        Assert.Contains(draft.Warnings,w=>w.Contains("biztonságosan"));
        Assert.Single(draft.Workouts[g.Id],w=>w.WorkoutType==WorkoutType.Race && w.ScheduledDate==g.EventDate);
    }

    [Theory]
    [InlineData(18,82)]
    [InlineData(20,83)]
    public void ReachableMarathonRehearsalFitsWithoutCuttingRecovery(int weeks,int recentLong)
    {
        var goal=Event(); goal.EventDate=Start.AddDays(weeks*7+4); goal.LongestMinutes=recentLong; goal.WeeklyMinutes=190;
        var prefs=Schedule(); prefs.MaxMinutesPerWeek=380; // a long run may take at most 60 % of the week
        var draft=RaceCalendar.Preview([goal],prefs,Start,true);
        Assert.Contains(draft.Workouts[goal.Id],w=>w.WorkoutType==WorkoutType.Race && w.ScheduledDate==goal.EventDate);
        Assert.DoesNotContain(draft.Warnings,w=>w.Contains("próba") || w.Contains("biztonságosan"));
        var longs=draft.Workouts[goal.Id].Where(w=>w.WorkoutType==WorkoutType.Long).OrderBy(w=>w.ScheduledDate).ToList();
        Assert.Contains(longs,w=>w.TargetDistanceKm>=28 && (goal.EventDate-w.ScheduledDate).Days is >=21 and <=56);
        Assert.True(longs.Single(w=>w.WeekNumber==4).TargetDistanceKm<longs.Single(w=>w.WeekNumber==3).TargetDistanceKm);
        Assert.All(longs.Skip(1),w=>Assert.True(w.TargetDistanceKm<=longs.Where(x=>x.ScheduledDate<w.ScheduledDate).Max(x=>x.TargetDistanceKm)+3));
    }

    [Fact]
    public async Task UnreachableRehearsalStillPlansTheWholeCalendarWithAWarning()
    {
        using var conn=new SqliteConnection("Data Source=:memory:");await conn.OpenAsync();
        var factory=new Factory(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(conn).Options);
        await using var db=factory.CreateDbContext();await db.Database.EnsureCreatedAsync();
        var today=DateTime.Today;
        var goal=Event();goal.UserId=1;goal.EventDate=today.AddDays(70);goal.WeeklyMinutes=72;goal.LongestMinutes=60;goal.UsualSessions=2;
        db.Users.Add(new AppUser{Id=1,StravaAthleteId=100});db.Goals.Add(goal);await db.SaveChangesAsync();
        var prefs=Schedule();
        using var http=new HttpClient();
        var planner=new TrainingPlanGenerator(factory,new AstraPlanningCoach(http,Options.Create(new AzureOpenAISettings()),NullLogger<AstraPlanningCoach>.Instance));
        var draft=RaceCalendar.Preview([goal],prefs,today,true);
        Assert.Contains(draft.Warnings,w=>w.Contains("biztonságosan"));
        await planner.GenerateAsync(1,[goal.Id],prefs,"hu",false,false);
        var plan=await db.TrainingPlans.Include(p=>p.Workouts).SingleAsync();
        var explanation=PlanExplanation.Read(plan.AiDescription);
        Assert.False(explanation.OpeningBlock);
        Assert.Contains(explanation.Warnings,w=>w.Contains("biztonságosan"));
        Assert.False(string.IsNullOrWhiteSpace(explanation.PhasePlan));
        Assert.Equal(goal.EventDate,plan.EndDate);
        Assert.Single(plan.Workouts,w=>w.WorkoutType==WorkoutType.Race && w.ScheduledDate==goal.EventDate);
        Assert.All(plan.Workouts,w=>Assert.InRange(w.ScheduledDate,today,plan.EndDate));
        Assert.Equal(draft.Workouts[goal.Id].Select(w=>(w.ScheduledDate,w.TargetDurationMinutes)),
            plan.Workouts.OrderBy(w=>w.ScheduledDate).Select(w=>(w.ScheduledDate,w.TargetDurationMinutes)));
    }

    [Fact]
    public void MixedEventsShareOneBudgetAndKeepBothRaceDates()
    {
        var run=Event();var ride=Event(SportType.Ride,true,2);ride.EventDate=run.EventDate.AddDays(27);
        var prefs=Schedule();prefs.ClubTrainingDay=3;prefs.ClubTrainingType=WorkoutType.Tempo;
        var rows=RaceCalendar.Build([run,ride],prefs,Start,true).Values.SelectMany(x=>x).ToList();
        Assert.Equal(2,rows.Count(w=>w.WorkoutType==WorkoutType.Race));
        Assert.Equal(rows.Count,rows.Select(w=>w.ScheduledDate).Distinct().Count());
        Assert.All(rows.GroupBy(w=>RaceCalendar.Monday(w.ScheduledDate)),group=>{
            Assert.True(group.Count()<=3); Assert.True(group.Sum(w=>w.TargetDurationMinutes??0)<=320); });
        Assert.Contains(rows,w=>w.SportType==SportType.Ride && w.ScheduledDate<run.EventDate);
        Assert.Contains(rows,w=>w.SportType==SportType.Run && w.WorkoutType==WorkoutType.Long);
        Assert.All(rows.Where(w=>w.WorkoutType==WorkoutType.Tempo),w=>Assert.Equal(prefs.ClubTrainingDay,w.DayOfWeek));
        ride.EventDate=run.EventDate;
        Assert.Throws<PlanInputException>(()=>RaceCalendar.Build([run,ride],prefs,Start,false));
    }

    private sealed class Factory(DbContextOptions<AppDbContext> options): IDbContextFactory<AppDbContext>
    { public AppDbContext CreateDbContext()=>new(options); }

    [Fact]
    public void ClubReceivesARecoverySessionAndRestrictedBudgetStillLeavesOtherTrainingDays()
    {
        var goal=Event(SportType.Ride,true);
        var prefs=Schedule();prefs.ClubTrainingDay=3;prefs.ClubTrainingType=WorkoutType.Tempo;prefs.MaxMinutesPerWeek=100;
        goal.TargetTime=TimeSpan.FromMinutes(60);goal.TargetDistanceKm=30;
        var plan=RaceCalendar.Build([goal],prefs,Start,true)[1];
        var normal=plan.Where(w=>w.WeekNumber==2).ToList();
        Assert.Equal(3,normal.Count);
        Assert.True(normal.Sum(w=>w.TargetDurationMinutes)<=100);
        Assert.All(plan,w=>Assert.True(w.TargetDurationMinutes>=30));
        Assert.Contains(normal,w=>w.DayOfWeek==3 && w.WorkoutType==WorkoutType.Tempo);
        Assert.Contains(plan,w=>w.WeekNumber==4 && w.DayOfWeek==3 && w.WorkoutType==WorkoutType.Easy);
    }

    [Theory]
    [InlineData(SportType.Run, 42.195, 240, 100, 350, 140)]
    [InlineData(SportType.Ride, 160, 320, 130, 450, 180)]
    public void LongRehearsalsGrowFromHistoryWithCutbacksAndATwoWeekTaper(
        SportType sport, double km, int usual, int longest, int limit, int expectedPeak)
    {
        var goal = Event(sport, true);
        goal.TargetDistanceKm = km; goal.WeeklyMinutes = usual; goal.LongestMinutes = longest;
        var prefs = Schedule(); prefs.MaxMinutesPerWeek = limit;
        var training = RaceCalendar.Build([goal], prefs, Start, false)[1].Where(w => w.WorkoutType != WorkoutType.Race).ToList();
        var longs = training.Where(w => w.WorkoutType == WorkoutType.Long).OrderBy(w => w.ScheduledDate).ToList();
        Assert.InRange(longs[0].TargetDurationMinutes!.Value, longest - 4, longest);
        Assert.True(longs.Max(w => w.TargetDurationMinutes) >= expectedPeak);
        Assert.True(longs.Select(w => w.TargetDurationMinutes).Distinct().Count() >= 8);
        // Long runs grow by at most 3 km a step (rounded to half-kilometres); long rides by about 10 %.
        foreach (var w in longs.Skip(1))
        {
            var before = longs.Where(p => p.ScheduledDate < w.ScheduledDate).ToList();
            if (sport == SportType.Run)
                Assert.True(w.TargetDistanceKm <= before.Max(p => p.TargetDistanceKm!.Value) + 3);
            else Assert.True(w.TargetDurationMinutes <= Math.Max(longest, before.Max(p => p.TargetDurationMinutes!.Value)) * 1.10 + 5);
        }
        var weeks = training.GroupBy(w => w.WeekNumber).ToDictionary(gr => gr.Key, gr => gr.Sum(w => w.TargetDurationMinutes!.Value));
        Assert.True(weeks[4] < weeks[3] * .83 && weeks[8] < weeks[7] * .83);
        Assert.True(weeks[7] > weeks[2]);
        var taper = training.Where(w => w.Phase == TrainingPhase.Taper).ToArray();
        Assert.All(taper, w => Assert.InRange((goal.EventDate - w.ScheduledDate).Days, 2, 14));
        Assert.True(taper.Max(w => w.TargetDurationMinutes) < longs.Max(w => w.TargetDurationMinutes) * .8);
        Assert.Contains(training, w => w.Phase == TrainingPhase.Peak && w.WorkoutType == WorkoutType.Long);
        // Timed runs get simple distance + pace targets; rides are planned by time and heart rate.
        if (sport == SportType.Run)
            Assert.All(longs, w => Assert.True(w.TargetPace != null && w.TargetDistanceKm >= 2 && w.Title!.Contains(" km ")));
        else Assert.All(training, w => Assert.True(w.TargetDistanceKm == null && w.TargetPace!.StartsWith("HR ")));
    }

    [Fact]
    public void AllSupportedMethodsProduceTheirOwnPlanWithoutChangingTheRecommendation()
    {
        var g = Event(SportType.Ride, true); g.TargetDistanceKm = 60; g.BaseWeeks = 48;
        g.UsualSessions = 4; g.WeeklyMinutes = 230; g.LongestMinutes = 85;
        var p = Schedule(); p.MaxSessionsPerWeek = 4; p.AvailableDays = [true, true, true, true, true, true, true];
        var other = Event(SportType.Ride, true, 2); other.TargetDistanceKm = 60;
        var signatures = new HashSet<string>();
        foreach (var method in Enum.GetValues<TrainingMethodology>())
        {
            p.MethodChoices[g.Id] = method;
            Assert.True(RaceAdvisor.CanChoose(g, p, Start, method));
            Assert.Equal(TrainingMethodology.Polarized, RaceAdvisor.Assess(g, p, Start, false).Method);
            Assert.Equal(TrainingMethodology.Pyramidal, RaceAdvisor.Choose(other, p, Start, true).Method);
            var decision = RaceAdvisor.Choose(g, p, Start, false);
            Assert.Equal(method, decision.Method);
            Assert.Equal(Enum.GetValues<TrainingMethodology>().Length - 1, decision.Alternatives.Select(a => a.Method).Distinct().Count());
            var plan = RaceCalendar.Build([g], p, Start, false)[1].OrderBy(w => w.ScheduledDate).ToArray();
            var quality = plan.Where(w => w.WorkoutType is WorkoutType.Tempo or WorkoutType.Intervals).ToArray();
            if (method is TrainingMethodology.EasyFoundation or TrainingMethodology.HighVolume) Assert.Empty(quality);
            else
            {
                Assert.NotEmpty(quality);
                foreach (var w in quality)
                {
                    var m = System.Text.RegularExpressions.Regex.Match(w.Description,
                        @"(\d+) min easy warm-up, then (\d+) × (\d+) min .+?, (\d+) min easy (?:jog|spin) between\. Finish with (\d+) min easy\.");
                    Assert.True(m.Success, w.Description);
                    var n = m.Groups.Cast<System.Text.RegularExpressions.Group>().Skip(1).Select(a => int.Parse(a.Value)).ToArray();
                    Assert.Equal(w.TargetDurationMinutes, n[0] + n[1] * n[2] + (n[1] - 1) * n[3] + n[4]);
                    Assert.InRange(n[1] * n[2], 1, (int)(w.TargetDurationMinutes!.Value * .35));
                    Assert.DoesNotContain(plan, x => x != w && Math.Abs((x.ScheduledDate - w.ScheduledDate).Days) <= 1 &&
                        x.WorkoutType is WorkoutType.Tempo or WorkoutType.Intervals or WorkoutType.Long or WorkoutType.Race);
                }
            }
            if (method == TrainingMethodology.BlockPeriodization)
            {
                Assert.Contains(quality, w => w.WorkoutType == WorkoutType.Tempo);
                Assert.Contains(quality, w => w.WorkoutType == WorkoutType.Intervals);
            }
            signatures.Add(string.Join("|", plan.Select(w => $"{w.TargetDurationMinutes}:{w.Description}")));
        }
        Assert.Equal(Enum.GetValues<TrainingMethodology>().Length, signatures.Count);
        // A method that no longer fits never blocks: the calendar falls back to the recommendation and says why.
        g.BaseWeeks = 1; p.MethodChoices[g.Id] = TrainingMethodology.Threshold;
        Assert.False(RaceAdvisor.CanChoose(g, p, Start, TrainingMethodology.Threshold));
        var fallback = RaceAdvisor.Choose(g, p, Start, true);
        Assert.Equal(RaceAdvisor.Assess(g, p, Start, true).Method, fallback.Method);
        Assert.NotEqual(TrainingMethodology.Threshold, fallback.Method);
        Assert.Contains(fallback.Warnings, w => w.Contains("most nem illik"));
        Assert.Contains(RaceCalendar.Build([g], p, Start, true)[1], w => w.WorkoutType == WorkoutType.Race);
        p.MethodChoices[g.Id] = (TrainingMethodology)999;
        Assert.Throws<PlanInputException>(() => RaceAdvisor.Choose(g, p, Start, false));
    }

    [Fact]
    public void TightMarathonBudgetOnlyWarnsAndOtherSportHistoryIsNotCapacity()
    {
        var g = Event(); var p = Schedule(); p.MaxMinutesPerWeek = 75;
        p.OtherSportMinutesPerWeek = 600;
        Assert.NotNull(RaceAdvisor.Assess(g, p, Start, false).Method);
        var tight = RaceCalendar.Preview([g], p, Start, true);
        Assert.Contains(tight.Warnings, w => w.Contains("Emeld a keretet"));
        Assert.All(tight.Workouts[g.Id].Where(w => w.WorkoutType != WorkoutType.Race).GroupBy(w => RaceCalendar.Monday(w.ScheduledDate)),
            week => Assert.True(week.Sum(w => w.TargetDurationMinutes) <= 75));
        p.MaxMinutesPerWeek = 320;
        var withHistory = RaceCalendar.Build([g], p, Start, false)[1];
        p.OtherSportMinutesPerWeek = null;
        Assert.Equal(withHistory.Select(w => w.TargetDurationMinutes), RaceCalendar.Build([g], p, Start, false)[1].Select(w => w.TargetDurationMinutes));
    }

    static HashSet<DateTime> HardCrossDates(Goal g, SchedulePreferences p)
    {
        var phases = RaceCalendar.Phases([(g, RaceAdvisor.Choose(g, p, Start, false).Method!.Value)], Start);
        var dates = new HashSet<DateTime>();
        for (var mon = RaceCalendar.Monday(Start); mon <= g.EventDate; mon = mon.AddDays(7))
            foreach (var s in CrossSchedule.Week(mon, p, phases).Where(s => s.IsHard)) dates.Add(mon.AddDays(s.Day));
        return dates;
    }

    [Fact]
    public void ConfirmedCrossTrainingReservesSharedCapacityAndSeparatesHardDays()
    {
        var g = Event(timed: true); var p = Schedule();
        p.AvailableDays = [true, true, false, true, false, true, true]; p.MaxSessionsPerWeek = 5; p.MaxMinutesPerWeek = 325;
        p.CrossTraining = [new(2, CrossSport.Basketball, 50, 8), new(4, CrossSport.Pilates, 35, 3)];
        var rows = RaceCalendar.Build([g], p, Start, false)[1];
        Assert.Contains(rows, w => w.WorkoutType == WorkoutType.Tempo);
        var phases = RaceCalendar.Phases([(g, RaceAdvisor.Choose(g, p, Start, false).Method!.Value)], Start);
        var hard = HardCrossDates(g, p);
        Assert.Contains(hard, d => d < phases[0].SpecificStart);
        Assert.All(rows.Where(w => w.WorkoutType is WorkoutType.Tempo or WorkoutType.Intervals or WorkoutType.Long or WorkoutType.Race),
            w => Assert.DoesNotContain(hard, d => Math.Abs((d - w.ScheduledDate).Days) <= 1));
        foreach (var week in rows.GroupBy(w => RaceCalendar.Monday(w.ScheduledDate)))
        {
            var reserved = CrossSchedule.Week(week.Key, p, phases)
                .Where(s => week.Key.AddDays(s.Day) >= Start && week.Key.AddDays(s.Day) <= g.EventDate).ToArray();
            Assert.DoesNotContain(week, w => reserved.Any(s => s.Day == w.DayOfWeek));
            Assert.True(week.Count() + reserved.Length <= p.MaxSessionsPerWeek);
            Assert.True(week.Sum(w => w.TargetDurationMinutes ?? 0) + reserved.Sum(s => s.Minutes) <= p.MaxMinutesPerWeek);
        }
        // A logged hard workout next to a fixed session is history: the plan works around it instead of failing.
        var logged = new Workout { SportType = SportType.Run, ScheduledDate = Start.AddDays(1), WorkoutType = WorkoutType.Tempo, TargetDurationMinutes = 30 };
        var around = RaceCalendar.Build([g], p, Start, true, [logged])[1];
        Assert.DoesNotContain(around, w => w.ScheduledDate == logged.ScheduledDate);
        Assert.DoesNotContain(around, w => w.WorkoutType is WorkoutType.Tempo or WorkoutType.Intervals or WorkoutType.Long &&
            Math.Abs((w.ScheduledDate - logged.ScheduledDate).Days) <= 1);
        // Sunday hard basketball before a Monday race: it is paused around race day instead of blocking the plan.
        p.CrossTraining = [new(6, CrossSport.Basketball, 50, 8)];
        p.PreferredLongRunDay = 3;
        Assert.NotNull(RaceAdvisor.Assess(g, p, Start, false).Method);
        var sunday = RaceCalendar.Build([g], p, Start, false)[1];
        hard = HardCrossDates(g, p);
        Assert.DoesNotContain(g.EventDate.AddDays(-1), hard);
        Assert.All(sunday.Where(w => w.WorkoutType is WorkoutType.Tempo or WorkoutType.Intervals or WorkoutType.Long or WorkoutType.Race),
            w => Assert.DoesNotContain(hard, d => Math.Abs((d - w.ScheduledDate).Days) <= 1));
    }

    [Fact]
    public async Task GenerationIsOwnedAndAtomicAndDoesNotNeedActivitiesOrFoundry()
    {
        using var conn=new SqliteConnection("Data Source=:memory:");await conn.OpenAsync();
        var factory=new Factory(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(conn).Options);
        await using var db=factory.CreateDbContext();await db.Database.EnsureCreatedAsync();
        db.Users.AddRange(new AppUser{Id=1,StravaAthleteId=100},new AppUser{Id=2,StravaAthleteId=200});
        var goal=Event();goal.UserId=1;goal.EventDate=DateTime.Today.AddDays(120);
        var other=Event(id:2);other.UserId=2;other.EventDate=goal.EventDate;
        db.Goals.AddRange(goal,other);await db.SaveChangesAsync();
        using var http = new HttpClient();
        var planner=new TrainingPlanGenerator(factory,new AstraPlanningCoach(http,Options.Create(new AzureOpenAISettings()),NullLogger<AstraPlanningCoach>.Instance));
        await Assert.ThrowsAsync<PlanInputException>(()=>planner.GenerateAsync(1,[2],Schedule(),"hu",false,false));
        await planner.GenerateAsync(1,[1],Schedule(),"hu",false,false);
        var recorded=await db.Workouts.OrderBy(w=>w.ScheduledDate).FirstAsync();
        recorded.IsCompleted=true;recorded.CompletedAt=DateTime.UtcNow;var id=recorded.Id;
        await db.SaveChangesAsync();
        var invalid=Schedule();invalid.MaxMinutesPerWeek=0;
        var before=await db.Workouts.CountAsync();
        await Assert.ThrowsAsync<PlanInputException>(()=>planner.GenerateAsync(1,[1],invalid,"en",false,false));
        Assert.Equal(before,await db.Workouts.CountAsync());
        await planner.GenerateAsync(1,[1],Schedule(),"en",false,false);
        Assert.True(await db.Workouts.AnyAsync(w=>w.Id==id && w.IsCompleted));
        Assert.Equal(1,await db.Workouts.CountAsync(w=>w.ScheduledDate==recorded.ScheduledDate));
        Assert.False(await db.TrainingPlans.AnyAsync(p=>p.UserId==2));
        Assert.True(await db.TrainingPlans.AllAsync(p=>p.ManualBaseline));
    }

    [Fact]
    public void AutomaticMinutesFollowTheCurrentWeekWithoutOverwritingManualLimits()
    {
        var goal=Event(); goal.TargetDistanceKm=21.0975;
        var p=Schedule(); p.MaxMinutesPerWeek=null; p.MaxSessionsPerWeek=4;
        p.CrossTraining=[new(2,CrossSport.Pilates,60,3)];
        var first=RaceAdvisor.ResolveBudget(p,[goal]);
        Assert.Null(first.MaxMinutesPerWeek);
        goal.SchedulePreferencesJson=first.ToJson();
        Assert.True(CalendarSetup.From([goal],Start).ReviewedSchedule);
        var restored=SchedulePreferences.FromJson(goal.SchedulePreferencesJson);
        restored.CrossTraining.Clear();
        Assert.Equal(first.WeeklyLimit-60,RaceAdvisor.ResolveBudget(restored,[goal]).WeeklyLimit);
        Assert.Contains(RaceCalendar.Preview([goal],restored,Start,true).Workouts[goal.Id],w=>w.WorkoutType==WorkoutType.Race);
        restored.MaxMinutesPerWeek=95;
        Assert.Equal(95,RaceAdvisor.ResolveBudget(restored,[goal]).WeeklyLimit);
        var tight=RaceCalendar.Preview([goal],restored,Start,true);
        Assert.Contains(tight.Warnings,w=>w.Contains("Emeld a keretet"));
        Assert.All(tight.Workouts[goal.Id].Where(w=>w.WorkoutType!=WorkoutType.Race).GroupBy(w=>RaceCalendar.Monday(w.ScheduledDate)),
            week=>Assert.True(week.Sum(w=>w.TargetDurationMinutes)<=95));
    }

    [Fact]
    public void AThirdRunUsesFreedCapacityOnlyAfterARegularBaseBlock()
    {
        var g=Event(); g.TargetDistanceKm=21.0975; g.UsualSessions=2; g.WeeklyMinutes=150; g.LongestMinutes=85;
        var p=new SchedulePreferences{MaxSessionsPerWeek=3,CrossTraining=[new(2,CrossSport.Basketball,60,7)]};
        var specific=RaceCalendar.Phases([(g,RaceAdvisor.Choose(g,p,Start,true).Method!.Value)],Start)[0].SpecificStart;
        var reserved=RaceCalendar.Build([g],p,Start,true)[g.Id].GroupBy(w=>RaceCalendar.Monday(w.ScheduledDate)).ToList();
        Assert.All(reserved.Where(w=>w.Key<specific),week=>Assert.InRange(week.Count(),1,2));
        // The basketball pauses for the specific block so the half marathon gets its third run.
        Assert.Contains(reserved,w=>w.Key>=specific && w.Count()==3);
        p.CrossTraining.Clear();
        var weeks=RaceCalendar.Build([g],p,Start,true)[g.Id].GroupBy(w=>w.WeekNumber).ToList();
        var third=weeks.First(w=>w.Count()==3);
        Assert.True(third.Key>=5);
        Assert.DoesNotContain(third,w=>w.WorkoutType is WorkoutType.Intervals or WorkoutType.Tempo);
        // The extra run shares the week: running time grows at most ~12 % over the biggest earlier week.
        Assert.True(third.Sum(w=>w.TargetDurationMinutes)<=weeks.Where(w=>w.Key<third.Key).Max(w=>w.Sum(x=>x.TargetDurationMinutes))*1.12+1);
        p.MaxSessionsPerWeek=2;
        Assert.All(RaceCalendar.Build([g],p,Start,true)[g.Id].GroupBy(w=>w.WeekNumber),w=>Assert.True(w.Count()<=2));
    }

    [Fact]
    public void HeavyFixedSessionsNeverBlockAndThinOutOnADatedSchedule()
    {
        var g=Event(); g.EventDate=Start.AddDays(4+7*30); g.TargetTime=TimeSpan.FromHours(4.5);
        g.UsualSessions=2; g.WeeklyMinutes=150; g.LongestMinutes=90; g.BaseWeeks=30;
        var p=new SchedulePreferences{MaxSessionsPerWeek=6,AvailableDays=[true,true,true,true,true,true,true],PreferredLongRunDay=6,
            CrossTraining=[new(1,CrossSport.Basketball,100,9),new(3,CrossSport.Basketball,100,9)]};
        var draft=RaceCalendar.Preview([g],p,Start,true);
        var runs=draft.Workouts[g.Id];
        Assert.Single(runs,w=>w.WorkoutType==WorkoutType.Race && w.ScheduledDate==g.EventDate);
        Assert.Contains(draft.Warnings,w=>w.StartsWith("A fix edzéseiden") && w.Contains("≈ 240 perc félmaraton-tempójú futás"));
        Assert.Contains(draft.Warnings,w=>w.StartsWith("Kosárlabda (kedd") && w.Contains("most a megszokott módon") && w.Contains("szünetel"));
        var phases=RaceCalendar.Phases([(g,RaceAdvisor.Choose(g,p,Start,true).Method!.Value)],Start);
        Assert.Equal(2,CrossSchedule.Week(RaceCalendar.Monday(Start),p,phases).Count);
        // Build weeks keep at most two hard sessions and alternate them; the peak keeps at most one.
        var build=Enumerable.Range(0,30).Select(i=>RaceCalendar.Monday(Start).AddDays(7*i))
            .Where(m=>m>=phases[0].SpecificStart && m<g.EventDate).Select(m=>(m,phase:phases[0].At(m),hard:CrossSchedule.Week(m,p,phases).Count(s=>s.IsHard))).ToList();
        Assert.All(build,w=>Assert.True(w.hard<=(w.phase==TrainingPhase.Build ? 2 : 1)));
        Assert.All(build.Zip(build.Skip(1)).Where(x=>x.First.phase==TrainingPhase.Build && x.Second.phase==TrainingPhase.Build),
            x=>Assert.True(x.First.hard+x.Second.hard<=3));
        Assert.Empty(CrossSchedule.Week(RaceCalendar.Monday(g.EventDate),p,phases));
        Assert.Contains(runs.GroupBy(w=>RaceCalendar.Monday(w.ScheduledDate)),week=>week.Count()>=4);
        Assert.DoesNotContain(runs,w=>w.DayOfWeek is 1 or 3 && w.ScheduledDate<phases[0].SpecificStart);
    }

    [Fact]
    public void AMarathonBesideBasketballBuildsRealLongRunsTempoAndThinsTheFixedSessionsByCount()
    {
        var today=new DateTime(2026,12,1);
        var g=new Goal{Id=1,Name="Maraton",SportType=SportType.Run,EventDate=new DateTime(2027,3,7),TargetDistanceKm=42.195,
            TargetTime=TimeSpan.FromHours(4.5),StretchTime=TimeSpan.FromHours(4),UsualSessions=2,WeeklyMinutes=104,
            LongestMinutes=87,LongestKm=14,BaseWeeks=32};
        var p=new SchedulePreferences{MaxSessionsPerWeek=6,AvailableDays=[true,true,true,true,true,true,true],PreferredLongRunDay=5,
            CrossTraining=[new(0,CrossSport.Basketball,103,9),new(3,CrossSport.Basketball,93,9)],
            SeasonalActivities=[new(SportType.Ride,true,SeasonalActivity.Winter,50)]};
        var plan=RaceCalendar.Preview([g],p,today,true).Workouts[g.Id];
        var longs=plan.Where(w=>w.WorkoutType==WorkoutType.Long).Select(w=>w.TargetDistanceKm!.Value).ToList();
        Assert.True(longs.Count(km=>km>=30)>=2);
        Assert.True(longs.Count(km=>km>=21)>=4);
        Assert.All(plan.Where(w=>w.WorkoutType!=WorkoutType.Race),w=>Assert.True(w.TargetDurationMinutes>=30));
        Assert.Contains(plan,w=>w.SportType==SportType.Run && w.WorkoutType==WorkoutType.Tempo);
        Assert.Contains(plan,w=>w.SportType==SportType.Ride && w.WorkoutType==WorkoutType.Tempo);
        // Basketball keeps its length; it comes less often (some weeks with one session, then none).
        var phases=RaceCalendar.Phases([(g,RaceAdvisor.Choose(g,p,today,true).Method!.Value)],today);
        var weeks=Enumerable.Range(0,14).Select(i=>CrossSchedule.Week(RaceCalendar.Monday(today).AddDays(7*i),p,phases)).ToList();
        Assert.All(weeks.SelectMany(w=>w),s=>Assert.Contains(s.Minutes,new[]{103,93}));
        Assert.Contains(weeks,w=>w.Count==1);
        Assert.Contains(weeks,w=>w.Count==0);
    }

    [Fact]
    public void ADistantMarathonBuildsTheBaseFirstAndShowsWhenEachMethodShouldStart()
    {
        var g=Event(); g.EventDate=Start.AddDays(4+7*50); g.TargetTime=TimeSpan.FromHours(4.5);
        var p=Schedule(); p.MaxMinutesPerWeek=null; p.MaxSessionsPerWeek=4;
        p.AvailableDays=[true,false,true,false,true,false,true]; p.PreferredLongRunDay=6;
        var advice=RaceAdvisor.Assess(g,p,Start,true);
        Assert.StartsWith("Először",advice.PhasePlan);
        Assert.True(advice.Phases!.SpecificStart>Start.AddDays(7*25));
        Assert.All(advice.Timings,t=>Assert.Equal(TimingStatus.Ok,t.Status));
        var timing=advice.Timings.Single(t=>t.Method==advice.Method);
        Assert.InRange(timing.OptimalStart,Start,g.EventDate);
        Assert.Equal(RaceCalendar.Monday(g.EventDate.AddDays(-7*timing.NeededWeeks)),timing.OptimalStart);
        var runs=RaceCalendar.Build([g],p,Start,true)[g.Id];
        var baseRuns=runs.Where(w=>w.ScheduledDate<advice.Phases.SpecificStart).ToList();
        Assert.All(baseRuns,w=>Assert.Equal(TrainingPhase.Base,w.Phase));
        Assert.All(baseRuns.Where(w=>w.WorkoutType==WorkoutType.Long),w=>Assert.True(w.TargetDurationMinutes<=PlanPhases.BaseLongCap(g)+10));
        Assert.Contains(runs,w=>w.WorkoutType==WorkoutType.Long && w.TargetDurationMinutes>=120);
        Assert.All(runs.Where(w=>w.WorkoutType is WorkoutType.Easy or WorkoutType.Long && w.SportType==SportType.Run),
            w=>{Assert.Contains("/km",w.TargetPace);Assert.Matches(@"^\d+([.,]\d)? km ",w.Title);});
    }

    [Fact]
    public void SeasonalRidesAddVarietyOnlyInSeason()
    {
        var g=Event(); g.EventDate=Start.AddDays(4+7*30); g.UsualSessions=4; g.WeeklyMinutes=240; g.BaseWeeks=40;
        var p=Schedule(); p.MaxMinutesPerWeek=null; p.MaxSessionsPerWeek=5;
        p.AvailableDays=[true,true,false,true,false,true,true]; p.PreferredLongRunDay=6;
        p.SeasonalActivities=[new(SportType.Ride,false,0b0000_0111_1000,90)]; // April–July
        var rides=RaceCalendar.Build([g],p,Start,true)[g.Id].Where(w=>w.SportType==SportType.Ride).ToList();
        Assert.NotEmpty(rides);
        Assert.All(rides,w=>Assert.InRange(w.ScheduledDate.Month,4,7));
    }

    [Fact]
    public void SeasonalRideComesOnTopOfTheRunsWithKmPaceAndHeartRateTargets()
    {
        var g=Event(timed:true); g.TargetTime=TimeSpan.FromHours(4.5); g.EventDate=Start.AddDays(4+7*30);
        g.UsualSessions=3; g.WeeklyMinutes=210; g.BaseWeeks=40;
        var p=Schedule(); p.MaxMinutesPerWeek=null; p.MaxSessionsPerWeek=6;
        p.AvailableDays=[true,true,true,true,true,true,true]; p.PreferredLongRunDay=5;
        p.SeasonalActivities=[new(SportType.Ride,false,0xFFF,90)];
        var plan=RaceCalendar.Build([g],p,Start,true)[g.Id];
        var baseWeeks=plan.GroupBy(w=>RaceCalendar.Monday(w.ScheduledDate)).OrderBy(w=>w.Key).Skip(1)
            .Where(w=>w.All(x=>x.Phase==TrainingPhase.Base)).ToList();
        Assert.NotEmpty(baseWeeks);
        Assert.All(baseWeeks,week=>{
            Assert.True(week.Count(w=>w.SportType==SportType.Run)>=3);
            Assert.Contains(week,w=>w.SportType==SportType.Ride && w.TargetPace!.StartsWith("pulzus"));
        });
        Assert.All(plan.Where(w=>w.SportType==SportType.Run && w.WorkoutType is WorkoutType.Easy or WorkoutType.Long),
            w=>Assert.Matches(@"^\d+(,\d)? km ",w.Title));
        Assert.Contains(plan,w=>w.Title.Contains(",5 km"));
    }

    [Fact]
    public void StravaFindsTheWeeklyRunClubDay()
    {
        var today=new DateTime(2027,3,14);
        var rows=new List<StravaHistoryActivity>();
        for(int w=0;w<6;w++)
        {
            var mon=StravaHistory.Monday(today).AddDays(-7*w);
            rows.Add(new("Run",mon.AddDays(1).AddHours(7),8000,48*60,null,null,0,null));
            rows.Add(new("Run",mon.AddDays(2).AddHours(18),10000,55*60,null,null,0,3));
            rows.Add(new("Run",mon.AddDays(5).AddHours(8),15000,95*60,null,null,0,2));
        }
        Assert.Equal(2,StravaHistory.Build(rows,today,false).ClubDay);
        Assert.Null(History().ClubDay);
    }

    [Theory]
    [InlineData(100,9,"≈ 120 perc félmaraton-tempójú futás")]
    [InlineData(60,3,"≈ 60 perc könnyű futás")]
    public void FixedSessionLoadIsShownAsRunningEquivalent(int minutes,int effort,string expected) =>
        Assert.Equal(expected,CrossTrainingPatterns.RunEquivalent(minutes,effort,true));

    [Theory]
    [InlineData("4:30",42.195,270)]
    [InlineData("25:00",5,25)]
    [InlineData("0:25",5,25)]
    [InlineData("55:00",10,55)]
    [InlineData("1:55:30",21.0975,115.5)]
    public void FinishTimesAcceptHoursOrMinutes(string text,double km,double minutes) =>
        Assert.Equal(minutes,TrainingTargets.ParseFinishTime(text,SportType.Run,km)!.Value.TotalMinutes);

    [Theory]
    [InlineData("1:00",42.195)]
    [InlineData("abc",10)]
    public void ImplausibleFinishTimesAreRejected(string text,double km) =>
        Assert.Null(TrainingTargets.ParseFinishTime(text,SportType.Run,km));

    [Fact]
    public void MethodLockExplainsActualHistoryRatherThanTreatingThirteenWeeksAsLifetimeExperience()
    {
        var g=Event();g.BaseWeeks=13;g.UsualSessions=4;g.TargetDistanceKm=21.0975;
        var p=new SchedulePreferences();
        var comparison=RaceAdvisor.Assess(g,p,Start,true).Alternatives;
        // Missing regular weeks become extra build-up time; only methods that cannot fit before race day are locked.
        Assert.Equal([TrainingMethodology.Polarized,TrainingMethodology.BlockPeriodization],
            comparison.Where(m=>m.UnavailableReason!=null).Select(m=>m.Method).Order());
        Assert.Contains("13 hét rendszeres edzésed van a módszerhez szükséges 24 helyett",comparison.Single(m=>m.Method==TrainingMethodology.Polarized).UnavailableReason);
        g.BaseWeeks=40;
        Assert.All(Enum.GetValues<TrainingMethodology>(),m=>Assert.True(RaceAdvisor.CanChoose(g,p,Start,m)));
    }
}
