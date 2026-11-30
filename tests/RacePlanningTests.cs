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

    [Fact]
    public void MissingHistoryOrShortRunwayDoesNotProduceCalendar()
    {
        var g=Event();g.WeeklyMinutes=null;
        Assert.Null(RaceAdvisor.Assess(g,Schedule(),Start,false).Method);
        Assert.Throws<PlanInputException>(()=>RaceCalendar.Build([g],Schedule(),Start,true));
        g.WeeklyMinutes=30;g.LongestMinutes=30;g.LongestKm=5;g.EventDate=Start.AddDays(13);
        Assert.Null(RaceAdvisor.Assess(g,Schedule(),Start,true).Method);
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
        var planner=new TrainingPlanGenerator(factory,Options.Create(new AzureOpenAISettings()),NullLogger<TrainingPlanGenerator>.Instance);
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
