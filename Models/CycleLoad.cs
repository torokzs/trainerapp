namespace TrainerApp.Models;

public sealed record CycleSession(int PlanId, DateTime Date, WorkoutType Type, TrainingPhase Phase, int? Minutes, int WeekNumber);

public sealed record CycleWeek(DateTime Start, int Minutes, int Sessions, int Longest, TrainingPhase? Phase,
    bool Recovery, bool Race, bool Partial)
{
    public static List<CycleWeek> Summarize(IEnumerable<CycleSession> sessions, DateTime from, DateTime until)
    {
        static DateTime Monday(DateTime d) => d.Date.AddDays(-((int)d.DayOfWeek + 6) % 7);
        var days = sessions.Where(s => s.Date.Date >= from.Date && s.Date.Date <= until.Date)
            .ToLookup(s => Monday(s.Date));
        var result = new List<CycleWeek>();
        for (var start = Monday(from); start <= until.Date; start = start.AddDays(7))
        {
            var week = days[start];
            var training = week.Where(s => s.Type is not (WorkoutType.Rest or WorkoutType.Race)).ToArray();
            var anchor = training.OrderByDescending(s => s.Phase).FirstOrDefault();
            result.Add(new(start, training.Sum(s => s.Minutes ?? 0), training.Length,
                training.Select(s => s.Minutes ?? 0).DefaultIfEmpty().Max(), anchor?.Phase,
                anchor is { WeekNumber: > 0, Phase: not TrainingPhase.Taper } && anchor.WeekNumber % 4 == 0,
                week.Any(s => s.Type == WorkoutType.Race), start < from.Date || start.AddDays(6) > until.Date));
        }
        return result;
    }
}
