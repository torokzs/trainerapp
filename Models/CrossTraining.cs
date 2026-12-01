namespace TrainerApp.Models;

// Stored as integers in saved preferences: append new values, never reorder.
public enum CrossSport { Pilates, Basketball, Other, Strength, Yoga, Swim, Walk, Hiit, TeamSport, Racket, Cardio }
public sealed record CrossTrainingEntry(DateTime Date, CrossSport Sport, int Minutes, int Effort);
public sealed record CrossTrainingSlot(int Day, CrossSport Sport, int Minutes, int Effort)
{
    public bool IsHard => Effort >= 7;
    /// <summary>Session load (Foster session-RPE): minutes × effort.</summary>
    public int Load => Minutes * Effort;
}

public static class CrossTrainingPatterns
{
    public const int MaxEntries = 32;

    public static string EffortLabel(int effort, bool hu) => effort switch
    {
        <= 2 => hu ? "nagyon könnyű" : "very easy",
        <= 4 => hu ? "könnyű" : "easy",
        <= 6 => hu ? "közepes" : "moderate",
        <= 8 => hu ? "kemény" : "hard",
        _ => hu ? "nagyon kemény" : "very hard"
    };

    /// <summary>
    /// The same session load expressed as running minutes: hard sessions as half-marathon race pace (effort ≈ 7.5),
    /// lighter ones as easy running (effort ≈ 3).
    /// </summary>
    public static string RunEquivalent(int minutes, int effort, bool hu)
    {
        int load = minutes * effort;
        return effort >= 6
            ? (hu ? $"≈ {RoundFive(load / 7.5)} perc félmaraton-tempójú futás" : $"≈ {RoundFive(load / 7.5)} min at half-marathon race pace")
            : (hu ? $"≈ {RoundFive(load / 3d)} perc könnyű futás" : $"≈ {RoundFive(load / 3d)} min easy running");
    }

    private static int RoundFive(double minutes) => Math.Max(5, (int)Math.Round(minutes / 5) * 5);

    public static string Name(CrossSport sport, bool hu) => sport switch
    {
        CrossSport.Pilates => "Pilates",
        CrossSport.Basketball => hu ? "Kosárlabda" : "Basketball",
        CrossSport.Strength => hu ? "Erősítés" : "Strength",
        CrossSport.Yoga => hu ? "Jóga" : "Yoga",
        CrossSport.Swim => hu ? "Úszás" : "Swimming",
        CrossSport.Walk => hu ? "Séta/túra" : "Walk/hike",
        CrossSport.Hiit => "HIIT",
        CrossSport.TeamSport => hu ? "Csapatsport" : "Team sport",
        CrossSport.Racket => hu ? "Ütős sport" : "Racket sport",
        CrossSport.Cardio => hu ? "Kardió" : "Cardio",
        _ => hu ? "Egyéb sport" : "Other sport"
    };
    public static bool Valid(CrossTrainingEntry e, DateTime today) =>
        Enum.IsDefined(e.Sport) && e.Minutes is >= 5 and <= 480 && e.Effort is >= 1 and <= 10 &&
        e.Date.Date <= today.Date && e.Date.Date > today.Date.AddDays(-56);

    public static IReadOnlyList<CrossTrainingSlot> Detect(IReadOnlyList<CrossTrainingEntry> entries)
    {
        static int Median(IEnumerable<int> values)
        {
            var sorted = values.Order().ToArray();
            return (int)Math.Ceiling((sorted[(sorted.Length-1)/2] + sorted[sorted.Length/2]) / 2d);
        }
        return entries.GroupBy(e => (Day: ((int)e.Date.DayOfWeek + 6) % 7, e.Sport))
            .Select(g => (g.Key, Entries: g.DistinctBy(e => e.Date.Date).OrderBy(e => e.Date).ToArray()))
            .Where(g => g.Entries.Zip(g.Entries.Skip(1)).Any(pair => (pair.Second.Date.Date-pair.First.Date.Date).Days == 7))
            .OrderBy(g => g.Key.Day).ThenBy(g => g.Key.Sport)
            .Select(g => new CrossTrainingSlot(g.Key.Day, g.Key.Sport, Median(g.Entries.Select(e=>e.Minutes)), Median(g.Entries.Select(e=>e.Effort))))
            .ToArray();
    }
}
