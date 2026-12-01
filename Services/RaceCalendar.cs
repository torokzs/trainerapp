using System.Globalization;
using TrainerApp.Models;

namespace TrainerApp.Services;

public class PlanInputException(string message) : Exception(message);

public sealed record CalendarDraft(Dictionary<int, List<Workout>> Workouts)
{
    /// <summary>What the athlete should know or change (fixed sessions thinning out, ambitious targets…). Never blocks the calendar.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>
/// The AI coach's week-by-week adjustments (keyed by event id and 1-based plan week). The calendar applies them only
/// within its safety limits: long runs grow at most 3 km over the longest so far, never in cutback or taper weeks.
/// </summary>
public sealed class PlanOverrides
{
    public Dictionary<(int Goal, int Week), double> LongKm { get; } = [];
    /// <summary>Tempo or Intervals sets the week's quality session; Easy removes it.</summary>
    public Dictionary<(int Goal, int Week), WorkoutType> Quality { get; } = [];
    public bool IsEmpty => LongKm.Count == 0 && Quality.Count == 0;
}

public static class RaceCalendar
{
    public static CalendarDraft Preview(IReadOnlyList<Goal> goals, SchedulePreferences prefs, DateTime today,
        bool hu, IReadOnlyList<Workout>? completed = null, PlanOverrides? overrides = null)
    {
        var warnings = new List<string>();
        return new(Build(goals, prefs, today, hu, completed, warnings, overrides)) { Warnings = warnings };
    }

    /// <summary>An AI long-run distance clamped to the safe range around the ladder's own value.</summary>
    internal static double GuardLongKm(double ai, double ladder, double bestSoFar, double pace, bool holdBack)
    {
        double floor = Math.Max(ladder * .75, 30 * 60 / pace);
        double ceiling = holdBack ? ladder : Math.Max(ladder, Math.Min(Math.Min(ladder + 3, bestSoFar + 3), Math.Min(35, 250 * 60 / pace)));
        return Math.Round(Math.Clamp(ai, Math.Min(floor, ceiling), ceiling) * 2) / 2;
    }

    public static DateTime Monday(DateTime date) => date.Date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
    internal static int TaperDays(Goal g) => RaceAdvisor.LongRange(g).MinimumRehearsal >= 95 ? 14 : 7;

    internal static List<int> SelectDays(List<int> available, int count, SchedulePreferences prefs)
    {
        var days = new List<int>();
        foreach (var day in new int?[] { prefs.PreferredLongRunDay, prefs.ClubTrainingDay })
            if (day is int i && available.Contains(i) && !days.Contains(i) && days.Count < count) days.Add(i);
        while (days.Count < Math.Min(count, available.Count))
            days.Add(available.Except(days)
                .OrderByDescending(i => !days.Any(d => RaceAdvisor.QualityDay(d, prefs)) && RaceAdvisor.QualityDay(i, prefs))
                .ThenByDescending(i => days.Count == 0 ? 0 : days.Min(d => RaceAdvisor.Gap(i, d))).ThenBy(i => i).First());
        return days;
    }

    /// <summary>Dated phases of every selected race; a later race of the same sport starts after the earlier one.</summary>
    public static List<RacePhases> Phases(IReadOnlyList<(Goal Goal, TrainingMethodology Method)> races, DateTime today) =>
        races.OrderBy(r => r.Goal.EventDate).Select(r => PlanPhases.For(r.Goal, r.Method,
            races.Where(o => o.Goal.SportType == r.Goal.SportType && o.Goal.EventDate.Date < r.Goal.EventDate.Date)
                .Select(o => (DateTime?)o.Goal.EventDate.Date.AddDays(1)).DefaultIfEmpty(null).Max() is DateTime after && after > today.Date ? after : today.Date))
            .ToList();

    private sealed class Slot(Goal goal, DateTime date, TrainingMethodology method, TrainingPhase phase, bool light, bool postRace)
    {
        public readonly Goal Goal = goal;
        public readonly DateTime Date = date;
        public readonly TrainingMethodology Method = method;
        public readonly TrainingPhase Phase = phase;
        public readonly bool Light = light, PostRace = postRace;
        public bool AerobicSupport, Club, ClubCalmed, Variant, Extra, TempoFinish, TempoRide;
        public SeasonalActivity? Ride;
        public WorkoutType Type = WorkoutType.Easy;
        public double Minutes;
        // Long runs: exact distance from the ladder, its pace (s/km) and the race-pace kilometres at the end.
        public double Km, Pace, FinishKm;
        public int Day => (Date - Monday(Date)).Days;
    }

    private sealed record Targets(TimeSpan? Goal, RunBenchmark? Best, int? MaxHr, double RaceKm);

    // Minutes the other sessions grow towards (by distance tier and phase). Every session is at least 30 minutes.
    private static double SupportTarget(Slot s)
    {
        bool run = s.Goal.SportType == SportType.Run;
        double km = s.Goal.TargetDistanceKm;
        int tier = run ? km >= 30 ? 3 : km >= 21 ? 2 : km >= 10 ? 1 : 0 : km >= 160 ? 3 : km >= 100 ? 2 : km >= 70 ? 1 : 0;
        int phaseStep = s.Phase switch { TrainingPhase.Build => 1, TrainingPhase.Peak or TrainingPhase.Taper => 2, _ => 0 };
        double target = s.Type switch
        {
            WorkoutType.Recovery => run ? 30 : 45,
            WorkoutType.Tempo or WorkoutType.Intervals => (run ? new[] { 40, 45, 50, 55 } : new[] { 60, 75, 90, 90 })[tier] + (run ? 5 : 10) * phaseStep,
            _ when s.AerobicSupport => (run ? new[] { 40, 50, 65, 70 } : new[] { 75, 90, 120, 150 })[tier] + (s.Phase == TrainingPhase.Peak ? run ? 15 : 30 : 0),
            _ => (run ? new[] { 30, 35, 40, 45 } : new[] { 45, 60, 75, 90 })[tier] + (run ? 5 : 10) * phaseStep
        };
        return s.Method == TrainingMethodology.HighVolume ? target * 1.15 : target;
    }

