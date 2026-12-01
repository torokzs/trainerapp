using TrainerApp.Models;
using Xunit;

namespace TrainerApp.Tests;

public class CycleLoadTests
{
    [Fact]
    public void WeeklyVolumeIncludesEmptyWeeksButNeverAddsRaceTime()
    {
        var start=new DateTime(2027,1,6);
        var end=start.AddDays(18);
        var race=new CycleSession(1,end,WorkoutType.Race,TrainingPhase.Taper,245,3);
        var run=new CycleSession(1,start,WorkoutType.Long,TrainingPhase.Base,78,1);
        var recovery=run with { Date=start.AddDays(2), Type=WorkoutType.Recovery, Minutes=32 };
        var weeks=CycleWeek.Summarize([run,recovery,race],start,end);
        Assert.Collection(weeks,
            w=>{Assert.True(w.Partial);Assert.Equal((110,2,78),(w.Minutes,w.Sessions,w.Longest));},
            w=>Assert.Equal(0,w.Minutes),
            w=>{Assert.True(w.Race);Assert.Equal(0,w.Minutes);Assert.False(w.Partial);});
        Assert.Equal(120,CycleWeek.Summarize([run with {Minutes=88},recovery,race],start,end)[0].Minutes);
    }

    [Fact]
    public void RecognitionUsesDistinctConsecutiveWeeksAndTheAthletesEffort()
    {
        var d=new DateTime(2027,2,1);
        var light=new CrossTrainingEntry(d,CrossSport.Pilates,40,2);
        var hard=new CrossTrainingEntry(d.AddDays(2),CrossSport.Basketball,60,8);
        var other=new CrossTrainingEntry(d.AddDays(4),CrossSport.Other,90,7);
        var found=CrossTrainingPatterns.Detect([other,other,hard,light,hard with {Date=hard.Date.AddDays(7)},
            light with {Date=d.AddDays(7),Minutes=50,Effort=4},other with {Date=other.Date.AddDays(14)}]);
        Assert.Equal([new CrossTrainingSlot(0,CrossSport.Pilates,45,3),new CrossTrainingSlot(2,CrossSport.Basketball,60,8)],found);
        Assert.False(found[0].IsHard);
        Assert.True(found[1].IsHard);
    }
}
