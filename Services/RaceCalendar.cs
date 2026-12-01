using TrainerApp.Models;

namespace TrainerApp.Services;

public class PlanInputException(string message) : Exception(message);

public sealed record CalendarDraft(Dictionary<int, List<Workout>> Workouts, DateTime? BlockEnd = null, string? Limitation = null);

public static class RaceCalendar
{
    private sealed class RehearsalShortfall(string message, CalendarDraft? opening) : PlanInputException(message)
    {
        public CalendarDraft? Opening { get; } = opening;
    }

    public static CalendarDraft Preview(IReadOnlyList<Goal> goals, SchedulePreferences prefs, DateTime today,
        bool hu, IReadOnlyList<Workout>? completed = null)
    {
        try { return new(Build(goals, prefs, today, hu, completed)); }
        catch (RehearsalShortfall ex) when (ex.Opening != null) { return ex.Opening; }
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

    private sealed class Slot(Goal goal, DateTime date, TrainingMethodology method, TrainingPhase phase, bool light, bool postRace)
    {
        public readonly Goal Goal = goal;
        public readonly DateTime Date = date;
        public readonly TrainingMethodology Method = method;
        public readonly TrainingPhase Phase = phase;
        public readonly bool Light = light, PostRace = postRace;
        public bool AerobicSupport;
        public WorkoutType Type = WorkoutType.Easy;
        public double Minutes;
        public int Day => (Date - Monday(Date)).Days;
    }

    private sealed record Load(int Week, SportType Sport, int Total, int Long, int Short, bool Expanded);

    // At most seven fixed weekdays: try the smallest loss of sessions, then of minutes.
    // Validate the entire shared calendar (including logged workouts), not just the first week.
    public static IReadOnlyList<CrossTrainingSlot>? FitFixedSessions(IReadOnlyList<Goal> goals,
        SchedulePreferences prefs, DateTime today, bool hu, IReadOnlyList<Workout> completed)
    {
        if (prefs.CrossTraining.Count is 0 or > 7) return null;
        var candidates = Enumerable.Range(0, 1 << prefs.CrossTraining.Count)
            .Select(mask => prefs.CrossTraining.Where((_, i) => (mask & (1 << i)) != 0).ToArray())
            .OrderBy(slots => slots.Length).ThenBy(slots => slots.Sum(s => s.Minutes));
        var trial = SchedulePreferences.FromJson(prefs.ToJson());
        foreach (var removed in candidates)
        {
            var kept = prefs.CrossTraining.Except(removed).ToList();
            bool FitsAt(int percent)
            {
                trial.CrossTraining = kept.Select(s=>s with {Minutes=Math.Max(Math.Min(15,s.Minutes),s.Minutes*percent/100)}).ToList();
                try { Build(goals, trial, today, hu, completed); return true; }
                catch (PlanInputException) { return false; }
            }
            if (FitsAt(100)) return trial.CrossTraining;
            if (kept.Count==0 || prefs.MaxMinutesPerWeek==null || !FitsAt(0)) continue;
            var best = trial.CrossTraining;
            int low=0, high=100;
            while (high-low>1)
            {
                int mid=(low+high)/2;
                if (FitsAt(mid)) { best=trial.CrossTraining; low=mid; } else high=mid;
            }
            return best;
        }
        return null;
    }

    public static Dictionary<int, List<Workout>> Build(IReadOnlyList<Goal> goals, SchedulePreferences prefs,
        DateTime today, bool hu, IReadOnlyList<Workout>? completed = null)
    {
        string T(string en, string magyar) => hu ? magyar : en;
        if (goals.Count == 0 || goals.Select(g => g.Id).Distinct().Count() != goals.Count)
            throw new PlanInputException(T("Select distinct events.", "Válassz különböző eseményeket."));
        today = today.Date;
        prefs = RaceAdvisor.ResolveBudget(prefs, goals);
        var methods = new Dictionary<int, TrainingMethodology>();
        foreach (var g in goals)
        {
            var decision = RaceAdvisor.Choose(g, prefs, today, hu);
            methods[g.Id] = decision.Method ?? throw new PlanInputException($"{g.Name}: {decision.Reason}");
        }
        var races = goals.OrderBy(g => g.EventDate.Date).ThenBy(g => g.Id).ToArray();
        if (races.Zip(races.Skip(1)).Any(pair => (pair.Second.EventDate.Date - pair.First.EventDate.Date).Days < 2))
            throw new PlanInputException(T("Events on the same or consecutive days conflict. Select the priority event.", "Azonos vagy szomszédos versenynapok ütköznek. Válaszd ki az elsődleges eseményt."));
        var result = goals.ToDictionary(g => g.Id, _ => new List<Workout>());
        var startWeek = Monday(today);
        var end = races[^1].EventDate.Date;
        var recorded = completed ?? [];
        var hard = recorded.Where(w => IsQuality(w.WorkoutType) || w.WorkoutType == WorkoutType.Race)
            .Select(w => w.ScheduledDate.Date).Concat(races.Select(g => g.EventDate.Date)).ToHashSet();
        var longDays = recorded.Where(w => w.WorkoutType == WorkoutType.Long).Select(w => w.ScheduledDate.Date).ToHashSet();
        var loads = new List<Load>();
        for (var mon = startWeek; mon <= end; mon = mon.AddDays(7))
        {
            int week = (mon - startWeek).Days / 7;
            var weekEnd = mon.AddDays(7);
            var past = recorded.Where(w => w.ScheduledDate >= mon && w.ScheduledDate < weekEnd).ToList();
            var occupied = past.Select(w => w.ScheduledDate.Date).ToHashSet();
            var trained = past.Where(w => w.WorkoutType != WorkoutType.Rest).ToList();
            var cross = prefs.CrossTraining.Where(s => mon.AddDays(s.Day) >= today && mon.AddDays(s.Day) <= end).ToList();
            foreach (var s in cross)
            {
                var date = mon.AddDays(s.Day);
                if (!occupied.Add(date) || s.IsHard && (Near(hard, date) || Near(longDays, date)))
                    throw new PlanInputException(T("A reserved cross-training slot conflicts with a completed workout or event. Move that slot.",
                        "Egy rögzített kiegészítő edzés teljesített edzéssel vagy versennyel ütközik. Helyezd át az alkalmat."));
            }
            var active = races.Where(g => g.EventDate.Date >= mon).GroupBy(g => g.SportType).Select(gr => gr.First()).ToArray();
            int minutes = prefs.WeeklyLimit!.Value - cross.Sum(s => s.Minutes) - trained.Sum(w => w.TargetDurationMinutes ?? 0);
            // Redistribute existing volume into a third run only after an established, unbroken base block.
            bool AddEasyDay(Goal g) => g.SportType == SportType.Run && g.TargetDistanceKm >= 21 && g.UsualSessions == 2 &&
                g.WeeklyMinutes >= 90 && g.BaseWeeks >= 8 && (g.EventDate.Date - mon).Days > TaperDays(g) + 7 &&
                loads.Count(l => l.Sport == g.SportType && l.Week >= week - 4 && startWeek.AddDays(7*l.Week)>=today && l.Long > 0 && l.Short > 0) >= 4 &&
                !races.Any(r => (mon - r.EventDate.Date).Days is >= 0 and <= 7);
            var frequencies = active.ToDictionary(g => g.SportType, g => AddEasyDay(g) ? 3 : g.UsualSessions!.Value);
            int count = Math.Min(prefs.MaxSessionsPerWeek - cross.Count, frequencies.Values.Sum()) - trained.Count;
            var sportCount = trained.GroupBy(w => w.SportType).ToDictionary(gr => gr.Key, gr => gr.Count());
            var sportUsed = trained.GroupBy(w => w.SportType).ToDictionary(gr => gr.Key, gr => gr.Sum(w => w.TargetDurationMinutes ?? 0));
            var inWeek = races.Where(g => g.EventDate.Date >= mon && g.EventDate.Date < weekEnd).ToArray();
            foreach (var g in inWeek)
            {
                var date = g.EventDate.Date;
                if (!occupied.Add(date))
                {
                    if (past.Any(w => w.ScheduledDate.Date == date && w.WorkoutType == WorkoutType.Race && w.TrainingPlan?.GoalId == g.Id)) continue;
                    throw new PlanInputException(T("A reserved day or completed workout occupies the race date.", "A versenynapra más alkalom vagy teljesített edzés esik."));
                }
                int? duration = g.TargetTime is { } time ? (int)Math.Ceiling(time.TotalMinutes) : null;
                result[g.Id].Add(new Workout
                {
                    ScheduledDate = date, SportType = g.SportType, WorkoutType = WorkoutType.Race, Title = g.Name,
                    TargetDistanceKm = g.TargetDistanceKm, TargetDurationMinutes = duration,
                    Phase = TrainingPhase.Taper, WeekNumber = week + 1, DayOfWeek = (date - mon).Days,
                    Description = T("Race day. Start at the effort you practised.", "Versenynap. A begyakorolt erőkifejtéssel kezdj.")
                });
                minutes -= duration ?? 0;
                count--;
                sportCount[g.SportType] = sportCount.GetValueOrDefault(g.SportType) + 1;
                sportUsed[g.SportType] = sportUsed.GetValueOrDefault(g.SportType) + (duration ?? 0);
            }
            if ((inWeek.Length > 0 || cross.Count > 0) && (count < 0 || minutes < 0))
                throw new PlanInputException(T("Races, completed and reserved sessions exceed the shared weekly limits. Adjust the schedule.",
                    "A versenyek, teljesített és rögzített edzések túllépik a közös heti keretet. Módosítsd a beosztást."));
            // Unknown durations are never treated as free minutes in which to add training.
            if (inWeek.Any(g => !g.TargetTime.HasValue) || trained.Any(w => !w.TargetDurationMinutes.HasValue)) continue;
            var available = RaceAdvisor.RaceDays(prefs).Where(i =>
            {
                var date = mon.AddDays(i);
                return date >= today && date <= end && !occupied.Contains(date) && !races.Any(g => Math.Abs((date - g.EventDate.Date).Days) <= 1);
            }).ToList();
            var slots = new List<Slot>();
            foreach (var day in SelectDays(available, count, prefs))
            {
                var date = mon.AddDays(day);
                var eligible = races.Where(g => g.EventDate.Date > date).GroupBy(g => g.SportType).Select(gr => gr.First())
                    .Where(g => sportCount.GetValueOrDefault(g.SportType) < frequencies[g.SportType]).ToArray();
                if (eligible.Length == 0) continue;
                var goal = eligible.OrderBy(g => sportCount.GetValueOrDefault(g.SportType))
                    .ThenBy(g => (Array.FindIndex(active, a => a.SportType == g.SportType) + week) % active.Length).First();
                bool postRace = races.Any(g => (date - g.EventDate.Date).Days is > 0 and <= 7);
                var prior = races.LastOrDefault(g => g.SportType == goal.SportType && g.EventDate.Date < date);
                var begin = prior?.EventDate.Date ?? today;
                double fraction = (date - begin).TotalDays / (goal.EventDate.Date - begin).TotalDays;
                var phase = (goal.EventDate.Date - date).Days <= TaperDays(goal) ? TrainingPhase.Taper :
                    fraction < .30 ? TrainingPhase.Base : fraction < .75 ? TrainingPhase.Build : TrainingPhase.Peak;
                var slot = new Slot(goal, date, methods[goal.Id], phase, week % 4 == 3 && phase != TrainingPhase.Taper, postRace);
                if (day == prefs.PreferredLongRunDay && !postRace && !Near(hard, date) && (goal.EventDate.Date - date).Days >= 7)
                    slot.Type = WorkoutType.Long;
                else if (postRace || (slot.Light && day != prefs.ClubTrainingDay) || day == prefs.ClubTrainingDay && prefs.ClubTrainingType == WorkoutType.Recovery)
                    slot.Type = WorkoutType.Recovery;
                slots.Add(slot);
                sportCount[goal.SportType] = sportCount.GetValueOrDefault(goal.SportType) + 1;
            }
            foreach (var s in slots.Where(s => s.Type == WorkoutType.Long)) longDays.Add(s.Date);
            if (!hard.Any(d => d >= mon && d < weekEnd))
            {
                var quality = slots.Where(s => s.Type == WorkoutType.Easy && !s.Light && !s.PostRace &&
                    s.Method is not (TrainingMethodology.EasyFoundation or TrainingMethodology.HighVolume) &&
                    !(frequencies[s.Goal.SportType] > s.Goal.UsualSessions && !loads.Any(l => l.Sport == s.Goal.SportType && l.Expanded)) &&
                    RaceAdvisor.QualityDay(s.Day, prefs) && !Near(hard, s.Date) && !Near(longDays, s.Date) &&
                    (s.Phase != TrainingPhase.Base || week > 0 || prefs.ClubTrainingDay == s.Day) &&
                    (s.Phase != TrainingPhase.Taper || (s.Goal.EventDate.Date - s.Date).Days >= 4 &&
                        result[s.Goal.Id].Any(w => IsQuality(w.WorkoutType))))
                    .OrderByDescending(s => prefs.ClubTrainingDay == s.Day)
                    .ThenByDescending(s => s.Phase != TrainingPhase.Taper).FirstOrDefault();
                if (quality != null) quality.Type = quality.Method == TrainingMethodology.Polarized ||
                    quality.Method == TrainingMethodology.BlockPeriodization && week / 4 % 2 == 1 ? WorkoutType.Intervals : WorkoutType.Tempo;
            }
            int step = 2 * (week / 4) + Math.Min(week % 4, 2);
            foreach (var group in slots.GroupBy(s => s.Goal.SportType))
            {
                var goal = group.First().Goal;
                double usual = goal.WeeklyMinutes!.Value, longest = Math.Min(usual, goal.LongestMinutes!.Value);
                double ordinary = goal.UsualSessions == 1 ? longest : Math.Min(longest,
                    Math.Max((usual - longest) / (goal.UsualSessions!.Value - 1), usual / goal.UsualSessions.Value * .55));
                var recent = loads.Where(l => l.Sport == group.Key && l.Week >= week - 4).ToArray();
                // Grow from a recent loaded week/exposure, not from weeks elapsed while another sport had the slots.
                double Cap(double baseline, Func<Load, int> metric)
                {
                    if (week == 0) return baseline;
                    int peak = recent.Select(metric).DefaultIfEmpty().Max();
                    double anchor = peak > 0 ? peak : baseline * .75;
                    return Math.Max(week <= 4 ? baseline : 0, anchor) * 1.08;
                }
                double normalLong = Math.Min(RaceAdvisor.LongRange(goal).LongCeiling,
                    Math.Min(longest * (1 + .08 * step), Cap(longest, l => l.Long)));
                if (group.Count() >= 3)
                {
                    var medium = group.FirstOrDefault(s => !s.Light && !s.PostRace && s.Type == WorkoutType.Easy &&
                        s.Phase != TrainingPhase.Taper && (s.Phase != TrainingPhase.Base || s.Method == TrainingMethodology.HighVolume) &&
                        s.Day != prefs.ClubTrainingDay && RaceAdvisor.Gap(s.Day, prefs.PreferredLongRunDay) > 1);
                    if (medium != null) medium.AerobicSupport = true;
                }
                foreach (var s in group)
                {
                    bool longDay = s.Type == WorkoutType.Long;
                    double ordinaryGrowth = s.Method == TrainingMethodology.HighVolume ? .072 : .045;
                    double emphasis = s.AerobicSupport ? 1.10 : s.Type == WorkoutType.Easy && group.Count() > 2 ? .94 : 1;
                    s.Minutes = longDay ? normalLong : Math.Min(normalLong,
                        Math.Min(ordinary * (1 + ordinaryGrowth * step) * emphasis, Cap(ordinary, l => l.Short)));
                }
                double weeklyGrowth = group.First().Method == TrainingMethodology.HighVolume ? .065 : .05;
                var weekCap = Cap(usual, l => l.Total);
                if (group.Count() > goal.UsualSessions && !loads.Any(l => l.Sport == goal.SportType && l.Expanded))
                    weekCap = Math.Min(weekCap, recent.Select(l => l.Total).DefaultIfEmpty().Max());
                Fit(group.ToArray(), Math.Min(Math.Min(usual * (1 + weeklyGrowth * step), usual * 1.65), weekCap) - sportUsed.GetValueOrDefault(group.Key));
            }
            Fit(slots, minutes);
            var added = new List<Workout>();
            foreach (var s in slots.OrderBy(s => s.Date))
            {
                int left = (s.Goal.EventDate.Date - s.Date).Days;
                double factor = s.PostRace ? .53 : s.Phase == TrainingPhase.Taper ? (left <= 6 ? .48 : .70) :
                    s.Light ? .73 : 1;
                int duration = (int)Math.Floor(s.Minutes * factor);
                if (duration < 5) continue;
                if (IsQuality(s.Type) && duration < 15) s.Type = WorkoutType.Easy;
                var (title, description) = Describe(s, week, duration, hu);
                if (prefs.ClubTrainingDay == s.Day)
                {
                    title = T("Club: ", "Klub: ") + title;
                    if (s.Type != prefs.ClubTrainingType)
                        description += T(" Follow this adjusted set instead of adding the usual club workout.", "A szokásos klubprogram hozzáadása helyett ezt a módosított edzést végezd.");
                }
                var workout = new Workout { SportType = s.Goal.SportType, ScheduledDate = s.Date, WeekNumber = week + 1,
                    DayOfWeek = s.Day, Phase = s.Phase, WorkoutType = s.Type, Title = title, Description = description, TargetDurationMinutes = duration };
                added.Add(workout);
                result[s.Goal.Id].Add(workout);
                if (IsQuality(s.Type)) hard.Add(s.Date);
            }
            foreach (var gr in added.Concat(trained).Where(w => w.WorkoutType != WorkoutType.Race).GroupBy(w => w.SportType))
                loads.Add(new(week, gr.Key, gr.Sum(w => w.TargetDurationMinutes ?? 0),
                    gr.Where(w => w.WorkoutType == WorkoutType.Long).Select(w => w.TargetDurationMinutes ?? 0).DefaultIfEmpty().Max(),
                    gr.Where(w => w.WorkoutType != WorkoutType.Long).Select(w => w.TargetDurationMinutes ?? 0).DefaultIfEmpty().Max(),
                    active.Any(g => g.SportType == gr.Key && gr.Count() > g.UsualSessions)));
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
            var why = T($"{g.Name}: the longest session that fits before taper is {best} min. This planner uses {minimum} min as its minimum rehearsal for this distance, not as a guarantee of readiness.",
                $"{g.Name}: a könnyítés előtti időszakban {best} perces hosszú edzés fér el. Ennél a távnál a tervező {minimum} percet vár egy próbaedzéstől. Ez tervezési korlát, nem a versenykészség mércéje.");
            // Only offer the sustainable opening weeks, never a shortened rehearsal labelled as a full race plan.
            var until = new[] { today.AddDays(27), g.EventDate.Date.AddDays(-TaperDays(g) - 1) }.Min();
            var first = result[g.Id].Where(w => w.ScheduledDate <= until).OrderBy(w => w.ScheduledDate).ToList();
            CalendarDraft? opening = goals.Count == 1 && first.Count > 0
                ? new(new() { [g.Id] = first }, until, why) : null;
            throw new RehearsalShortfall(why, opening);
        }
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

    private static (string Title, string Description) Describe(Slot s, int week, int duration, bool hu)
    {
        string T(string en, string magyar) => hu ? magyar : en;
        bool run = s.Goal.SportType == SportType.Run;
        var prefix = s.PostRace ? T("After the race: rest instead if you have not recovered. ", "Verseny után: ha még nem regenerálódtál, inkább pihenj. ") :
            s.Light ? T("Cutback week: keep it light, without making up missed work. ", "Könnyített hét: maradjon könnyű, ne pótolj kimaradt edzést. ") :
            s.Phase == TrainingPhase.Taper ? T("Taper: trim time, keep familiar rhythm. ", "Verseny előtti könnyítés: rövidebb idő, ismerős ritmus. ") : "";
        if (IsQuality(s.Type))
        {
            bool sharp = s.Type == WorkoutType.Intervals;
            bool threshold = s.Method == TrainingMethodology.Threshold;
            int reps = duration < 28 || s.Phase is TrainingPhase.Base or TrainingPhase.Taper ? 2 : 3 + (sharp && week % 2 == 0 ? 1 : 0);
            int warm = Math.Clamp(duration / 5, 6, 15), rest = duration < 25 ? 1 : sharp ? 3 : 2;
            double share = s.Phase == TrainingPhase.Taper ? .12 : sharp ? .18 : threshold ? .34 : .26;
            int work = Math.Clamp((int)(duration * share / reps), 1, sharp ? 3 : threshold ? 10 : 8);
            int easy = duration - warm - reps * work - (reps - 1) * rest;
            var effort = sharp ? T("hard but repeatable, never all-out", "erős, de ismételhető, nem maximális") :
                threshold ? T("comfortably hard, even breathing; no pace test", "kontrolláltan erős, egyenletes légzéssel; nem tempóteszt") :
                T("controlled moderate race rhythm, not goal pace", "kontrollált, mérsékelt versenyritmus, nem előírt céltempó");
            var title = sharp ? T("Short hard repeats", "Rövid, erős ismétlések") : threshold ? T("Sustained threshold repeats", "Tartós küszöbszakaszok") :
                run ? T("Controlled race rhythm", "Kontrollált versenyritmus") : T("Sustained riding effort", "Tartós kerékpáros erőkifejtés");
            return (title, prefix + T($"{warm} min easy, then {reps} × {work} min {effort}, {rest} min easy between. Finish with {easy} min easy.",
                $"{warm} perc könnyű bemelegítés, majd {reps} × {work} perc {effort}, közöttük {rest} perc könnyen. Levezetés: {easy} perc könnyen."));
        }
        if (s.Type == WorkoutType.Long)
        {
            var message = (s.Phase, week % 2, run) switch
            {
                (TrainingPhase.Base, _, true) => T("Stay conversational on a familiar route. Rehearse planned walk breaks if helpful.", "Ismerős útvonalon, beszélgetős tempóban fuss. Ha jól esik, próbáld ki a tervezett sétaszakaszokat."),
                (TrainingPhase.Base, _, false) => T("Settle into comfortable saddle time; practise relaxed pedalling and regular drinking.", "Kényelmes tempóban növeld a nyeregben töltött időt; gyakorold a laza hajtást és a rendszeres ivást."),
                (TrainingPhase.Peak, _, _) => T("Rehearse your event kit, drinking and familiar fuel on similar terrain. Keep the effort easy throughout.", "Hasonló terepen próbáld ki a versenyfelszerelést, az ivást és a megszokott frissítést. Az erőkifejtés végig könnyű maradjon."),
                (TrainingPhase.Taper, _, _) => T("Use a familiar flat route; turn back early rather than testing your endurance.", "Válassz ismerős, sík útvonalat; állóképességi teszt helyett fordulj vissza korábban."),
                (_, 0, true) => T("Choose terrain like the course; shorten your stride on rises to preserve easy effort.", "Válassz a versenyhez hasonló terepet; emelkedőn rövidítsd a lépést, hogy könnyű maradjon az erőkifejtés."),
                (_, 0, false) => T("Practise climbing on course-like terrain. Shift early; keep effort easy rather than chasing speed.", "Gyakorold az emelkedőket a versenyéhez hasonló terepen. Válts időben, sebességcél helyett könnyű erőfeszítéssel tekerj."),
                _ => T("Practise drinking and familiar fuel on the move. Finish able to speak in full sentences.", "Mozgás közben gyakorold az ivást és a megszokott frissítést. A végén is tudj teljes mondatokban beszélni.")
            };
            return (run ? T("Long easy run", "Hosszú, könnyű futás") : T("Long endurance ride", "Hosszú állóképességi tekerés"), prefix + message);
        }
        if (s.Type == WorkoutType.Recovery)
            return (run ? T("Recovery jog or walk", "Átmozgató kocogás vagy séta") : T("Recovery spin", "Átmozgató tekerés"),
                prefix + T("Keep the route flat and the effort very light; stop early if tired.", "Maradj sík terepen, nagyon könnyű erőkifejtéssel; fáradtság esetén fejezd be korábban."));
        if (s.AerobicSupport)
            return (run ? T("Midweek endurance run", "Hétközi állóképességi futás") : T("Midweek endurance ride", "Hétközi állóképességi menet"),
                T("Build a second stretch of easy endurance without turning it into tempo. Settle in gently, hold conversational effort through the middle and ease off at the end.",
                    "Második alkalom a könnyű állóképesség építésére, tempóedzés nélkül. Kezdj lazán, középen tarts beszélgetős erőkifejtést, a végén lassíts."));
        var focus = (week + s.Day) % 3;
        var note = (run, focus) switch
        {
            (true, 0) => T("Use a familiar loop; check that talking comfortably is still easy on the way home.", "Fuss ismerős körön; hazafelé is maradjon kényelmes a beszéd."),
            (true, 1) => T("Run relaxed on gentle terrain, easing off on rises; no pace target.", "Laza futás enyhén változó terepen; emelkedőn lassíts, nincs tempócél."),
            (true, _) => T("Start gently and settle into even, conversational running. Walk if that preserves the effort.", "Óvatos kezdés után fuss egyenletesen, beszélgetős tempóban. Sétálj, ha így tartható az erőkifejtés."),
            (false, 0) => T("Practise smooth gear changes while keeping the ride conversational.", "Gyakorold a finom váltásokat, végig beszélgetős erőkifejtés mellett."),
            (false, 1) => T("Ride a flat loop in a relaxed position; keep the return leg easy even into the wind.", "Laza testhelyzetben tekerj sík körön; visszafelé szembeszélben is maradjon könnyű."),
            _ => T("Find an even pedalling rhythm over gentle terrain without chasing average speed.", "Enyhén változó terepen keress egyenletes pedálritmust, ne az átlagsebességet üldözd.")
        };
        return (run ? T("Easy aerobic run", "Könnyű aerob futás") : T("Easy endurance spin", "Könnyű állóképességi tekerés"), prefix + note);
    }
}