    // Sessions of the race sport this week: from the usual count towards what the distance needs, one more about every month.
    // While hard fixed sessions (e.g. basketball) still run in the base phase, at most three.
    private static int Frequency(Goal g, TrainingPhase phase, int week, IReadOnlyList<CrossTrainingSlot> cross)
    {
        int usual = g.UsualSessions!.Value, target = PlanPhases.TargetFrequency(g);
        if (phase == TrainingPhase.Base && cross.Any(s => s.IsHard)) target = Math.Min(target, 3);
        // One extra session per completed four-week block, never before the first block is done.
        return Math.Max(usual, Math.Min(target, usual + week / 4));
    }

    private static int RaceDuration(Goal g, Targets t) =>
        g.TargetTime is { } time ? (int)Math.Ceiling(time.TotalMinutes) :
        g.SportType == SportType.Run ? (int)Math.Ceiling(t.Goal?.TotalMinutes ?? g.TargetDistanceKm * 7) :
        (int)Math.Ceiling(g.TargetDistanceKm / 25 * 60);

    public static Dictionary<int, List<Workout>> Build(IReadOnlyList<Goal> goals, SchedulePreferences prefs,
        DateTime today, bool hu, IReadOnlyList<Workout>? completed = null, List<string>? warnings = null, PlanOverrides? overrides = null)
    {
        string T(string en, string magyar) => hu ? magyar : en;
        if (goals.Count == 0 || goals.Select(g => g.Id).Distinct().Count() != goals.Count)
            throw new PlanInputException(T("Select distinct events.", "Válassz különböző eseményeket."));
        today = today.Date;
        prefs = RaceAdvisor.ResolveBudget(prefs, goals);
        var races = goals.OrderBy(g => g.EventDate.Date).ThenBy(g => g.Id).ToArray();
        if (races.Zip(races.Skip(1)).Any(pair => (pair.Second.EventDate.Date - pair.First.EventDate.Date).Days < 2))
            throw new PlanInputException(T("Events on the same or consecutive days conflict. Select the priority event.", "Azonos vagy szomszédos versenynapok ütköznek. Válaszd ki az elsődleges eseményt."));
        var methods = new Dictionary<int, TrainingMethodology>();
        var targets = new Dictionary<int, Targets>();
        var longRunNotes = new Dictionary<int, string?>();
        var notes = new List<string>();
        foreach (var g in races)
        {
            var decision = RaceAdvisor.Choose(g, prefs, today, hu);
            methods[g.Id] = decision.Method ?? throw new PlanInputException($"{g.Name}: {decision.Reason}");
            targets[g.Id] = new(decision.PlanningTime, prefs.RunReference, prefs.MaxHeartRate, g.TargetDistanceKm);
            longRunNotes[g.Id] = decision.LongRunWarning;
            // The calendar re-checks the long session itself below.
            notes.AddRange(decision.Warnings.Where(w => w != decision.LongRunWarning).Select(w => races.Length > 1 ? $"{g.Name}: {w}" : w));
        }
        var phases = Phases(races.Select(g => (g, methods[g.Id])).ToList(), today);
        var phaseOf = phases.ToDictionary(p => p.Goal.Id);
        notes.AddRange(CrossSchedule.Warnings(prefs, phases, today, hu));
        bool rideGoal = races.Any(g => g.SportType == SportType.Ride);

        var result = goals.ToDictionary(g => g.Id, _ => new List<Workout>());
        var startWeek = Monday(today);
        var end = races[^1].EventDate.Date;
        var recorded = completed ?? [];
        var hard = recorded.Where(w => IsQuality(w.WorkoutType) || w.WorkoutType == WorkoutType.Race)
            .Select(w => w.ScheduledDate.Date).Concat(races.Select(g => g.EventDate.Date)).ToHashSet();
        var longDays = recorded.Where(w => w.WorkoutType == WorkoutType.Long).Select(w => w.ScheduledDate.Date).ToHashSet();
        var ladders = new Dictionary<SportType, LongRunLadder.State>();
        var ramp = new Dictionary<SportType, double>();
        var longBest = new Dictionary<SportType, double>();
        var lastShorter = new Dictionary<SportType, int>();
        // Hard fixed sessions by date, so a Sunday game also protects the next Monday.
        var crossHard = new HashSet<DateTime>();
        for (var mon = startWeek; mon <= end; mon = mon.AddDays(7))
            foreach (var s in CrossSchedule.Week(mon, prefs, phases).Where(s => s.IsHard)) crossHard.Add(mon.AddDays(s.Day));
        for (var mon = startWeek; mon <= end; mon = mon.AddDays(7))
        {
            int week = (mon - startWeek).Days / 7;
            var weekEnd = mon.AddDays(7);
            var past = recorded.Where(w => w.ScheduledDate >= mon && w.ScheduledDate < weekEnd).ToList();
            var occupied = past.Select(w => w.ScheduledDate.Date).ToHashSet();
            var trained = past.Where(w => w.WorkoutType != WorkoutType.Rest).ToList();
            // Fixed sessions thin out automatically as the race approaches; a logged workout on that day replaces them.
            var weekCross = CrossSchedule.Week(mon, prefs, phases).Where(s => !occupied.Contains(mon.AddDays(s.Day))).ToList();
            var weekPrefs = prefs.WithCross(weekCross);
            var cross = weekCross.Where(s => mon.AddDays(s.Day) >= today && mon.AddDays(s.Day) <= end).ToList();
            foreach (var s in cross) occupied.Add(mon.AddDays(s.Day));
            var active = races.Where(g => g.EventDate.Date >= mon).GroupBy(g => g.SportType).Select(gr => gr.First()).ToArray();
            int minutes = prefs.WeeklyLimit!.Value - cross.Sum(s => s.Minutes) - trained.Sum(w => w.TargetDurationMinutes ?? 45);
            var frequencies = active.ToDictionary(g => g.SportType, g => Frequency(g, phaseOf[g.Id].At(mon), week, weekCross));
            int count = Math.Min(prefs.MaxSessionsPerWeek - cross.Count, frequencies.Values.Sum()) - trained.Count;
            var sportCount = trained.GroupBy(w => w.SportType).ToDictionary(gr => gr.Key, gr => gr.Count());
            var sportUsed = trained.GroupBy(w => w.SportType).ToDictionary(gr => gr.Key, gr => gr.Sum(w => w.TargetDurationMinutes ?? 45));
            foreach (var g in races.Where(g => g.EventDate.Date >= mon && g.EventDate.Date < weekEnd))
            {
                var date = g.EventDate.Date;
                if (past.Any(w => w.ScheduledDate.Date == date && w.WorkoutType == WorkoutType.Race && w.TrainingPlan?.GoalId == g.Id)) continue;
                occupied.Add(date);
                int duration = RaceDuration(g, targets[g.Id]);
                result[g.Id].Add(RaceWorkout(g, targets[g.Id], duration, hu, date, week, (date - mon).Days));
                minutes -= duration;
                count--;
                sportCount[g.SportType] = sportCount.GetValueOrDefault(g.SportType) + 1;
                sportUsed[g.SportType] = sportUsed.GetValueOrDefault(g.SportType) + duration;
            }
            var available = RaceAdvisor.RaceDays(weekPrefs).Where(i =>
            {
                var date = mon.AddDays(i);
                return date >= today && date <= end && !occupied.Contains(date) && !races.Any(g => Math.Abs((date - g.EventDate.Date).Days) <= 1);
            }).ToList();
            var slots = new List<Slot>();
            foreach (var day in SelectDays(available, count, weekPrefs))
            {
                var date = mon.AddDays(day);
                var eligible = races.Where(g => g.EventDate.Date > date).GroupBy(g => g.SportType).Select(gr => gr.First())
                    .Where(g => sportCount.GetValueOrDefault(g.SportType) < frequencies.GetValueOrDefault(g.SportType)).ToArray();
                if (eligible.Length == 0) continue;
                var goal = eligible.OrderBy(g => sportCount.GetValueOrDefault(g.SportType))
                    .ThenBy(g => (Array.FindIndex(active, a => a.SportType == g.SportType) + week) % active.Length).First();
                bool postRace = races.Any(g => (date - g.EventDate.Date).Days is > 0 and <= 7);
                var phase = phaseOf[goal.Id].At(date);
                var slot = new Slot(goal, date, methods[goal.Id], phase, week % 4 == 3 && phase != TrainingPhase.Taper, postRace)
                    { Club = day == prefs.ClubTrainingDay };
                if (day == prefs.PreferredLongRunDay && !postRace && !Near(hard, date) && !Near(crossHard, date) && (goal.EventDate.Date - date).Days >= 7)
                    slot.Type = WorkoutType.Long;
                else if (postRace || (slot.Light && !slot.Club) || slot.Club && prefs.ClubTrainingType == WorkoutType.Recovery)
                    slot.Type = WorkoutType.Recovery;
                slots.Add(slot);
                sportCount[goal.SportType] = sportCount.GetValueOrDefault(goal.SportType) + 1;
            }
            foreach (var s in slots.Where(s => s.Type == WorkoutType.Long)) longDays.Add(s.Date);
            // The club's interval session is always the week's quality day; the coach sets the content.
            // In a cutback week the club night is joined at an easy effort.
            var club = slots.FirstOrDefault(s => s.Club && !s.Light && s.Type == WorkoutType.Easy && prefs.ClubTrainingType is WorkoutType.Intervals or WorkoutType.Tempo &&
                (s.Goal.EventDate.Date - s.Date).Days >= 3);
            if (club != null) club.Type = prefs.ClubTrainingType!.Value;
            foreach (var s in slots.Where(s => s.Club && !IsQuality(s.Type) && prefs.ClubTrainingType is WorkoutType.Intervals or WorkoutType.Tempo))
                s.ClubCalmed = true;
            if (club == null && !hard.Any(d => d >= mon && d < weekEnd))
            {
                // Pyramidal, threshold and block plans: a tempo or race-pace session every week of the specific build
                // (every other week in the base). Easy-foundation and high-volume plans stay easy: their variety comes
                // from the race-pace finishes of the long and endurance runs.
                bool Wants(Slot s) => (overrides?.Quality.TryGetValue((s.Goal.Id, week + 1), out var ai) == true ? ai != WorkoutType.Easy : s.Method switch
                {
                    TrainingMethodology.EasyFoundation or TrainingMethodology.HighVolume => false,
                    _ => s.Phase != TrainingPhase.Base || week % 2 == 1
                }) && (s.Phase != TrainingPhase.Taper || (s.Goal.EventDate.Date - s.Date).Days >= 4 && result[s.Goal.Id].Any(w => IsQuality(w.WorkoutType)));
                var candidates = slots.Where(s => s.Type == WorkoutType.Easy && !s.Light && !s.PostRace && !s.Club && Wants(s)).ToList();
                var quality = candidates.Where(s => RaceAdvisor.QualityDay(s.Day, weekPrefs) && !Near(hard, s.Date) && !Near(crossHard, s.Date) && !Near(longDays, s.Date))
                    .OrderByDescending(s => s.Phase != TrainingPhase.Taper).FirstOrDefault();
                // Busy weeks (e.g. basketball twice): the day with the most room around the hard days, even next to a game.
                if (quality == null && prefs.ClubTrainingType is not (WorkoutType.Intervals or WorkoutType.Tempo))
                {
                    int Room(DateTime d) => crossHard.Concat(longDays).Concat(hard).Select(x => Math.Abs((x - d).Days)).Where(x => x <= 7).DefaultIfEmpty(7).Min();
                    quality = candidates.Where(s => !crossHard.Contains(s.Date) && !Near(hard, s.Date) && !Near(longDays, s.Date))
                        .OrderByDescending(s => Room(s.Date)).ThenBy(s => s.Date).FirstOrDefault();
                }
                if (quality != null) quality.Type =
                    overrides?.Quality.TryGetValue((quality.Goal.Id, week + 1), out var chosen) == true && IsQuality(chosen) ? chosen :
                    quality.Method == TrainingMethodology.Polarized ||
                    quality.Method == TrainingMethodology.BlockPeriodization && week / 4 % 2 == 1 ? WorkoutType.Intervals : WorkoutType.Tempo;
            }
            int Priority(Slot s) => s.Type == WorkoutType.Long ? 4 : s.Club ? 3 : IsQuality(s.Type) ? 2 : s.AerobicSupport ? 1 : 0;
            foreach (var group in slots.GroupBy(s => s.Goal.SportType).ToList())
            {
                var goal = group.First().Goal;
                double usual = goal.WeeklyMinutes!.Value, longest = Math.Min(usual, goal.LongestMinutes!.Value);
                double ordinary = goal.UsualSessions == 1 ? longest : Math.Min(longest,
                    Math.Max((usual - longest) / (goal.UsualSessions!.Value - 1), usual / goal.UsualSessions.Value * .55));
                if (group.Count() >= 3)
                {
                    var medium = group.FirstOrDefault(s => !s.Light && !s.PostRace && s.Type == WorkoutType.Easy && !s.Club &&
                        s.Phase != TrainingPhase.Taper && (s.Phase != TrainingPhase.Base || s.Method == TrainingMethodology.HighVolume) &&
                        RaceAdvisor.Gap(s.Day, prefs.PreferredLongRunDay) > 1);
                    if (medium != null) medium.AerobicSupport = true;
                }
                foreach (var s in group)
                {
                    int left = (s.Goal.EventDate.Date - s.Date).Days;
                    if (s.Type == WorkoutType.Long)
                    {
                        // The long session follows its own ladder (km for runs), carried on to a later race of the same sport.
                        double pace = LongRunLadder.Pace(s.Goal, targets[s.Goal.Id].Goal, targets[s.Goal.Id].Best);
                        if (!ladders.TryGetValue(group.Key, out var ladder)) ladders[group.Key] = ladder = new(s.Goal, pace);
                        else ladder.Retarget(s.Goal, pace);
                        double value = ladder.Next(s.Phase, s.Light, left);
                        if (group.Key == SportType.Run)
                        {
                            double best = longBest.GetValueOrDefault(group.Key, LongRunLadder.Start(s.Goal, pace));
                            if (overrides?.LongKm.TryGetValue((s.Goal.Id, week + 1), out var aiKm) == true)
                                value = GuardLongKm(aiKm, value, best, pace, s.Light || left <= LongRunLadder.Boundary(s.Goal));
                            longBest[group.Key] = Math.Max(best, value);
                        }
                        s.Pace = pace;
                        if (group.Key == SportType.Run) { s.Km = value; s.Minutes = value * pace / 60; }
                        else s.Minutes = value;
                        continue;
                    }
                    // From the usual session length up to the distance's target, at most 5 minutes more per week.
                    double factor = s.PostRace ? .53 : s.Phase == TrainingPhase.Taper ? (left <= 6 ? .48 : .70) : s.Light ? .73 : 1;
                    s.Minutes = Math.Max(30, Math.Min(Math.Max(SupportTarget(s), ordinary), Math.Max(30, ordinary) + 5 * week) * factor);
                }
                // Weekly time in the race sport grows at most ~12 % over the biggest earlier full week. The long session
                // keeps its ladder; the shorter sessions share the rest, and an extra session only comes when 30 minutes fit.
                if (!group.Any(s => s.Light || s.PostRace || s.Phase == TrainingPhase.Taper))
                {
                    double room = ramp.GetValueOrDefault(group.Key, usual) * 1.12 - group.Where(s => s.Type == WorkoutType.Long).Sum(s => s.Minutes);
                    var shorter = group.Where(s => s.Type != WorkoutType.Long).ToList();
                    int keep = Math.Max(1, goal.UsualSessions!.Value - (group.Count() - shorter.Count));
                    while (shorter.Count > keep && shorter.Count * 30 > room)
                    {
                        var drop = shorter.OrderBy(Priority).ThenByDescending(s => s.Date).First();
                        shorter.Remove(drop); slots.Remove(drop);
                    }
                    double sum = shorter.Sum(s => s.Minutes);
                    if (sum > room && sum > 0)
                        foreach (var s in shorter) s.Minutes = Math.Max(30, s.Minutes * Math.Max(0, room) / sum);
                    lastShorter[group.Key] = shorter.Count;
                }
                // A cutback week never has more sessions than the full week before it.
                else if (group.Any(s => s.Light) && lastShorter.TryGetValue(group.Key, out int before))
                {
                    var shorter = group.Where(s => s.Type != WorkoutType.Long).ToList();
                    while (shorter.Count > Math.Max(1, before))
                    {
                        var drop = shorter.OrderBy(Priority).ThenByDescending(s => s.Date).First();
                        shorter.Remove(drop); slots.Remove(drop);
                    }
                }
            }
            // Every session lasts at least 30 minutes. When the weekly limit cannot hold them all, the week has one fewer
            // session (easy first, then the endurance run, the quality and the club session; the long run last).
            var wanted = slots.ToDictionary(s => s, s => (s.Minutes, s.Km));
            while (true)
            {
                foreach (var s in slots) (s.Minutes, s.Km) = wanted[s];
                Fit(slots, minutes);
                foreach (var s in slots)
                {
                    s.Minutes = Math.Max(30, s.Minutes);
                    // A weekly limit may shorten the long run: keep its distance in step with the minutes.
                    if (s.Type == WorkoutType.Long && s.Km > 0 && s.Minutes < s.Km * s.Pace / 60 - .5)
                        s.Km = Math.Max(1, Math.Floor(s.Minutes * 60 / s.Pace * 2) / 2);
                }
                if (slots.Count == 0 || slots.Sum(s => Math.Round(s.Minutes)) <= Math.Max(0, minutes)) break;
                slots.Remove(slots.OrderBy(s => slots.Count(o => o.Goal.SportType == s.Goal.SportType) > 1 ? 0 : 1)
                    .ThenBy(Priority).ThenByDescending(s => s.Date).First());
            }
            foreach (var gr in slots.GroupBy(s => s.Goal.SportType).Where(gr => !gr.Any(s => s.Light || s.PostRace || s.Phase == TrainingPhase.Taper)))
                ramp[gr.Key] = Math.Max(ramp.GetValueOrDefault(gr.Key, gr.First().Goal.WeeklyMinutes!.Value), gr.Sum(s => s.Minutes));
            foreach (var s in slots.Where(s => s.Goal.SportType == SportType.Run && targets[s.Goal.Id].Goal != null &&
                s.Method != TrainingMethodology.EasyFoundation && s.Phase is TrainingPhase.Build or TrainingPhase.Peak && !s.Light))
            {
                // Race pace at the end of every other long run (the longest runs, 29 km and up, stay easy).
                if (s.Type == WorkoutType.Long && s.Km >= 12 && s.Km < Math.Min(29, LongRunLadder.Peak(s.Goal, s.Pace) - .1) &&
                    (s.Phase == TrainingPhase.Peak || week % 2 == 0))
                    s.FinishKm = Math.Clamp(Math.Round(s.Km * (s.Phase == TrainingPhase.Peak ? .25 : .15)), 2, 10);
                // Weeks without a tempo session: the mid-week endurance run ends at race pace instead.
                if (s.AerobicSupport && week % 2 == 1 && s.Method != TrainingMethodology.Polarized && !slots.Any(q => q.Type == WorkoutType.Tempo))
                    s.TempoFinish = true;
            }
            // Variety: one easy run a week gets a twist; a favourite seasonal ride comes on top of the runs while
            // there is a free day and spare time, and only replaces an easy run when the runs fill the week (4+).
            var easy = slots.Where(s => s.Type == WorkoutType.Easy && s.Goal.SportType == SportType.Run &&
                !s.AerobicSupport && !s.Club && !s.Light && !s.PostRace).ToList();
            bool extraRide = false;
            if (!rideGoal && slots.FirstOrDefault(s => s.Goal.SportType == SportType.Run)?.Goal is { } runGoal &&
                cross.Count + trained.Count + slots.Count + races.Count(g => g.EventDate.Date >= mon && g.EventDate.Date < weekEnd) < prefs.MaxSessionsPerWeek)
            {
                // Never the day before the long run, nor next to a tempo or interval run.
                var free = available.Where(d => slots.All(s => s.Day != d) && !longDays.Contains(mon.AddDays(d + 1)) &&
                        !Near(hard, mon.AddDays(d)) && !slots.Any(q => IsQuality(q.Type) && Math.Abs((q.Date - mon.AddDays(d)).Days) == 1))
                    .OrderByDescending(d => d).Cast<int?>().FirstOrDefault();
                if (free is int day)
                {
                    var date = mon.AddDays(day);
                    var phase = phaseOf[runGoal.Id].At(date);
                    double spare = Math.Floor((minutes - slots.Sum(s => s.Minutes)) / 5) * 5;
                    bool light = week % 4 == 3;
                    if (phase is TrainingPhase.Base or TrainingPhase.Build or TrainingPhase.Peak &&
                        prefs.SeasonalActivities.Where(a => a.Sport == SportType.Ride && a.InSeason(date)).MaxBy(a => a.Minutes) is { } favourite &&
                        Math.Min(favourite.Minutes, spare) >= 30)
                    {
                        // Describe turns run minutes into ride minutes (×1.2), so this lands on the ride's usual length.
                        double rideMinutes = Math.Max(30, Math.Min(favourite.Minutes, spare) * (light ? .73 : 1));
                        slots.Add(new Slot(runGoal, date, methods[runGoal.Id], phase, light, false)
                        {
                            Ride = favourite, Extra = true, Minutes = rideMinutes / 1.2,
                            // Every other week a tempo ride: the base alternates it with the tempo run, the build adds it.
                            TempoRide = !light && methods[runGoal.Id] != TrainingMethodology.EasyFoundation &&
                                (phase == TrainingPhase.Base ? week % 2 == 0 : week % 2 == 1)
                        });
                        extraRide = true;
                    }
                }
            }
            var swap = extraRide || rideGoal || slots.Count(s => s.Goal.SportType == SportType.Run) < 4 ? null
                : easy.LastOrDefault(s => s.Phase == TrainingPhase.Base || s.Phase == TrainingPhase.Build && week % 2 == 0);
            if (swap != null && prefs.SeasonalActivities.Where(a => a.Sport == SportType.Ride && a.InSeason(swap.Date)).MaxBy(a => a.Minutes) is { } ride)
                swap.Ride = ride;
            if (easy.FirstOrDefault(s => s.Ride == null) is { } twist) twist.Variant = true;
            foreach (var s in slots.OrderBy(s => s.Date))
            {
                int duration = (int)Math.Round(s.Minutes);
                bool treadmill = prefs.SeasonalActivities.Any(a => a.Sport == SportType.Run && a.Indoor && a.InSeason(s.Date));
                var workout = Describe(s, week, duration, targets[s.Goal.Id], treadmill, hu);
                workout.ScheduledDate = s.Date;
                workout.WeekNumber = week + 1;
                workout.DayOfWeek = s.Day;
                workout.Phase = s.Phase;
                result[s.Goal.Id].Add(workout);
                if (IsQuality(s.Type)) hard.Add(s.Date);
            }
        }
        foreach (var g in races)
        {
            bool run = g.SportType == SportType.Run;
            double pace = LongRunLadder.Pace(g, targets[g.Id].Goal, targets[g.Id].Best);
            double minimum = LongRunLadder.Rehearsal(g, pace);
            double already = run ? g.LongestKm ?? 0 : g.LongestMinutes ?? 0;
            if (minimum > 0 && !((g.EventDate.Date - today).Days <= 28 && already >= minimum))
            {
                // A second race of the same sport can share its preparation, but not another sport's long sessions.
                var window = result.Values.SelectMany(x => x).Concat(recorded).Where(w => w.SportType == g.SportType &&
                    w.WorkoutType == WorkoutType.Long && (g.EventDate.Date - w.ScheduledDate.Date).Days <= 56 &&
                    (g.EventDate.Date - w.ScheduledDate.Date).Days > TaperDays(g)).ToList();
                double best = run ? window.Max(w => w.TargetDistanceKm) ?? 0 : window.Max(w => w.TargetDurationMinutes) ?? 0;
                if (best < minimum)
                    notes.Add(longRunNotes[g.Id] is { } advisorNote ? (races.Length > 1 ? $"{g.Name}: {advisorNote}" : advisorNote)
                        : run ? T($"{g.Name}: the longest run before the taper is {best:0.#} km; at least {minimum:0.#} km is advisable for this distance. A later race or more weekly time would help.",
                            $"{g.Name}: a frissítés előtti leghosszabb futás {best:0.#} km; ennél a távnál legalább {minimum:0.#} km-es próba ajánlott. Egy későbbi verseny vagy több heti idő segítene.")
                        : T($"{g.Name}: the longest ride before the taper is {best:0} min; {minimum:0} min is the usual rehearsal for this distance. A later race or more weekly time would help.",
                            $"{g.Name}: a frissítés előtti leghosszabb tekerés {best:0} perc, ennél a távnál {minimum:0} perc a szokásos próba. Egy későbbi verseny vagy több heti idő segítene."));
            }
            // A steep ramp is sometimes the only way to the start line; say so instead of hiding it.
            int weeksLeft = (g.EventDate.Date - today).Days / 7;
            var peakWeek = result[g.Id].Where(w => w.SportType == g.SportType && w.WorkoutType != WorkoutType.Race)
                .GroupBy(w => w.WeekNumber).Select(x => x.Sum(w => w.TargetDurationMinutes ?? 0)).DefaultIfEmpty().Max();
            if (run && weeksLeft < 16 && g.WeeklyMinutes is int usual && peakWeek > usual * 2)
                notes.Add(T($"{g.Name}: weekly running grows from about {usual} to {peakWeek} min in {weeksLeft} weeks. That is a steep ramp: keep the easy runs truly easy, and when tired shorten them rather than the long run. A later race would allow a gentler build.",
                    $"{g.Name}: a heti futásidő {weeksLeft} hét alatt a mostani kb. {usual} percről {peakWeek} percre nő. Ez meredek emelés: a könnyű futások maradjanak tényleg könnyűek, és ha fáradt vagy, azokat rövidítsd, ne a hosszút. Egy későbbi verseny fokozatosabb felépítést engedne."));
        }
        warnings?.AddRange(notes.Distinct());
        foreach (var list in result.Values) list.Sort((a, b) => a.ScheduledDate.CompareTo(b.ScheduledDate));
        return result;
    }

