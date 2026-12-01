namespace TrainerApp.Models;

/// <summary>A recorded run used to estimate current running fitness.</summary>
public sealed record RunBenchmark(double Km, int Seconds, DateTime Date)
{
    public double SecondsPerKm => Seconds / Km;
    // Riegel (1981): T2 = T1 · (D2 / D1)^1.06, reliable for roughly 3 km to the marathon.
    public double Equivalent(double km) => Seconds * Math.Pow(km / Km, 1.06);
}

/// <summary>A sport the athlete does in certain months, e.g. trainer rides in winter.</summary>
public sealed record SeasonalActivity(SportType Sport, bool Indoor, int MonthsMask, int Minutes)
{
    public const int Winter = 1 | 2 | 4 | 1024 | 2048;      // Nov–Mar
    public const int Summer = 8 | 16 | 32 | 64 | 128 | 256 | 512; // Apr–Oct
    public bool InSeason(DateTime date) => (MonthsMask & (1 << (date.Month - 1))) != 0;

    public string Name(bool hu) => (Sport, Indoor) switch
    {
        (SportType.Ride, true) => hu ? "Szobakerékpár / görgő" : "Indoor bike / trainer",
        (SportType.Ride, false) => hu ? "Kerékpározás" : "Outdoor ride",
        (_, true) => hu ? "Futópad" : "Treadmill",
        _ => hu ? "Futás" : "Run"
    };

    public string Months(bool hu)
    {
        string[] names = hu ? ["jan", "febr", "márc", "ápr", "máj", "jún", "júl", "aug", "szept", "okt", "nov", "dec"]
            : ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];
        if (MonthsMask == 0) return "–";
        if (MonthsMask == 4095) return hu ? "egész évben" : "all year";
        // Start the description at the first month of a run that follows an off month.
        int start = Enumerable.Range(0, 12).First(m => (MonthsMask & (1 << m)) != 0 && (MonthsMask & (1 << ((m + 11) % 12))) == 0);
        var parts = new List<string>();
        for (int i = 0, m = start; i < 12; )
        {
            if ((MonthsMask & (1 << m)) == 0) { i++; m = (m + 1) % 12; continue; }
            int first = m, length = 0;
            while (i < 12 && (MonthsMask & (1 << m)) != 0) { length++; i++; m = (m + 1) % 12; }
            parts.Add(length == 1 ? names[first] : $"{names[first]}–{names[(first + length - 1) % 12]}");
        }
        return string.Join(", ", parts);
    }
}

public enum Zone { Recovery, Easy, Long, Steady, RaceRhythm, Threshold, Interval }

/// <summary>Pace and heart-rate targets derived from the satisfied finish time and recent Strava runs.</summary>
public static class TrainingTargets
{
    public static string Pace(double secondsPerKm)
    {
        var s = (int)Math.Round(secondsPerKm);
        return $"{s / 60}:{s % 60:D2}";
    }

    public static string Time(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}" : $"{t.Minutes}:{t.Seconds:D2}";

    public static TimeSpan Riegel(TimeSpan time, double fromKm, double toKm) =>
        TimeSpan.FromSeconds(Math.Round(time.TotalSeconds * Math.Pow(toKm / fromKm, 1.06)));

    // Share of maximum heart rate per zone (running and cycling).
    public static (double Low, double High) HeartRate(Zone zone, SportType sport, double raceKm = 42.2) => (sport, zone) switch
    {
        (_, Zone.Recovery) => (.55, .68),
        (SportType.Run, Zone.Easy or Zone.Long) => (.65, .78),
        (SportType.Run, Zone.Steady) => (.75, .82),
        (SportType.Run, Zone.RaceRhythm) => raceKm >= 30 ? (.78, .86) : raceKm >= 15 ? (.84, .89) : (.87, .92),
        (SportType.Run, Zone.Threshold) => (.86, .91),
        (SportType.Run, Zone.Interval) => (.91, .96),
        (_, Zone.Easy or Zone.Long) => (.65, .75),
        (_, Zone.Steady or Zone.RaceRhythm) => (.76, .85),
        (_, Zone.Threshold) => (.86, .92),
        _ => (.92, .97)
    };

