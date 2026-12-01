namespace TrainerApp.Models;

public enum Intensity { Easy, Moderate, Hard }

// One Strava activity reduced to training facts: no name, id, route or heart-rate stream. Never persisted.
public sealed record StravaHistoryActivity(string Sport, DateTime LocalStart, double Meters, int MovingSeconds,
    double? AvgHr, double? MaxHr, double Elevation, int? WorkoutType, int? AthleteCount = null);

public sealed record DisciplineHistory(int Sessions, int MinutesPerWeek, double KmPerWeek, double SessionsPerWeek,
    int AverageWeeklyMinutes, int LongestMinutes, double LongestKm, int RegularWeeks, int? PaceSecondsPerKm,
    double? SpeedKmh, int EasyPercent, int ModeratePercent, int HardPercent, int? TrendPercent)
{
    // Enough recent rhythm to prefill the planner's required history fields.
    public bool Recent => MinutesPerWeek >= 15 && SessionsPerWeek > 0;
}

public sealed record HistoryWeek(DateTime Monday, int RunMinutes, int RideMinutes, int OtherMinutes, int Sessions)
{
    public int Total => RunMinutes + RideMinutes + OtherMinutes;
}

public sealed record HistoryMix(SportType? Sport, CrossSport? Cross, int Sessions, int Minutes, int Percent);

public sealed record HistoryRoutine(CrossTrainingSlot Slot, int Weeks, Intensity Intensity)
{
    public bool Strong => Weeks >= 4;
}

public sealed record RoutinePlacement(IReadOnlyList<HistoryRoutine> Added, IReadOnlyList<HistoryRoutine> Skipped, int? MovedLongDayFrom);