    private static bool IsQuality(WorkoutType t) => t is WorkoutType.Tempo or WorkoutType.Intervals;
    private static bool Near(HashSet<DateTime> dates, DateTime date) =>
        dates.Contains(date) || dates.Contains(date.AddDays(-1)) || dates.Contains(date.AddDays(1));

    // Fit the whole week at once. Preserve a meaningful long slot without consuming the other days.
    private static void Fit(IReadOnlyList<Slot> slots, double capacity)
    {
        double total = slots.Sum(s => s.Minutes);
        capacity = Math.Max(0, capacity);
        if (total <= capacity) return;
        var longDay = slots.FirstOrDefault(s => s.Type == WorkoutType.Long);
        double support = slots.Where(s => s != longDay).Sum(s => Math.Min(s.Minutes, 30));
        double share = slots.Count == 1 ? capacity : Math.Min(capacity * .60, Math.Max(capacity / slots.Count, capacity - support));
        double keep = longDay == null ? 0 : Math.Min(longDay.Minutes, share);
        double others = total - (longDay?.Minutes ?? 0);
        foreach (var s in slots)
            s.Minutes = s == longDay ? keep : others > 0 ? s.Minutes * Math.Min(1, (capacity - keep) / others) : 0;
    }

    private static int RoundFive(double minutes) => Math.Max(5, (int)Math.Round(minutes / 5) * 5);

