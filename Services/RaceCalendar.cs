using System.Globalization;
using TrainerApp.Models;

namespace TrainerApp.Services;

public class PlanInputException(string message) : Exception(message);

public sealed record CalendarDraft(Dictionary<int, List<Workout>> Workouts)
{
    /// <summary>What the athlete should know or change (fixed sessions thinning out, ambitious targets…). Never blocks the calendar.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

public static class RaceCalendar
{
    public static CalendarDraft Preview(IReadOnlyList<Goal> goals, SchedulePreferences prefs, DateTime today,
        bool hu, IReadOnlyList<Workout>? completed = null)
    {
        var warnings = new List<string>();
        return new(Build(goals, prefs, today, hu, completed, warnings)) { Warnings = warnings };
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
        public bool AerobicSupport, Club, ClubCalmed, Variant, Extra;
        public SeasonalActivity? Ride;
        public WorkoutType Type = WorkoutType.Easy;
        public double Minutes;
        public int Day => (Date - Monday(Date)).Days;
    }

    private sealed record Load(int Week, SportType Sport, int Total, int Long, int Short, int Sessions);
    private sealed record Targets(TimeSpan? Goal, RunBenchmark? Best, int? MaxHr, double RaceKm);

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
        DateTime today, bool hu, IReadOnlyList<Workout>? completed = null, List<string>? warnings = null)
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
        var loads = new List<Load>();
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
                var quality = slots.Where(s => s.Type == WorkoutType.Easy && !s.Light && !s.PostRace && !s.Club &&
                    s.Method is not (TrainingMethodology.EasyFoundation or TrainingMethodology.HighVolume) &&
                    RaceAdvisor.QualityDay(s.Day, weekPrefs) && !Near(hard, s.Date) && !Near(crossHard, s.Date) && !Near(longDays, s.Date) &&
                    (s.Phase != TrainingPhase.Base || week % 2 == 1) &&
                    (s.Phase != TrainingPhase.Taper || (s.Goal.EventDate.Date - s.Date).Days >= 4 &&
                        result[s.Goal.Id].Any(w => IsQuality(w.WorkoutType))))
                    .OrderByDescending(s => s.Phase != TrainingPhase.Taper).FirstOrDefault();
                if (quality != null) quality.Type = quality.Method == TrainingMethodology.Polarized ||
                    quality.Method == TrainingMethodology.BlockPeriodization && week / 4 % 2 == 1 ? WorkoutType.Intervals : WorkoutType.Tempo;
            }
            int step = 2 * (week / 4) + Math.Min(week % 4, 2);
            foreach (var group in slots.GroupBy(s => s.Goal.SportType))
            {
                var goal = group.First().Goal;
                var phase = group.Max(s => s.Phase);
                double usual = goal.WeeklyMinutes!.Value, longest = Math.Min(usual, goal.LongestMinutes!.Value);
                double ordinary = goal.UsualSessions == 1 ? longest : Math.Min(longest,
                    Math.Max((usual - longest) / (goal.UsualSessions!.Value - 1), usual / goal.UsualSessions.Value * .55));
                var recent = loads.Where(l => l.Sport == group.Key && l.Week >= week - 4).ToArray();
                // Grow from a recent loaded week (about 8 % at a time), not from weeks elapsed while another sport had the slots.
                double Cap(double baseline, Func<Load, int> metric)
                {
                    if (week == 0) return baseline;
                    int peak = recent.Select(metric).DefaultIfEmpty().Max();
                    double anchor = peak > 0 ? peak : baseline * .75;
                    return Math.Max(week <= 4 ? baseline : 0, anchor) * 1.08;
                }
                var (_, ceiling) = RaceAdvisor.LongRange(goal);
                double longCap = phase == TrainingPhase.Base ? Math.Max(PlanPhases.BaseLongCap(goal), Math.Min(goal.LongestMinutes.Value, ceiling)) : ceiling;
                double normalLong = Math.Min(longCap, Math.Min(longest * (1 + .08 * step), Cap(longest, l => l.Long)));
                if (group.Count() >= 3)
                {
                    var medium = group.FirstOrDefault(s => !s.Light && !s.PostRace && s.Type == WorkoutType.Easy && !s.Club &&
                        s.Phase != TrainingPhase.Taper && (s.Phase != TrainingPhase.Base || s.Method == TrainingMethodology.HighVolume) &&
                        RaceAdvisor.Gap(s.Day, prefs.PreferredLongRunDay) > 1);
                    if (medium != null) medium.AerobicSupport = true;
                }
                foreach (var s in group)
                {
                    double ordinaryGrowth = s.Method == TrainingMethodology.HighVolume ? .072 : .045;
                    double emphasis = s.AerobicSupport ? 1.10 : s.Type == WorkoutType.Easy && group.Count() > 2 ? .94 : 1;
                    s.Minutes = s.Type == WorkoutType.Long ? normalLong : Math.Min(normalLong,
                        Math.Min(ordinary * (1 + ordinaryGrowth * step) * emphasis, Cap(ordinary, l => l.Short)));
                }
                // Base: durable volume without a race-length build; specific block: what the distance needs.
                double phaseCap = phase == TrainingPhase.Base
                    ? Math.Max(usual * 1.25, PlanPhases.DistanceMinutes(goal) * .65)
                    : Math.Max(usual * 1.65, PlanPhases.DistanceMinutes(goal));
                // The week a session is added keeps the recent volume: one change at a time.
                double totalCap = Cap(usual, l => l.Total);
                int sessions = group.Count() + trained.Count(w => w.SportType == group.Key);
                if (recent.Length > 0 && sessions > recent.Max(l => l.Sessions)) totalCap = Math.Min(totalCap, recent.Max(l => l.Total));
                Fit(group.ToArray(), Math.Min(phaseCap, totalCap) - sportUsed.GetValueOrDefault(group.Key));
            }
            Fit(slots, minutes);
            // Variety: one easy run a week gets a twist; a favourite seasonal ride comes on top of the runs while
            // there is a free day and spare time, and only replaces an easy run when the runs fill the week (4+).
            var easy = slots.Where(s => s.Type == WorkoutType.Easy && s.Goal.SportType == SportType.Run &&
                !s.AerobicSupport && !s.Club && !s.Light && !s.PostRace).ToList();
            bool extraRide = false;
            if (!rideGoal && slots.FirstOrDefault(s => s.Goal.SportType == SportType.Run)?.Goal is { } runGoal &&
                cross.Count + trained.Count + slots.Count + races.Count(g => g.EventDate.Date >= mon && g.EventDate.Date < weekEnd) < prefs.MaxSessionsPerWeek)
            {
                var free = available.Where(d => slots.All(s => s.Day != d))
                    .OrderBy(d => longDays.Contains(mon.AddDays(d + 1)) ? 1 : 0).ThenByDescending(d => d).Cast<int?>().FirstOrDefault();
                if (free is int day)
                {
                    var date = mon.AddDays(day);
                    var phase = phaseOf[runGoal.Id].At(date);
                    double spare = Math.Floor((minutes - slots.Sum(s => s.Minutes)) / 5) * 5;
                    if (phase is TrainingPhase.Base or TrainingPhase.Build &&
                        prefs.SeasonalActivities.Where(a => a.Sport == SportType.Ride && a.InSeason(date)).MaxBy(a => a.Minutes) is { } favourite &&
                        Math.Min(favourite.Minutes, spare) >= 30)
                    {
                        // Describe turns run minutes into ride minutes (×1.2), so this lands on the ride's usual length.
                        slots.Add(new Slot(runGoal, date, methods[runGoal.Id], phase, week % 4 == 3, false)
                            { Ride = favourite, Extra = true, Minutes = Math.Min(favourite.Minutes, spare) / 1.2 });
                        extraRide = true;
                    }
                }
            }
            var swap = extraRide || rideGoal || slots.Count(s => s.Goal.SportType == SportType.Run) < 4 ? null
                : easy.LastOrDefault(s => s.Phase == TrainingPhase.Base || s.Phase == TrainingPhase.Build && week % 2 == 0);
            if (swap != null && prefs.SeasonalActivities.Where(a => a.Sport == SportType.Ride && a.InSeason(swap.Date)).MaxBy(a => a.Minutes) is { } ride)
                swap.Ride = ride;
            if (easy.FirstOrDefault(s => s.Ride == null) is { } twist) twist.Variant = true;
            var added = new List<(SportType Sport, WorkoutType Type, int Minutes)>();
            foreach (var s in slots.OrderBy(s => s.Date))
            {
                int left = (s.Goal.EventDate.Date - s.Date).Days;
                double factor = s.PostRace ? .53 : s.Phase == TrainingPhase.Taper ? (left <= 6 ? .48 : .70) : s.Light ? .73 : 1;
                int duration = (int)Math.Floor(s.Minutes * factor);
                if (duration < 5) continue;
                if (IsQuality(s.Type) && duration < 15 && !s.Club) s.Type = WorkoutType.Easy;
                bool treadmill = prefs.SeasonalActivities.Any(a => a.Sport == SportType.Run && a.Indoor && a.InSeason(s.Date));
                var workout = Describe(s, week, duration, targets[s.Goal.Id], treadmill, hu);
                workout.ScheduledDate = s.Date;
                workout.WeekNumber = week + 1;
                workout.DayOfWeek = s.Day;
                workout.Phase = s.Phase;
                // An extra ride does not count as running load, so it never inflates the run progression.
                if (!s.Extra) added.Add((s.Goal.SportType, s.Type, duration));
                result[s.Goal.Id].Add(workout);
                if (IsQuality(s.Type)) hard.Add(s.Date);
            }
            foreach (var gr in added.Concat(trained.Select(w => (w.SportType, w.WorkoutType, w.TargetDurationMinutes ?? 45)))
                         .Where(x => x.Item2 != WorkoutType.Race).GroupBy(x => x.Item1))
                loads.Add(new(week, gr.Key, gr.Sum(x => x.Item3),
                    gr.Where(x => x.Item2 == WorkoutType.Long).Select(x => x.Item3).DefaultIfEmpty().Max(),
                    gr.Where(x => x.Item2 != WorkoutType.Long).Select(x => x.Item3).DefaultIfEmpty().Max(), gr.Count()));
        }
        foreach (var g in races)
        {
            int minimum = RaceAdvisor.LongRange(g).MinimumRehearsal;
            if (minimum == 0 || (g.EventDate.Date - today).Days <= 28 && g.LongestMinutes >= minimum) continue;
            // A second race of the same sport can share its preparation, but not another sport's long sessions.
            var best = result.Values.SelectMany(x => x).Concat(recorded).Where(w => w.SportType == g.SportType &&
                w.WorkoutType == WorkoutType.Long && (g.EventDate.Date - w.ScheduledDate.Date).Days <= 56 &&
                (g.EventDate.Date - w.ScheduledDate.Date).Days > TaperDays(g)).Max(w => w.TargetDurationMinutes) ?? 0;
            if (best >= minimum) continue;
            notes.Add(longRunNotes[g.Id] is { } advisorNote ? (races.Length > 1 ? $"{g.Name}: {advisorNote}" : advisorNote)
                : T($"{g.Name}: the longest session before the taper is {best} min; {minimum} min is the usual rehearsal for this distance. A later race or more weekly time would help.",
                    $"{g.Name}: a frissítés előtti leghosszabb edzés {best} perc, ennél a távnál {minimum} perc a szokásos próba. Egy későbbi verseny vagy több heti idő segítene."));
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
        double support = slots.Where(s => s != longDay).Sum(s => Math.Min(s.Minutes, IsQuality(s.Type) ? 20 : 15));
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
            var zone = sharp ? Zone.Interval : threshold ? Zone.Threshold : Zone.RaceRhythm;
            bool longRace = t.RaceKm >= (run ? 21 : 100);
            int reps = duration < 28 || s.Phase is TrainingPhase.Base or TrainingPhase.Taper ? 2 : 3 + (sharp && week % 2 == 0 ? 1 : 0);
            int warm = Math.Clamp(duration / 5, 6, 15), rest = duration < 25 ? 1 : sharp ? 3 : 2;
            double share = s.Phase == TrainingPhase.Taper ? .12 : sharp ? .18 : threshold ? .34 : longRace ? .35 : .26;
            int work = Math.Clamp((int)(duration * share / reps), 1, sharp ? 3 : threshold ? 10 : longRace ? 15 : 8);
            int easy = Math.Max(5, duration - warm - reps * work - (reps - 1) * rest);
            string? pace = run && t.Goal is { } goal ? TrainingTargets.PaceText(TrainingTargets.PaceRange(zone, goal, t.RaceKm, t.Best)) : null;
            w.TargetPace = pace ?? (run ? null : Hr(zone, sport));
            var name = sharp ? T("Intervals", "Intervallum") : threshold ? T("Threshold", "Küszöbtempó") : run ? T("Race pace", "Versenytempó") : T("Race effort", "Versenyiram");
            w.Title = $"{name}: {reps} × {work} " + T("min", "perc");
            var effort = pace != null ? T($"at {pace} ({Hr(zone, sport)})", $"{pace} tempóban ({Hr(zone, sport)})") : $"({Hr(zone, sport)})";
            w.Description = prefix + T($"{warm} min easy warm-up, then {reps} × {work} min {effort}, {rest} min easy jog between. Finish with {easy} min easy.",
                $"{warm} perc könnyű bemelegítés, majd {reps} × {work} perc {effort}, közte {rest} perc kocogás. Végül {easy} perc levezetés.");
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
            // Round down to half kilometres so the session never exceeds its planned minutes or the weekly limit.
            double km = Math.Max(2, Math.Floor(duration * 60 / mid * 2) / 2);
            int minutes = (int)Math.Round(km * mid / 60);
            w.TargetDistanceKm = km;
            w.TargetDurationMinutes = minutes;
            w.TargetPace = TrainingTargets.PaceText(range);
            var culture = CultureInfo.GetCultureInfo(hu ? "hu-HU" : "en-GB");
            string distance = km.ToString("0.#", culture);
            w.Title = T($"{distance} km {kind.Item2} run", $"{distance} km {kind.Item2} futás");
            if (s.Type == WorkoutType.Long && s.Phase == TrainingPhase.Peak && week % 2 == 0 && km >= 12)
            {
                double fast = Math.Max(2, Math.Round(km * .2));
                extra = T($" Run the last {fast:0} km at race pace ({TrainingTargets.PaceText(TrainingTargets.PaceRange(Zone.RaceRhythm, goal, t.RaceKm, t.Best))}).",
                    $" Az utolsó {fast:0} km-t versenytempóban fusd ({TrainingTargets.PaceText(TrainingTargets.PaceRange(Zone.RaceRhythm, goal, t.RaceKm, t.Best))}).");
            }
            w.Description = prefix + T($"{distance} km at {w.TargetPace} (about {minutes} min), {Hr(kind.Item1, sport)}.",
                $"{distance} km {w.TargetPace} tempóban (kb. {minutes} perc), {Hr(kind.Item1, sport)}.") + extra + " " + tip;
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