public sealed record StravaHistory(DateTime Today, int Activities, bool Truncated, bool HeartRate,
    DisciplineHistory Run, DisciplineHistory Ride, int OtherMinutesPerWeek, IReadOnlyList<HistoryMix> Mix,
    IReadOnlyList<HistoryWeek> Weeks, IReadOnlyList<HistoryRoutine> Routines, IReadOnlyList<CrossTrainingEntry> CrossEntries)
{
    public const int PlanningWeeks = 32;
    public const int Days = PlanningWeeks * 7;
    private const int CoachDays = 90;
    internal StravaHistory? RecentForCoach { get; private init; }
    public const int RoutineDays = 56;

    public DisciplineHistory For(SportType sport) => sport == SportType.Run ? Run : Ride;
    public DisciplineHistory Other(SportType sport) => sport == SportType.Run ? Ride : Run;
    /// <summary>Second-highest plausible recorded maximum heart rate (needs at least five readings).</summary>
    public int? MaxHeartRate { get; init; }
    /// <summary>The run with the fastest 10 km equivalent (Riegel) in the last 16 weeks, at least 3 km long.</summary>
    public RunBenchmark? BestRun { get; init; }
    /// <summary>Seasonal rides seen in the history: indoor in winter, outdoor in summer.</summary>
    public IReadOnlyList<SeasonalActivity> Seasonal { get; init; } = [];
    /// <summary>Weekday (Mon=0) of a recurring run-club session: a Strava "workout" run or a group run at a solid effort.</summary>
    public int? ClubDay { get; init; }

    public static DateTime Monday(DateTime d) => d.Date.AddDays(-(((int)d.DayOfWeek + 6) % 7));
    public static int Weekday(DateTime d) => ((int)d.DayOfWeek + 6) % 7;

    public static (SportType? Sport, CrossSport Cross) Classify(string? sport) => sport switch
    {
        "Run" or "TrailRun" or "VirtualRun" => (SportType.Run, CrossSport.Other),
        "Ride" or "GravelRide" or "MountainBikeRide" or "VirtualRide" or "Velomobile" or "Handcycle" => (SportType.Ride, CrossSport.Other),
        "Pilates" => (null, CrossSport.Pilates),
        "Basketball" => (null, CrossSport.Basketball),
        "WeightTraining" => (null, CrossSport.Strength),
        "Yoga" => (null, CrossSport.Yoga),
        "Swim" => (null, CrossSport.Swim),
        "Walk" or "Hike" or "Snowshoe" => (null, CrossSport.Walk),
        "HighIntensityIntervalTraining" or "Crossfit" => (null, CrossSport.Hiit),
        "Soccer" or "Volleyball" or "Cricket" => (null, CrossSport.TeamSport),
        "Tennis" or "Squash" or "Padel" or "Badminton" or "Pickleball" or "Racquetball" or "TableTennis" => (null, CrossSport.Racket),
        "Elliptical" or "Rowing" or "VirtualRow" or "StairStepper" or "NordicSki" or "RollerSki" or "BackcountrySki" or
            "Kayaking" or "Canoeing" or "StandUpPaddling" or "IceSkate" or "InlineSkate" or "Dance" or
            "EBikeRide" or "EMountainBikeRide" => (null, CrossSport.Cardio),
        _ => (null, CrossSport.Other)
    };

    // Typical session load without heart rate; the athlete can still edit every slot.
    public static int DefaultEffort(CrossSport sport) => sport switch
    {
        CrossSport.Yoga or CrossSport.Walk => 2,
        CrossSport.Pilates => 3,
        CrossSport.Strength or CrossSport.Swim or CrossSport.Cardio => 5,
        CrossSport.Racket => 6,
        CrossSport.Basketball or CrossSport.Hiit or CrossSport.TeamSport => 7,
        _ => 4
    };

    public static Intensity FromEffort(int effort) => effort >= 7 ? Intensity.Hard : effort >= 5 ? Intensity.Moderate : Intensity.Easy;

    // Average heart rate as a share of the highest reliably observed maximum, on the 1–10 session-RPE scale
    // (≈50 % HRmax very light, 70 % light-moderate, 80 % hard-ish, 90 % very hard).
    internal static int EffortFromHr(double ratio) => Math.Clamp((int)Math.Round((ratio - .48) * 20, MidpointRounding.AwayFromZero), 1, 10);

    // Stop-and-go sports (sprints, jumps, changes of direction) load more than their average heart rate shows.
    internal static bool Intermittent(CrossSport sport) => sport is CrossSport.Basketball or CrossSport.TeamSport or CrossSport.Racket or CrossSport.Hiit;

    // Average heart rate hides the sprints, so a game is at least its sport's typical load, and long games
    // accumulate fatigue: a 100-minute basketball session is about as tiring as two hours at half-marathon pace.
    internal static int IntermittentEffort(int? hrEffort, CrossSport sport, int minutes) =>
        Math.Min(9, Math.Max((hrEffort ?? 0) + 1, DefaultEffort(sport)) + (minutes >= 60 ? 1 : 0) + (minutes >= 90 ? 1 : 0));

    public static StravaHistory Build(IReadOnlyList<StravaHistoryActivity> source, DateTime today, bool truncated)
    {
        var recentTruncated = truncated && source.All(r => r.LocalStart.Date > today.Date.AddDays(-CoachDays));
        return BuildWindow(source, today, truncated, Days, PlanningWeeks) with
        {
            RecentForCoach = BuildWindow(source, today, recentTruncated, CoachDays, 13)
        };
    }

    private static StravaHistory BuildWindow(IReadOnlyList<StravaHistoryActivity> source, DateTime today,
        bool truncated, int days, int weekCount)
    {
        today = today.Date;
        var rows = source.Where(r => r.MovingSeconds >= 60 && r.LocalStart.Date <= today && r.LocalStart.Date > today.AddDays(-days))
            .Select(r => (Row: r, Kind: Classify(r.Sport))).ToArray();
        var maxima = rows.Select(r => r.Row.MaxHr).OfType<double>().Where(h => h is >= 120 and <= 225).OrderDescending().ToArray();
        double? hrMax = maxima.Length >= 5 ? maxima[1] : null;
        double? Ratio(StravaHistoryActivity r) => hrMax is double max && r.AvgHr is >= 60 and <= 225 ? r.AvgHr / max : null;
        int Minutes(StravaHistoryActivity r) => (int)Math.Round(r.MovingSeconds / 60d);

        var medians = rows.Where(r => r.Kind.Sport != null && r.Row.Meters > 0 && r.Row.MovingSeconds >= 300)
            .GroupBy(r => r.Kind.Sport!.Value).ToDictionary(g => g.Key, g => Median(g.Select(r => r.Row.Meters / r.Row.MovingSeconds)));
        Intensity Level(StravaHistoryActivity r, SportType sport)
        {
            if (Ratio(r) is double ratio) return ratio < .80 ? Intensity.Easy : ratio < .87 ? Intensity.Moderate : Intensity.Hard;
            switch (r.WorkoutType)
            {
                case 1 or 11: return Intensity.Hard;
                case 3 or 12: return Intensity.Moderate;
                case 2: return Intensity.Easy;
            }
            if (!medians.TryGetValue(sport, out var median) || median <= 0 || r.Meters <= 0 || r.MovingSeconds < 300) return Intensity.Easy;
            var relative = r.Meters / r.MovingSeconds / median;
            return relative >= 1.08 && r.MovingSeconds < 75 * 60 ? Intensity.Hard : relative >= 1.03 ? Intensity.Moderate : Intensity.Easy;
        }
        int Effort(StravaHistoryActivity r, CrossSport sport) => Intermittent(sport)
            ? IntermittentEffort(Ratio(r) is double ratio ? EffortFromHr(ratio) : null, sport, Minutes(r))
            : Ratio(r) is double hr ? EffortFromHr(hr) : DefaultEffort(sport);

        DisciplineHistory Discipline(SportType sport)
        {
            var mine = rows.Where(r => r.Kind.Sport == sport).Select(r => r.Row).ToArray();
            StravaHistoryActivity[] Since(int days, int skip = 0) =>
                mine.Where(r => r.LocalStart.Date > today.AddDays(-days - skip) && r.LocalStart.Date <= today.AddDays(-skip)).ToArray();
            var last4 = Since(28);
            var previous4 = Since(28, 28);
            var last6 = Since(42);
            var paced = (last4.Any(r => r.Meters > 0) ? last4 : mine).Where(r => r.Meters > 0).ToArray();
            double km = paced.Sum(r => r.Meters) / 1000, hours = paced.Sum(r => r.MovingSeconds) / 3600d;
            var levels = mine.Select(r => Level(r, sport)).ToArray();
            int Share(Intensity level) => levels.Length == 0 ? 0 : (int)Math.Round(100d * levels.Count(l => l == level) / levels.Length);
            int easy = Share(Intensity.Easy), hard = Share(Intensity.Hard);
            int recent = last4.Sum(Minutes), before = previous4.Sum(Minutes);
            var weeks = mine.Select(r => Monday(r.LocalStart)).ToHashSet();
            var week = Monday(today);
            if (!weeks.Contains(week)) week = week.AddDays(-7);
            int regular = 0;
            while (regular < weekCount && weeks.Contains(week)) { regular++; week = week.AddDays(-7); }
            return new DisciplineHistory(mine.Length, (int)Math.Round(recent / 4d), Math.Round(last4.Sum(r => r.Meters) / 4000, 1),
                Math.Round(last4.Length / 4d, 1), (int)Math.Round(mine.Sum(Minutes) / (double)weekCount),
                last6.Select(Minutes).DefaultIfEmpty().Max(), Math.Round(last6.Select(r => r.Meters / 1000).DefaultIfEmpty().Max(), 1), regular,
                sport == SportType.Run && km > 0 ? (int)Math.Round(hours * 3600 / km) : null,
                sport == SportType.Ride && hours > 0 && km > 0 ? Math.Round(km / hours, 1) : null,
                easy, levels.Length == 0 ? 0 : 100 - easy - hard, hard,
                before > 0 ? (int)Math.Round(100d * (recent - before) / before) : null);
        }

        var crossRows = rows.Where(r => r.Kind.Sport == null)
            .Select(r => (r.Row, Sport: r.Kind.Cross, Effort: Effort(r.Row, r.Kind.Cross))).ToArray();
        var firstMonday = Monday(today).AddDays(-7 * (weekCount - 1));
        var weeksSeries = Enumerable.Range(0, weekCount).Select(i =>
        {
            var monday = firstMonday.AddDays(i * 7);
            var inWeek = rows.Where(r => Monday(r.Row.LocalStart) == monday).ToArray();
            return new HistoryWeek(monday, inWeek.Where(r => r.Kind.Sport == SportType.Run).Sum(r => Minutes(r.Row)),
                inWeek.Where(r => r.Kind.Sport == SportType.Ride).Sum(r => Minutes(r.Row)),
                inWeek.Where(r => r.Kind.Sport == null).Sum(r => Minutes(r.Row)), inWeek.Length);
        }).ToArray();

        int total = Math.Max(1, rows.Sum(r => Minutes(r.Row)));
        var mix = rows.GroupBy(r => (r.Kind.Sport, Cross: r.Kind.Sport == null ? r.Kind.Cross : (CrossSport?)null))
            .Select(g => new HistoryMix(g.Key.Sport, g.Key.Cross, g.Count(), g.Sum(r => Minutes(r.Row)),
                (int)Math.Round(100d * g.Sum(r => Minutes(r.Row)) / total)))
            .OrderByDescending(m => m.Minutes).ToArray();

        var recentCross = crossRows.Where(r => r.Row.LocalStart.Date > today.AddDays(-RoutineDays)).ToArray();
        var routines = recentCross.GroupBy(r => (Day: Weekday(r.Row.LocalStart), r.Sport))
            .Select(g =>
            {
                var weeks = g.Select(r => Monday(r.Row.LocalStart)).Distinct().Order().ToArray();
                bool consecutive = weeks.Zip(weeks.Skip(1)).Any(p => (p.Second - p.First).Days == 7);
                bool current = g.Max(r => r.Row.LocalStart.Date) > today.AddDays(-21);
                if (weeks.Length < 3 || !consecutive || !current) return null;
                int effort = Math.Clamp(MedianInt(g.Select(r => r.Effort)), 1, 10);
                var slot = new CrossTrainingSlot(g.Key.Day, g.Key.Sport, Math.Clamp(MedianInt(g.Select(r => Minutes(r.Row))), 5, 480), effort);
                return new HistoryRoutine(slot, weeks.Length, FromEffort(effort));
            })
            .OfType<HistoryRoutine>()
            .GroupBy(r => r.Slot.Day)
            .Select(g => g.OrderByDescending(r => r.Weeks).ThenByDescending(r => r.Slot.Minutes).ThenBy(r => r.Slot.Sport).First())
            .OrderBy(r => r.Slot.Day).ToArray();

        var entries = recentCross.GroupBy(r => (r.Row.LocalStart.Date, r.Sport))
            .Select(g => new CrossTrainingEntry(g.Key.Date, g.Key.Sport, Math.Clamp(g.Sum(r => Minutes(r.Row)), 5, 480),
                Math.Clamp(g.Max(r => r.Effort), 1, 10)))
            .OrderByDescending(e => e.Date).ThenBy(e => e.Sport).Take(CrossTrainingPatterns.MaxEntries)
            .OrderBy(e => e.Date).ThenBy(e => e.Sport).ToArray();

        int otherRecent = crossRows.Where(r => r.Row.LocalStart.Date > today.AddDays(-28)).Sum(r => Minutes(r.Row));
        var best = rows.Where(r => r.Kind.Sport == SportType.Run && r.Row.Meters >= 3000 && r.Row.LocalStart.Date > today.AddDays(-112))
            .Select(r => new RunBenchmark(Math.Round(r.Row.Meters / 1000, 2), r.Row.MovingSeconds, r.Row.LocalStart.Date))
            .Where(b => b.SecondsPerKm is >= 150 and <= 720)
            .MinBy(b => b.Equivalent(10));
        // Strava marks trainer rides as VirtualRide; default seasons cover months not in the window.
        var seasonal = rows.Where(r => r.Kind.Sport == SportType.Ride)
            .GroupBy(r => r.Row.Sport == "VirtualRide")
            .Where(g => g.Count() >= 4)
            .Select(g => new SeasonalActivity(SportType.Ride, g.Key,
                g.Select(r => 1 << (r.Row.LocalStart.Month - 1)).Aggregate(g.Key ? SeasonalActivity.Winter : SeasonalActivity.Summer, (a, b) => a | b),
                Math.Clamp(MedianInt(g.Select(r => Minutes(r.Row))), 20, 180)))
            .ToArray();
        if (seasonal.Length == 2)
        {
            // Both habits: keep each to its own months so the calendar alternates rather than doubling up.
            var months = new int[12];
            foreach (var r in rows.Where(r => r.Kind.Sport == SportType.Ride))
                months[r.Row.LocalStart.Month - 1] += r.Row.Sport == "VirtualRide" ? 1 : -1;
            int indoor = SeasonalActivity.Winter, outdoor = SeasonalActivity.Summer;
            for (int m = 0; m < 12; m++)
                if (months[m] > 0) { indoor |= 1 << m; outdoor &= ~(1 << m); }
                else if (months[m] < 0) { outdoor |= 1 << m; indoor &= ~(1 << m); }
            seasonal = seasonal.Select(s => s with { MonthsMask = s.Indoor ? indoor : outdoor }).ToArray();
        }
        // Same weekday in at least 3 of the last 8 weeks (two in a row, one in the last 3 weeks), and most runs that day.
        var clubDay = rows.Where(r => r.Kind.Sport == SportType.Run && r.Row.WorkoutType != 2 &&
                r.Row.LocalStart.Date > today.AddDays(-RoutineDays)).Select(r => r.Row)
            .GroupBy(r => Weekday(r.LocalStart))
            .Select(g =>
            {
                var club = g.Where(r => r.WorkoutType == 3 || r.AthleteCount >= 2 && Level(r, SportType.Run) != Intensity.Easy).ToArray();
                var weeks = club.Select(r => Monday(r.LocalStart)).Distinct().Order().ToArray();
                bool consecutive = weeks.Zip(weeks.Skip(1)).Any(p => (p.Second - p.First).Days == 7);
                bool current = club.Length > 0 && club.Max(r => r.LocalStart.Date) > today.AddDays(-21);
                return (Day: g.Key, Weeks: weeks.Length, Ok: weeks.Length >= 3 && consecutive && current && club.Length * 2 > g.Count());
            })
            .Where(x => x.Ok).OrderByDescending(x => x.Weeks).ThenBy(x => x.Day).Select(x => (int?)x.Day).FirstOrDefault();
        return new StravaHistory(today, rows.Length, truncated, hrMax != null, Discipline(SportType.Run), Discipline(SportType.Ride),
            (int)Math.Round(otherRecent / 4d), mix, weeksSeries, routines, entries)
        {
            MaxHeartRate = hrMax is double max ? (int)Math.Round(max) : null,
            BestRun = best,
            Seasonal = seasonal,
            ClubDay = clubDay
        };
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? 0 : (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
    }

    private static int MedianInt(IEnumerable<int> values) => (int)Math.Round(Median(values.Select(v => (double)v)), MidpointRounding.AwayFromZero);
}