    private static Workout RaceWorkout(Goal g, Targets t, int duration, bool hu, DateTime date, int week, int day)
    {
        string T(string en, string magyar) => hu ? magyar : en;
        bool run = g.SportType == SportType.Run;
        string? pace = run && g.TargetTime is { } time ? TrainingTargets.Pace(time.TotalSeconds / g.TargetDistanceKm) + " /km" : null;
        var text = g.TargetTime is { } target
            ? T($"Race day! Satisfied with {TrainingTargets.Time(target)}", $"Versenynap! Elégedett idő: {TrainingTargets.Time(target)}") +
              (pace != null ? T($" ({pace} on average)", $" ({pace} átlag)") : "") +
              (g.StretchTime is { } stretch ? T($", on a great day {TrainingTargets.Time(stretch)}.", $", ha minden összejön: {TrainingTargets.Time(stretch)}.") : ".")
            : T("Race day!", "Versenynap!");
        text += run
            ? T(" Hold back in the first kilometres, drink and fuel as rehearsed on the long runs.", " Az első kilométereken fogd vissza magad, a frissítést a hosszú futásokon begyakorolt módon végezd.")
            : T(" Start controlled, eat and drink early and regularly as rehearsed.", " Kontrolláltan indulj, és a begyakorolt módon, korán és rendszeresen egyél-igyál.");
        return new Workout
        {
            ScheduledDate = date, SportType = g.SportType, WorkoutType = WorkoutType.Race, Title = g.Name,
            TargetDistanceKm = g.TargetDistanceKm, TargetDurationMinutes = duration, TargetPace = pace,
            Phase = TrainingPhase.Taper, WeekNumber = week + 1, DayOfWeek = day, Description = text
        };
    }

