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
        Assert.Equal(2, CalendarSetup.From([race], Start).NextStep);
        race.BaseWeeks = 12;
        Assert.Equal(3, CalendarSetup.From([race], Start).NextStep);
        race.SchedulePreferencesJson = "{}";
        Assert.Equal(3, CalendarSetup.From([race], Start).NextStep);
        race.SchedulePreferencesJson = Schedule().ToJson();
        Assert.Equal(4, CalendarSetup.From([race], Start).NextStep);
        Assert.Equal(3, CalendarSetup.From([race, Event(id: 4)], Start).NextStep);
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
        Assert.Equal(25, h.Activities);
        Assert.Collection(h.Routines,
            r => { Assert.Equal(new CrossTrainingSlot(0, CrossSport.Pilates, 40, 3), r.Slot); Assert.Equal(Intensity.Easy, r.Intensity); Assert.Equal(6, r.Weeks); },
            r => { Assert.Equal(new CrossTrainingSlot(3, CrossSport.Basketball, 90, 7), r.Slot); Assert.Equal(Intensity.Hard, r.Intensity); });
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
        Assert.DoesNotContain(training, w => w.DayOfWeek is 0 or 3);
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
        Assert.Equal(510, RaceAdvisor.SuggestedBudget(prefs, [goal])); // 130 fixed + 225 × 1.65, rounded up to 15
        goal.WeeklyMinutes = 60;
        prefs.MaxMinutesPerWeek = RaceAdvisor.SuggestedBudget(prefs, [goal]);
        Assert.Equal(330, prefs.MaxMinutesPerWeek); // the marathon's 120-min rehearsal needs 200 race minutes
        Assert.NotNull(RaceAdvisor.Assess(goal, prefs, Start, true).Method);
        goal.TargetTime = TimeSpan.FromMinutes(255);
        prefs.MaxMinutesPerWeek = RaceAdvisor.SuggestedBudget(prefs, [goal]);
        Assert.Equal(390, prefs.MaxMinutesPerWeek); // race week: the 255-min race plus 130 min of fixed sessions
        Assert.NotNull(RaceAdvisor.Assess(goal, prefs, Start, true).Method);
        goal.WeeklyMinutes = null;
        Assert.Null(RaceAdvisor.SuggestedBudget(prefs, [goal]));
    }

    [Fact]
    public void MissingHistoryOrShortRunwayDoesNotProduceCalendar()
    {
        var g=Event();g.WeeklyMinutes=null;
        Assert.Null(RaceAdvisor.Assess(g,Schedule(),Start,false).Method);
        Assert.Throws<PlanInputException>(()=>RaceCalendar.Build([g],Schedule(),Start,true));
        g.WeeklyMinutes=30;g.LongestMinutes=30;g.LongestKm=5;g.EventDate=Start.AddDays(13);
        Assert.Null(RaceAdvisor.Assess(g,Schedule(),Start,true).Method);
    }

    [Theory]
    [InlineData(12,82)]
    [InlineData(14,83)]
    public void ReachableMarathonRehearsalFitsWithoutCuttingRecovery(int weeks,int recentLong)
    {
        var goal=Event(); goal.EventDate=Start.AddDays(weeks*7+4); goal.LongestMinutes=recentLong; goal.WeeklyMinutes=190;
        var draft=RaceCalendar.Preview([goal],Schedule(),Start,true);
        Assert.Null(draft.BlockEnd);
        var longs=draft.Workouts[goal.Id].Where(w=>w.WorkoutType==WorkoutType.Long).ToList();
        Assert.Contains(longs,w=>w.TargetDurationMinutes>=120 && (goal.EventDate-w.ScheduledDate).Days is >14 and <=56);
        Assert.True(longs.Single(w=>w.WeekNumber==4).TargetDurationMinutes<longs.Single(w=>w.WeekNumber==3).TargetDurationMinutes);
        Assert.All(longs,w=>Assert.True(w.TargetDurationMinutes<=Math.Max(recentLong,longs.Where(x=>x.ScheduledDate<w.ScheduledDate)
            .Select(x=>x.TargetDurationMinutes!.Value).DefaultIfEmpty().Max())*1.08+1));
    }

    [Fact]
    public async Task UnreachableRehearsalRequiresExplicitShortBlockAndKeepsRaceGoal()
    {
        using var conn=new SqliteConnection("Data Source=:memory:");await conn.OpenAsync();
        var factory=new Factory(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(conn).Options);
        await using var db=factory.CreateDbContext();await db.Database.EnsureCreatedAsync();
        var today=DateTime.Today;
        var goal=Event();goal.UserId=1;goal.EventDate=today.AddDays(210);goal.WeeklyMinutes=72;goal.LongestMinutes=60;goal.UsualSessions=2;
        db.Users.Add(new AppUser{Id=1,StravaAthleteId=100});db.Goals.Add(goal);await db.SaveChangesAsync();
        var prefs=Schedule();
        using var http=new HttpClient();
        var planner=new TrainingPlanGenerator(factory,new AstraPlanningCoach(http,Options.Create(new AzureOpenAISettings()),NullLogger<AstraPlanningCoach>.Instance));
        var draft=RaceCalendar.Preview([goal],prefs,today,true);
        Assert.Equal(today.AddDays(27),draft.BlockEnd);
        Assert.Contains("120 perc",draft.Limitation);
        await Assert.ThrowsAsync<PlanInputException>(()=>planner.GenerateAsync(1,[goal.Id],prefs,"hu",false,false));
        Assert.False(await db.TrainingPlans.AnyAsync());
        await planner.GenerateAsync(1,[goal.Id],prefs,"hu",false,false,openingBlock:true);
        var plan=await db.TrainingPlans.Include(p=>p.Workouts).SingleAsync();
        Assert.True(PlanExplanation.Read(plan.AiDescription).OpeningBlock);
        Assert.Equal(draft.BlockEnd,plan.EndDate);
        Assert.NotEmpty(plan.Workouts);
        Assert.All(plan.Workouts,w=>{Assert.InRange(w.ScheduledDate,today,plan.EndDate);Assert.NotEqual(WorkoutType.Race,w.WorkoutType);});
        Assert.Equal(draft.Workouts[goal.Id].Select(w=>(w.ScheduledDate,w.TargetDurationMinutes)),
            plan.Workouts.OrderBy(w=>w.ScheduledDate).Select(w=>(w.ScheduledDate,w.TargetDurationMinutes)));
        Assert.Equal(today.AddDays(210),(await db.Goals.AsNoTracking().SingleAsync()).EventDate);
        prefs.MaxMinutesPerWeek=30;
        Assert.Throws<PlanInputException>(()=>RaceCalendar.Preview([goal],prefs,today,false));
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
        var prefs=Schedule();prefs.ClubTrainingDay=3;prefs.ClubTrainingType=WorkoutType.Tempo;prefs.MaxMinutesPerWeek=70;
        goal.TargetTime=TimeSpan.FromMinutes(60);goal.TargetDistanceKm=30;
        var plan=RaceCalendar.Build([goal],prefs,Start,true)[1];
        var normal=plan.Where(w=>w.WeekNumber==2).ToList();
        Assert.Equal(3,normal.Count);
        Assert.True(normal.Sum(w=>w.TargetDurationMinutes)<=70);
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
        Assert.InRange(longs[0].TargetDurationMinutes!.Value, longest - 1, longest);
        Assert.True(longs.Max(w => w.TargetDurationMinutes) >= expectedPeak);
        Assert.True(longs.Select(w => w.TargetDurationMinutes).Distinct().Count() >= 8);
        foreach (var w in longs.Skip(1))
            Assert.True(w.TargetDurationMinutes <= Math.Max(longest, longs.Where(p => p.ScheduledDate < w.ScheduledDate).Max(p => p.TargetDurationMinutes)!.Value) * 1.08 + 1);
        var weeks = training.GroupBy(w => w.WeekNumber).ToDictionary(gr => gr.Key, gr => gr.Sum(w => w.TargetDurationMinutes!.Value));
        Assert.True(weeks[4] < weeks[3] * .83 && weeks[8] < weeks[7] * .83);
        Assert.True(weeks[7] > weeks[2]);
        var taper = training.Where(w => w.Phase == TrainingPhase.Taper).ToArray();
        Assert.All(taper, w => Assert.InRange((goal.EventDate - w.ScheduledDate).Days, 2, 14));
        Assert.True(taper.Max(w => w.TargetDurationMinutes) < longs.Max(w => w.TargetDurationMinutes) * .8);
        Assert.Contains(training, w => w.Phase == TrainingPhase.Peak && w.WorkoutType == WorkoutType.Long);
        Assert.DoesNotContain(training, w => w.TargetPace != null || w.TargetDistanceKm != null);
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
                        @"(\d+) min easy, then (\d+) × (\d+) min .+?, (\d+) min easy between\. Finish with (\d+) min easy\.");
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
        g.BaseWeeks = 6; p.MethodChoices[g.Id] = TrainingMethodology.Threshold;
        Assert.False(RaceAdvisor.CanChoose(g, p, Start, TrainingMethodology.Threshold));
        Assert.Equal(TrainingMethodology.EasyFoundation, RaceAdvisor.Assess(g, p, Start, true).Method);
        Assert.Throws<PlanInputException>(() => RaceCalendar.Build([g], p, Start, true));
        p.MethodChoices[g.Id] = (TrainingMethodology)999;
        Assert.Throws<PlanInputException>(() => RaceAdvisor.Choose(g, p, Start, false));
    }

    [Fact]
    public void TightMarathonBudgetIsNotAPlanAndOtherSportHistoryIsNotCapacity()
    {
        var g = Event(); var p = Schedule(); p.MaxMinutesPerWeek = 75;
        p.OtherSportMinutesPerWeek = 600;
        Assert.Null(RaceAdvisor.Assess(g, p, Start, false).Method);
        Assert.Throws<PlanInputException>(() => RaceCalendar.Build([g], p, Start, true));
        p.MaxMinutesPerWeek = 320;
        var withHistory = RaceCalendar.Build([g], p, Start, false)[1];
        p.OtherSportMinutesPerWeek = null;
        Assert.Equal(withHistory.Select(w => w.TargetDurationMinutes), RaceCalendar.Build([g], p, Start, false)[1].Select(w => w.TargetDurationMinutes));
    }

    [Fact]
    public void ConfirmedCrossTrainingReservesSharedCapacityAndSeparatesHardDays()
    {
        var g = Event(timed: true); var p = Schedule();
        p.AvailableDays = [true, true, false, true, false, true, true]; p.MaxSessionsPerWeek = 5; p.MaxMinutesPerWeek = 325;
        p.CrossTraining = [new(2, CrossSport.Basketball, 50, 8), new(4, CrossSport.Pilates, 35, 3)];
        var rows = RaceCalendar.Build([g], p, Start, false)[1];
        Assert.DoesNotContain(rows, w => w.DayOfWeek is 2 or 4);
        Assert.Contains(rows, w => w.WorkoutType == WorkoutType.Tempo);
        Assert.All(rows.Where(w => w.WorkoutType is WorkoutType.Tempo or WorkoutType.Intervals or WorkoutType.Long or WorkoutType.Race),
            w => Assert.DoesNotContain(w.DayOfWeek, new[] { 1, 2, 3 }));
        foreach (var week in rows.GroupBy(w => RaceCalendar.Monday(w.ScheduledDate)))
        {
            var reserved = p.CrossTraining.Where(s => week.Key.AddDays(s.Day) >= Start && week.Key.AddDays(s.Day) <= g.EventDate).ToArray();
            Assert.True(week.Count() + reserved.Length <= p.MaxSessionsPerWeek);
            Assert.True(week.Sum(w => w.TargetDurationMinutes ?? 0) + reserved.Sum(s => s.Minutes) <= p.MaxMinutesPerWeek);
        }
        var invalid = new Workout { SportType = SportType.Run, ScheduledDate = Start.AddDays(1), WorkoutType = WorkoutType.Tempo, TargetDurationMinutes = 30 };
        Assert.Throws<PlanInputException>(() => RaceCalendar.Build([g], p, Start, true, [invalid]));
        // Sunday hard basketball conflicts with a Monday race even across the week boundary.
        p.CrossTraining = [new(6, CrossSport.Basketball, 50, 8)];
        p.PreferredLongRunDay = 3;
        Assert.Null(RaceAdvisor.Assess(g, p, Start, false).Method);
        Assert.Throws<PlanInputException>(() => RaceCalendar.Build([g], p, Start, false));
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
        var invalid=Schedule();invalid.MaxMinutesPerWeek=null;
        var before=await db.Workouts.CountAsync();
        await Assert.ThrowsAsync<PlanInputException>(()=>planner.GenerateAsync(1,[1],invalid,"en",false,false));
        Assert.Equal(before,await db.Workouts.CountAsync());
        await planner.GenerateAsync(1,[1],Schedule(),"en",false,false);
        Assert.True(await db.Workouts.AnyAsync(w=>w.Id==id && w.IsCompleted));
        Assert.Equal(1,await db.Workouts.CountAsync(w=>w.ScheduledDate==recorded.ScheduledDate));
        Assert.False(await db.TrainingPlans.AnyAsync(p=>p.UserId==2));
        Assert.True(await db.TrainingPlans.AllAsync(p=>p.ManualBaseline));
    }
}