    public static string HeartRateText(Zone zone, SportType sport, int? maxHr, bool hu, double raceKm = 42.2)
    {
        var (low, high) = HeartRate(zone, sport, raceKm);
        return HeartRateText(low, high, maxHr, hu);
    }

    public static string HeartRateText(double low, double high, int? maxHr, bool hu)
    {
        return maxHr is int max
            ? (hu ? $"pulzus {Math.Round(low * max)}–{Math.Round(high * max)}" : $"HR {Math.Round(low * max)}–{Math.Round(high * max)}")
            : (hu ? $"pulzus a max. {low * 100:0}–{high * 100:0}%-a" : $"HR {low * 100:0}–{high * 100:0}% of max");
    }

    /// <summary>Current marathon-equivalent time from the best recent run, or null without Strava runs.</summary>
    public static TimeSpan? CurrentEquivalent(RunBenchmark? best, double km) =>
        best is null ? null : TimeSpan.FromSeconds(Math.Round(best.Equivalent(km)));

    /// <summary>
    /// Pace range in seconds per km. Race-specific work uses the satisfied goal pace; easy and long runs use the
    /// slower of goal-based and current fitness so a stretching target never makes easy days hard.
    /// </summary>
    public static (double Fast, double Slow) PaceRange(Zone zone, TimeSpan goal, double raceKm, RunBenchmark? best)
    {
        double GoalEq(double km) => goal.TotalSeconds * Math.Pow(km / raceKm, 1.06) / km;
        double CurrentEq(double km) => best is null ? GoalEq(km) : Math.Max(GoalEq(km), best.Equivalent(km) / km);
        double marathon = CurrentEq(42.195), goalPace = goal.TotalSeconds / raceKm;
        return zone switch
        {
            Zone.Recovery => (marathon * 1.25, marathon * 1.38),
            Zone.Easy => (marathon * 1.13, marathon * 1.25),
            Zone.Long => (marathon * 1.10, marathon * 1.20),
            Zone.Steady => (marathon * 1.04, marathon * 1.10),
            Zone.RaceRhythm => (goalPace * .985, goalPace * 1.015),
            Zone.Threshold => (GoalEq(10) * 1.02, GoalEq(10) * 1.06),
            _ => (GoalEq(5) * .98, GoalEq(5) * 1.02)
        };
    }

    public static string PaceText((double Fast, double Slow) range) => $"{Pace(range.Fast)}–{Pace(range.Slow)} /km";

    /// <summary>
    /// Reads a finish time typed as "4:30" (h:mm), "25:00" (mm:ss), "4:30:00" or "270" (minutes).
    /// A two-part value is read as h:mm first, then mm:ss; the first reading with a plausible pace or speed wins.
    /// </summary>
    public static TimeSpan? ParseFinishTime(string? text, SportType sport, double km)
    {
        if (string.IsNullOrWhiteSpace(text) || !(km > 0)) return null;
        var parts = text.Trim().Split(':', '.', ',');
        var n = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
            if (!int.TryParse(parts[i].Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out n[i]) || n[i] > 6000) return null;
        TimeSpan[] readings = n switch
        {
            [var minutes] => [TimeSpan.FromMinutes(minutes)],
            [var a, var b] when b < 60 => [new TimeSpan(a, b, 0), new TimeSpan(0, a, b)],
            [var h, var m, var s] when m < 60 && s < 60 => [new TimeSpan(h, m, s)],
            _ => []
        };
        foreach (var t in readings)
            if (t > TimeSpan.Zero && (sport == SportType.Run ? t.TotalSeconds / km is >= 150 and <= 900 : km / t.TotalHours is >= 8 and <= 60))
                return t;
        return null;
    }
}