    // Simple, measurable targets: distance at an easy pace range plus heart rate; the club's coach plans the club session.
    private static Workout Describe(Slot s, int week, int duration, Targets t, bool treadmill, bool hu)
    {
        string T(string en, string magyar) => hu ? magyar : en;
        bool run = s.Goal.SportType == SportType.Run;
        var sport = s.Goal.SportType;
        string Hr(Zone z, SportType on) => TrainingTargets.HeartRateText(z, on, t.MaxHr, hu, t.RaceKm);
        var w = new Workout { SportType = sport, WorkoutType = s.Type, TargetDurationMinutes = duration };
        var prefix = s.PostRace ? T("After the race: rest instead if you have not recovered. ", "Verseny után: ha még nem regenerálódtál, inkább pihenj. ") :
            s.Light ? T("Cutback week: keep it light. ", "Könnyített hét: maradjon könnyű. ") :
            s.Phase == TrainingPhase.Taper ? T("Taper: shorter, familiar rhythm. ", "Frissítés: rövidebb, ismerős ritmus. ") : "";

        if (s.Ride is { } ride)
        {
            int minutes = RoundFive(duration * 1.2);
            w.SportType = SportType.Ride;
            w.WorkoutType = WorkoutType.Easy;
            w.TargetDurationMinutes = minutes;
            w.TargetPace = Hr(Zone.Easy, SportType.Ride);
            if (s.TempoRide)
            {
                // Two steady blocks: tempo for the legs and lungs without the impact of a tempo run.
                int block = Math.Clamp((int)(minutes * .3 / 2), 8, 20);
                int warm = Math.Max(5, (minutes - 2 * block - 5) / 2), cool = minutes - warm - 2 * block - 5;
                w.WorkoutType = WorkoutType.Tempo;
                w.TargetPace = Hr(Zone.Steady, SportType.Ride);
                w.Title = $"{ride.Name(hu)}: " + T($"tempo ride, 2 × {block} min", $"tempós tekerés, 2 × {block} perc");
                w.Description = prefix + T($"{warm} min easy, then 2 × {block} min at a firm, steady tempo ({Hr(Zone.Steady, SportType.Ride)}) with 5 min easy spinning between, finish with {cool} min easy.",
                    $"{warm} perc könnyű tekerés, majd 2 × {block} perc határozott, egyenletes tempó ({Hr(Zone.Steady, SportType.Ride)}), közte 5 perc laza tekerés, végül {cool} perc könnyen.");
                return w;
            }
            w.Title = $"{ride.Name(hu)}: " + T($"{minutes} min easy ride", $"{minutes} perc könnyű tekerés");
            w.Description = s.Extra
                ? prefix + T($"Your usual seasonal ride on top of the runs: steady, conversational, {Hr(Zone.Easy, SportType.Ride)}. Extra endurance without the impact of running.",
                    $"A szokásos szezonális tekerésed a futások mellé: egyenletesen, beszélgetős tempóban, {Hr(Zone.Easy, SportType.Ride)}. Plusz állóképesség a futás terhelése nélkül.")
                : T($"A change from running: steady, conversational riding, {Hr(Zone.Easy, SportType.Ride)}. Gentle on the joints and still builds endurance.",
                    $"Változatosság a futás helyett: egyenletes, beszélgetős tekerés, {Hr(Zone.Easy, SportType.Ride)}. Kíméli az ízületeket, mégis építi az állóképességet.");
            return w;
        }

        if (s.Club && IsQuality(s.Type))
        {
            var (low, _) = TrainingTargets.HeartRate(Zone.Threshold, sport, t.RaceKm);
            var (_, high) = TrainingTargets.HeartRate(Zone.Interval, sport, t.RaceKm);
            w.TargetPace = run ? null : TrainingTargets.HeartRateText(low, high, t.MaxHr, hu);
            w.Title = run ? T("Run club – intervals (coach's session)", "Futóklub – intervallum (az edző programja szerint)")
                : T("Club ride – coach's session", "Klubedzés – az edző programja szerint");
            w.Description = prefix + T($"About {duration} min in total with warm-up and cool-down. Hard parts usually at {TrainingTargets.HeartRateText(low, high, t.MaxHr, false)}, easy in between.",
                $"Bemelegítéssel és levezetéssel együtt kb. {duration} perc. Az erős részeknél jellemzően {TrainingTargets.HeartRateText(low, high, t.MaxHr, true)}, közte könnyen.") +
                (s.Phase == TrainingPhase.Taper ? T(" Do a shorter version and skip the hardest reps.", " Csináld rövidebben, a legkeményebb ismétléseket hagyd ki.")
                : s.Light ? T(" Do fewer reps than usual.", " Az ismétlések egy részét hagyd ki.") : "");
            return w;
        }

        if (IsQuality(s.Type))
        {
            bool sharp = s.Type == WorkoutType.Intervals, threshold = s.Method == TrainingMethodology.Threshold;
            bool longRace = t.RaceKm >= (run ? 21 : 100);
            // Tempo days alternate: a classic tempo run (comfortably hard) most weeks, race pace in the others (every other week near the race).
            bool tempoRun = !sharp && !threshold && (s.Phase == TrainingPhase.Peak ? week % 2 == 1 : week % 4 != 2);
            var zone = sharp ? Zone.Interval : threshold || tempoRun ? Zone.Threshold : Zone.RaceRhythm;
            int reps = s.Phase is TrainingPhase.Base or TrainingPhase.Taper ? 2 : 3 + (sharp && week % 2 == 0 ? 1 : 0);
            int rest = sharp ? 3 : 2;
            double share = s.Phase == TrainingPhase.Taper ? .12 : sharp ? .18 : threshold ? .34 : tempoRun ? .32 : longRace ? .45 : .30;
            int work = Math.Clamp((int)(duration * share / reps), 1, sharp ? 3 : threshold ? 10 : tempoRun ? 12 : longRace ? 20 : 8);
            int remaining = duration - reps * work - (reps - 1) * rest;
            int warm = Math.Max(3, Math.Min(20, remaining / 2)), easy = remaining - warm;
            string? pace = run && t.Goal is { } goal ? TrainingTargets.PaceText(TrainingTargets.PaceRange(zone, goal, t.RaceKm, t.Best)) : null;
            w.TargetPace = pace ?? (run ? null : Hr(zone, sport));
            var name = sharp ? T("Intervals", "Intervallum") : threshold ? T("Threshold", "Küszöbtempó") : !run ? T("Tempo ride", "Tempós tekerés")
                : tempoRun ? T("Tempo run", "Tempófutás") : T("Race pace", "Versenytempó");
            w.Title = $"{name}: {reps} × {work} " + T("min", "perc");
            var effort = pace != null ? T($"at {pace} ({Hr(zone, sport)})", $"{pace} tempóban ({Hr(zone, sport)})") : $"({Hr(zone, sport)})";
            w.Description = prefix + T($"{warm} min easy warm-up, then {reps} × {work} min {effort}, {rest} min easy jog between. Finish with {easy} min easy.",
                $"{warm} perc könnyű bemelegítés, majd {reps} × {work} perc {effort}, közte {rest} perc kocogás. Végül {easy} perc könnyen.");
            if (!run) w.Description = w.Description.Replace(T("jog", "kocogás"), T("spin", "könnyű tekerés"));
            return w;
        }

        var kind = s.Type switch
        {
            WorkoutType.Long => (Zone.Long, T("long", "hosszú")),
            WorkoutType.Recovery => (Zone.Recovery, T("recovery", "átmozgató")),
            _ when s.AerobicSupport => (Zone.Easy, T("endurance", "állóképességi")),
            _ => (Zone.Easy, T("easy", "könnyű"))
        };
        string tip = (s.Type, s.Phase, run) switch
        {
            (WorkoutType.Long, TrainingPhase.Base, true) => T("Conversational; short walk breaks are fine.", "Beszélgetős tempó; rövid sétaszakaszok belefértek."),
            (WorkoutType.Long, TrainingPhase.Build, true) => T("Practise fuelling: a gel or a few sips of sports drink every 40 minutes.", "Gyakorold a frissítést: 40 percenként egy gél vagy pár korty sportital."),
            (WorkoutType.Long, TrainingPhase.Peak, true) => T("Wear your race kit and fuel exactly as on race day.", "Versenyfelszerelésben, a versenyen tervezett frissítéssel."),
            (WorkoutType.Long, _, true) => T("Familiar flat route; don't test yourself.", "Ismerős, sík útvonal; ne teszteld magad."),
            (WorkoutType.Long, _, false) => T("Eat and drink every 20–30 minutes; on climbs shift early and keep it easy.", "20–30 percenként egyél-igyál; emelkedőn válts időben, maradjon könnyű."),
            (WorkoutType.Recovery, _, _) => T("Very light; stop early if tired.", "Nagyon könnyen; ha fáradt vagy, fejezd be korábban."),
            _ when s.AerobicSupport && s.TempoFinish => T("Relaxed at first; speed up only for the finish.", "Eleinte lazán, csak a végén gyorsíts."),
            _ when s.AerobicSupport => T("Steady and relaxed, no tempo.", "Egyenletesen, lazán, tempózás nélkül."),
            (_, _, true) => T("You should be able to chat the whole way.", "Végig tudj beszélgetni közben."),
            _ => T("Smooth pedalling, no chasing average speed.", "Egyenletes pedálozás, ne az átlagsebességet hajtsd.")
        };
        if (run && treadmill && s.Type != WorkoutType.Long) tip += T(" A treadmill run at 1 % incline works too.", " Futópadon, 1%-os emelkedővel is mehet.");
        string extra = "";
        if (run && s.Variant && t.Goal is { } g1)
        {
            if (s.Phase == TrainingPhase.Base && week % 2 == 0)
                extra = T(" Finish with 4–6 × 20 s relaxed strides, full recovery between.", " A végén 4–6 × 20 mp laza gyorsítás, közte teljes pihenő.");
            else if (s.Phase == TrainingPhase.Build && week % 3 == 0)
                extra = T($" Over the last 10 minutes speed up gradually to {TrainingTargets.PaceText(TrainingTargets.PaceRange(Zone.Steady, g1, t.RaceKm, t.Best))}.",
                    $" Az utolsó 10 percben fokozatosan gyorsíts {TrainingTargets.PaceText(TrainingTargets.PaceRange(Zone.Steady, g1, t.RaceKm, t.Best))} tempóig.");
        }
        if (!run)
        {
            w.TargetPace = Hr(kind.Item1, sport);
            w.Title = T($"{duration} min {kind.Item2} ride", $"{duration} perc {kind.Item2} tekerés");
            w.Description = prefix + Hr(kind.Item1, sport) + ". " + tip;
        }
        else if (t.Goal is { } goal)
        {
            var range = TrainingTargets.PaceRange(kind.Item1, goal, t.RaceKm, t.Best);
            double mid = (range.Fast + range.Slow) / 2;
            // Long runs keep the ladder's exact distance; other runs round down to half kilometres but never below 30 minutes.
            double km = s.Type == WorkoutType.Long && s.Km > 0 ? s.Km : Math.Max(2, Math.Floor(duration * 60 / mid * 2) / 2);
            if (s.Type != WorkoutType.Long && km * mid / 60 < 29.5) km = Math.Ceiling(30 * 60 / mid * 2) / 2;
            int minutes = (int)Math.Round(km * mid / 60);
            w.TargetDistanceKm = km;
            w.TargetDurationMinutes = minutes;
            w.TargetPace = TrainingTargets.PaceText(range);
            var culture = CultureInfo.GetCultureInfo(hu ? "hu-HU" : "en-GB");
            string distance = km.ToString("0.#", culture);
            string racePace = TrainingTargets.PaceText(TrainingTargets.PaceRange(Zone.RaceRhythm, goal, t.RaceKm, t.Best));
            w.Title = T($"{distance} km {kind.Item2} run", $"{distance} km {kind.Item2} futás");
            if (s.Type == WorkoutType.Long && s.FinishKm > 0)
            {
                w.Title += T($" · last {s.FinishKm:0} km at race pace", $" · {s.FinishKm:0} km versenytempó");
                extra = T($" Run the last {s.FinishKm:0} km at race pace ({racePace}).", $" Az utolsó {s.FinishKm:0} km-t versenytempóban fusd ({racePace}).");
            }
            else if (s.TempoFinish)
            {
                int finish = Math.Clamp((int)Math.Round(minutes * .25 / 5) * 5, 10, 20);
                var finishZone = t.RaceKm >= 21 ? Zone.RaceRhythm : Zone.Steady;
                w.WorkoutType = WorkoutType.Tempo;
                w.Title += T(", tempo finish", ", tempós befejezéssel");
                extra = T($" Run the last {finish} min at {TrainingTargets.PaceText(TrainingTargets.PaceRange(finishZone, goal, t.RaceKm, t.Best))} ({Hr(finishZone, sport)}).",
                    $" Az utolsó {finish} percet {TrainingTargets.PaceText(TrainingTargets.PaceRange(finishZone, goal, t.RaceKm, t.Best))} tempóban fusd ({Hr(finishZone, sport)}).");
            }
            w.Description = prefix + T($"{distance} km at {w.TargetPace} (about {minutes} min), {Hr(kind.Item1, sport)}.",
                $"{distance} km {w.TargetPace} tempóban (kb. {minutes} perc), {Hr(kind.Item1, sport)}.") + extra + " " + tip;
        }
        else if (s.Type == WorkoutType.Long && s.Km > 0)
        {
            string distance = s.Km.ToString("0.#", CultureInfo.GetCultureInfo(hu ? "hu-HU" : "en-GB"));
            w.TargetDistanceKm = s.Km;
            w.Title = T($"{distance} km long run", $"{distance} km hosszú futás");
            w.Description = prefix + T($"{distance} km, about {duration} min, ", $"{distance} km, kb. {duration} perc, ") + Hr(kind.Item1, sport) + "." + extra + " " + tip;
        }
        else
        {
            w.Title = T($"{duration} min {kind.Item2} run", $"{duration} perc {kind.Item2} futás");
            w.Description = prefix + Hr(kind.Item1, sport) + "." + extra + " " + tip;
        }
        if (s.Club)
        {
            w.Title = (run ? T("Run club: ", "Futóklub: ") : T("Club: ", "Klub: ")) + w.Title;
            if (s.ClubCalmed)
                w.Description += T(" This week keep the club session at this easy effort.", " A klubedzésen ezen a héten maradj ennél a könnyű erőkifejtésnél.");
        }
        return w;
    }
}
