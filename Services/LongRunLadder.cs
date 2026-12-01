using TrainerApp.Models;

namespace TrainerApp.Services;

/// <summary>
/// Long-session progression, the backbone of an endurance build. Runs are planned in kilometres, rides in minutes.
/// A normal week adds about 12 % (marathon 1.5–3 km, half marathon 1–2 km), every fourth week steps back to 70 %,
/// the peak holds by alternating the full and an 80 % long run, then the last three (marathon) or two weeks shorten it.
/// A marathon build therefore reaches several half-marathon-plus runs and one or two runs over 30 km.
/// </summary>
public static class LongRunLadder
{
    static bool Run(Goal g) => g.SportType == SportType.Run;

    /// <summary>Long-run pace in s/km: the middle of the goal's long-run range, else the athlete's own longest run.</summary>
    public static double Pace(Goal g, TimeSpan? goalTime, RunBenchmark? best)
    {
        if (Run(g) && goalTime is { } time)
        {
            var (fast, slow) = TrainingTargets.PaceRange(Zone.Long, time, g.TargetDistanceKm, best);
            return (fast + slow) / 2;
        }
        if (g.LongestKm is double km && km > 0 && g.LongestMinutes is int minutes && minutes > 0) return Math.Clamp(minutes * 60 / km, 240, 720);
        return 450;
    }

    /// <summary>The longest session of the build: marathon 32 km, half marathon 20 km (never over 4 hours at long-run pace);
    /// rides use the distance's ceiling in minutes.</summary>
    public static double Peak(Goal g, double pace) => Run(g)
        ? Math.Min(g.TargetDistanceKm >= 40 ? 32 : g.TargetDistanceKm >= 30 ? 28 : g.TargetDistanceKm >= 21 ? 20 : g.TargetDistanceKm >= 10 ? 15 : 12,
            Math.Floor(240 * 60 / pace * 2) / 2)
        : RaceAdvisor.LongRange(g).LongCeiling;

    /// <summary>Longest session expected before the taper: marathon 28 km, 30 km+ 24 km, half marathon 16 km; rides in minutes.</summary>
    public static double Rehearsal(Goal g, double pace) => Run(g)
        ? g.TargetDistanceKm >= 21 ? Math.Min(g.TargetDistanceKm >= 40 ? 28 : g.TargetDistanceKm >= 30 ? 24 : 16, Peak(g, pace) - 2) : 0
        : RaceAdvisor.LongRange(g).MinimumRehearsal;

    public static double Round(Goal g, double value) => Run(g) ? Math.Round(value * 2) / 2 : Math.Round(value / 5) * 5;

    // A start derived from minutes rounds down: the first long run never exceeds the recent longest one.
    public static double Start(Goal g, double pace) => Math.Min(Peak(g, pace), Run(g)
        ? g.LongestKm is double km && km > 0 ? Round(g, km) : Math.Max(1, Math.Floor((g.LongestMinutes ?? 30) * 60 / pace * 2) / 2)
        : g.LongestMinutes ?? 60);

    static double Growth(Goal g, double level)
    {
        if (!Run(g)) return Math.Clamp(level * .10, 10, 20);
        var (min, max) = g.TargetDistanceKm >= 30 ? (1.5, 3.0) : g.TargetDistanceKm >= 21 ? (1.0, 2.0) : g.TargetDistanceKm >= 10 ? (1.0, 1.5) : (.5, 1.0);
        return Math.Clamp(level * .12, min, max);
    }

    // Base phase: durable, but not yet race-specific. Never below what the athlete already does.
    static double BaseCap(Goal g, double pace, double level) =>
        Math.Max(Math.Min(level, Peak(g, pace)), Run(g) ? Round(g, PlanPhases.BaseLongCap(g) * 60 / pace) : PlanPhases.BaseLongCap(g));

    /// <summary>Days before the race from which the long session shortens (marathon and longer runs: three weeks).</summary>
    public static int Boundary(Goal g) => Run(g) && g.TargetDistanceKm >= 30 ? 21 : 14;

    public sealed class State(Goal goal, double pace)
    {
        bool started;
        public Goal Goal { get; private set; } = goal;
        public double Pace { get; private set; } = pace;
        public double Level { get; private set; } = Start(goal, pace);

        /// <summary>The next race of the same sport continues from the current level.</summary>
        public void Retarget(Goal g, double pace)
        {
            if (g.Id == Goal.Id && g.SportType == Goal.SportType) { Pace = pace; return; }
            Goal = g;
            Pace = pace;
            Level = Math.Min(Level, Peak(g, pace));
        }

        /// <summary>This week's long session (km or minutes); a normal week moves the ladder up.</summary>
        public double Next(TrainingPhase phase, bool light, int daysToRace)
        {
            var g = Goal;
            double peak = Peak(g, Pace);
            int boundary = Boundary(g);
            if (daysToRace <= boundary)
                return Round(g, Level * (boundary == 21 ? daysToRace >= 15 ? .75 : .5 : daysToRace >= 8 ? .75 : .55));
            if (light) return Round(g, Level * .7);
            double cap = phase == TrainingPhase.Base ? BaseCap(g, Pace, Level) : peak;
            double next = Math.Min(cap, started ? Round(g, Level + Growth(g, Level)) : Level);
            started = true;
            // Holding the peak: full and 80 % long runs alternate so that the last one before the shortening is the full one.
            if (phase != TrainingPhase.Base && next >= peak && (daysToRace - boundary - 1) / 7 % 2 == 1)
                return Round(g, peak * .8);
            Level = Math.Max(Level, next);
            return next;
        }
    }

    /// <summary>Longest long session the ladder reaches before the shortening, for a long day every week from today.</summary>
    public static double Reachable(Goal g, double pace, RacePhases phases, DateTime today, int longDay)
    {
        var state = new State(g, pace);
        var start = RaceCalendar.Monday(today);
        double best = 0;
        for (int week = 0; ; week++)
        {
            var date = start.AddDays(7 * week + longDay);
            int days = (g.EventDate.Date - date).Days;
            if (days <= Boundary(g)) break;
            if (date < today.Date) continue;
            var phase = phases.At(date);
            double value = state.Next(phase, week % 4 == 3 && phase != TrainingPhase.Taper, days);
            best = Math.Max(best, value);
        }
        return best;
    }
}
