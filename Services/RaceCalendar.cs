using TrainerApp.Models;

namespace TrainerApp.Services;

public sealed class PlanInputException(string message) : Exception(message);

public static class RaceCalendar
{
    public static DateTime Monday(DateTime date) => date.Date.AddDays(-(((int)date.DayOfWeek + 6) % 7));

    public static Dictionary<int, List<Workout>> Build(IReadOnlyList<Goal> goals, SchedulePreferences prefs,
        DateTime today, bool hu, IReadOnlyList<Workout>? completed = null)
    {
        string T(string en, string magyar) => hu ? magyar : en;
        if (goals.Count == 0) throw new PlanInputException(T("Select at least one event.", "Válassz legalább egy eseményt."));
        today = today.Date;
        var advice = goals.ToDictionary(g => g.Id, g => RaceAdvisor.Assess(g, prefs, today, hu));
        foreach (var g in goals)
            if (advice[g.Id].Method == null) throw new PlanInputException($"{g.Name}: {advice[g.Id].Reason}");
        var races = goals.OrderBy(g => g.EventDate).ThenBy(g => g.Id).ToArray();
        if (races.Zip(races.Skip(1)).Any(pair => (pair.Second.EventDate.Date - pair.First.EventDate.Date).Days < 2))
            throw new PlanInputException(T("Events on the same or consecutive days conflict. Select the priority event for this calendar.", "Azonos vagy szomszédos versenynapok ütköznek. Ehhez a naptárhoz válaszd ki az elsődleges eseményt."));
        var result = goals.ToDictionary(g => g.Id, _ => new List<Workout>());
        var startWeek = Monday(today);
        var lastDay = races[^1].EventDate.Date;
        var recorded = completed ?? [];
        for (var mon = startWeek; mon <= lastDay; mon = mon.AddDays(7))
        {
            var week = (mon - startWeek).Days / 7;
            var weekEnd = mon.AddDays(7);
            var past = recorded.Where(w => w.ScheduledDate >= mon && w.ScheduledDate < weekEnd && w.WorkoutType != WorkoutType.Rest).ToList();
            var usedDays = past.Select(w => w.ScheduledDate.Date).ToHashSet();
            var active = races.Where(g => g.EventDate.Date >= mon).GroupBy(g => g.SportType).Select(group => group.First()).ToArray();
            var minutes = prefs.MaxMinutesPerWeek!.Value - past.Sum(w => w.TargetDurationMinutes ?? 0);
            var count = Math.Min(prefs.MaxSessionsPerWeek, active.Sum(g => g.UsualSessions!.Value)) - past.Count;
            var inWeek = races.Where(g => g.EventDate >= mon && g.EventDate < weekEnd).ToList();
            foreach (var g in inWeek)
            {
                if (!usedDays.Add(g.EventDate.Date))
                {
                    if (past.Any(w => w.ScheduledDate.Date == g.EventDate.Date && w.WorkoutType == WorkoutType.Race && w.TrainingPlan?.GoalId == g.Id)) continue;
                    throw new PlanInputException(T("A completed workout already occupies the race date.", "A versenynapon már van teljesített edzés."));
                }
                result[g.Id].Add(new Workout
                {
                    ScheduledDate = g.EventDate.Date,
                    WorkoutType = WorkoutType.Race,
                    SportType = g.SportType,
                    TargetDistanceKm = g.TargetDistanceKm,
                    TargetDurationMinutes = g.TargetTime is { } target ? (int)Math.Ceiling(target.TotalMinutes) : null,
                    Title = g.Name,
                    Description = T("Race day. Start at the effort you practised.", "Versenynap. A begyakorolt erőkifejtéssel kezdj."),
                    Phase = TrainingPhase.Taper,
                    WeekNumber = week + 1,
                    DayOfWeek = (g.EventDate.Date - mon).Days
                });
                count--;
                minutes -= result[g.Id][^1].TargetDurationMinutes ?? 0;
            }
            if (inWeek.Count > 0 && (count < 0 || minutes < 0))
                throw new PlanInputException(T("The race exceeds the weekly schedule. Adjust your limits or event selection.", "A verseny túllépi a heti keretet. Módosítsd a keretet vagy a kiválasztott eseményeket."));
            // A finish-only event has no reliable duration. Reserve its week rather than
            // promising that additional training fits in an unknown remaining time budget.
            if (inWeek.Any(g => !g.TargetTime.HasValue)) continue;
            var available = prefs.GetAvailableDayIndices().Where(i =>
            {
                var date = mon.AddDays(i);
                return date >= today && date <= lastDay && !usedDays.Contains(date) &&
                    !races.Any(g => Math.Abs((date - g.EventDate.Date).Days) <= 1);
            }).ToList();
            var selected = new List<int>();
            foreach (var i in new int?[] { prefs.PreferredLongRunDay, prefs.ClubTrainingDay })
                if (i is int d && available.Contains(d) && !selected.Contains(d) && selected.Count < count) selected.Add(d);
            // Prefer a gap between days instead of filling the front of the week.
            while (selected.Count < count && selected.Count < available.Count)
                selected.Add(available.Except(selected).OrderByDescending(i => selected.Count == 0 ? 0 :
                    selected.Min(j => Math.Min(Math.Abs(i - j), 7 - Math.Abs(i - j)))).ThenBy(i => i).First());
            var sportCount = past.GroupBy(w => w.SportType).ToDictionary(gr => gr.Key, gr => gr.Count());
            var sportMinutes = past.GroupBy(w => w.SportType).ToDictionary(gr => gr.Key, gr => gr.Sum(w => w.TargetDurationMinutes ?? 0));
            var hardDays = recorded.Where(w => w.WorkoutType is WorkoutType.Tempo or WorkoutType.Intervals or WorkoutType.Race)
                .Select(w => w.ScheduledDate.Date).Concat(result.Values.SelectMany(x => x)
                    .Where(w => w.WorkoutType is WorkoutType.Tempo or WorkoutType.Intervals or WorkoutType.Race).Select(w => w.ScheduledDate.Date)).ToHashSet();
            for (var slot = 0; slot < selected.Count; slot++)
            {
                var i = selected[slot];
                var date = mon.AddDays(i);
                var eligible = races.Where(g => g.EventDate.Date > date)
                    .GroupBy(g => g.SportType).Select(gr => gr.First()).Where(g => sportCount.GetValueOrDefault(g.SportType) < g.UsualSessions).ToArray();
                if (eligible.Length == 0 || minutes < 5) continue;
                var goal = eligible.OrderBy(g => sportCount.GetValueOrDefault(g.SportType))
                    .ThenBy(g => (Array.FindIndex(active, a => a.SportType == g.SportType) + week) % active.Length).First();
                var weeksLeft = (goal.EventDate.Date - date).Days / 7.0;
                var fraction = (double)(date - today).Days / Math.Max(1, (goal.EventDate.Date - today).Days);
                var phase = weeksLeft < (goal.TargetDistanceKm >= (goal.SportType == SportType.Run ? 30 : 100) ? 2 : 1)
                    ? TrainingPhase.Taper : fraction < .32 ? TrainingPhase.Base : fraction < .77 ? TrainingPhase.Build : TrainingPhase.Peak;
                var recovery = week % 4 == 3 && phase != TrainingPhase.Taper;
                var growth = Math.Min(1.8, 1 + .055 * (week - week / 4));
                var factor = growth * (phase == TrainingPhase.Taper ? (weeksLeft < 1 ? .55 : .74) : recovery ? .77 : 1);
                var budget = (int)Math.Floor(goal.WeeklyMinutes!.Value * factor) - sportMinutes.GetValueOrDefault(goal.SportType);
                var method = advice[goal.Id].Method!.Value;
                var club = prefs.ClubTrainingDay == i;
                bool qualityAllowed = method != TrainingMethodology.EasyFoundation && !recovery && phase != TrainingPhase.Taper &&
                    !hardDays.Any(day => Math.Abs((date - day).Days) <= 1) &&
                    !hardDays.Any(day => day >= mon && day < weekEnd);
                var type = i == prefs.PreferredLongRunDay ? WorkoutType.Long : club ? prefs.ClubTrainingType ?? WorkoutType.Easy :
                    !prefs.ClubTrainingDay.HasValue && qualityAllowed && phase != TrainingPhase.Base ?
                        (method == TrainingMethodology.Polarized ? WorkoutType.Intervals : WorkoutType.Tempo) : WorkoutType.Easy;
                if ((type is WorkoutType.Tempo or WorkoutType.Intervals) && !qualityAllowed) type = WorkoutType.Easy;
                var usualCount = goal.UsualSessions!.Value;
                var usualMinutes = goal.WeeklyMinutes!.Value;
                var usualLong = Math.Min(usualMinutes, goal.LongestMinutes!.Value);
                var shortSession = usualCount == 1 ? usualMinutes : (usualMinutes - usualLong) / (double)(usualCount - 1);
                var desired = type == WorkoutType.Long ? usualLong * factor :
                    Math.Min(usualLong, shortSession) * factor;
                if (active.Length > 1)
                    desired = Math.Min(desired, (double)prefs.MaxMinutesPerWeek.Value / Math.Max(1, selected.Count) * (type == WorkoutType.Long ? 1.3 : 1));
                // Scale to the available week rather than spending every minute on the
                // first (long) session and silently losing the remaining scheduled days.
                var remaining = selected.Count - slot;
                var sessionCap = remaining == 1 ? minutes : (int)(minutes / (double)remaining *
                    (type == WorkoutType.Long ? 1.35 : 1));
                var duration = Math.Min(Math.Min(sessionCap, budget), Math.Max(5, (int)Math.Round(desired)));
                if (duration < 5) continue;
                var (title, purpose) = Describe(goal, type, week, phase, recovery, hu);
                if (club)
                {
                    title = T("Club session: ", "Klubedzés: ") + title;
                    if (type != prefs.ClubTrainingType)
                        purpose += T(" Join only at easy effort this week; don't add the harder club set.", "A klubbal ezen a héten csak könnyű erőfeszítéssel tarts; a keményebb blokkot ne add hozzá.");
                }
                result[goal.Id].Add(new Workout
                {
                    SportType = goal.SportType,
                    ScheduledDate = date,
                    WeekNumber = week + 1,
                    DayOfWeek = i,
                    Phase = phase,
                    WorkoutType = type,
                    Title = title,
                    Description = purpose,
                    TargetDurationMinutes = duration
                });
                minutes -= duration;
                sportCount[goal.SportType] = sportCount.GetValueOrDefault(goal.SportType) + 1;
                sportMinutes[goal.SportType] = sportMinutes.GetValueOrDefault(goal.SportType) + duration;
                if (type is WorkoutType.Tempo or WorkoutType.Intervals) hardDays.Add(date);
            }
        }
        return result;
    }

    private static (string, string) Describe(Goal g, WorkoutType type, int week,
        TrainingPhase phase, bool recovery, bool hu)
    {
        string T(string en, string magyar) => hu ? magyar : en;
        bool run = g.SportType == SportType.Run;
        var focus = recovery ? T("A lighter week: finish feeling fresh. ", "Könnyített hét: maradjon tartalék a végén. ") :
            phase == TrainingPhase.Taper ? T("Ease into race day; avoid adding missed sessions. ", "Frissülj a versenyre; ne pótolj kimaradt edzést. ") : "";
        var (title, why) = (run, type) switch
        {
            (true, WorkoutType.Long) => (T("Long easy run", "Hosszú, könnyű futás"), week % 2 == 0
                ? T("Stay conversational; practise a walk break if that helps keep the effort steady.", "Beszélgetős tempóban fuss; ha segít az egyenletes terhelésben, próbálj ki sétaszakaszt.")
                : T("Rehearse your race-day routine on a familiar route, without chasing pace.", "Ismerős útvonalon próbáld ki a versenynapi rutinodat, tempókényszer nélkül.")),
            (false, WorkoutType.Long) => (T("Endurance ride", "Hosszú állóképességi tekerés"), week % 2 == 0
                ? T("Build comfortable time in the saddle and practise regular drinking.", "Gyakorold a kényelmesen nyeregben töltött időt és a rendszeres ivást.")
                : T("Choose terrain like your event. Shift early to keep the effort even.", "Válassz a versenyhez hasonló terepet. Válts időben, hogy egyenletes maradjon a terhelés.")),
            (_, WorkoutType.Intervals) => (T("Short controlled efforts", "Rövid, kontrollált szakaszok"),
                T("After an easy warm-up alternate short brisk efforts with easy recovery. Finish easy, not all-out.", "Könnyű bemelegítés után váltogass rövid lendületes és könnyű szakaszokat. Lazán zárj, ne kifulladásig.")),
            (_, WorkoutType.Tempo) => (run ? T("Race rhythm", "Versenyritmus") : T("Steady time-trial effort", "Egyenletes időfutamszakasz"),
                run ? T("Within an easy run, practise a controlled stretch of race effort, not a time trial.", "Könnyű futásba illessz kontrollált versenyerőfeszítést, ne időre fuss.")
                : T("Practise steady breathing and a sustainable riding position, with easy riding before and after.", "Gyakorold az egyenletes légzést és a tartható testhelyzetet, előtte és utána könnyű hajtással.")),
            (true, _) => (T("Easy run", "Könnyű futás"), week % 2 == 0 ? T("Use a familiar loop and keep full sentences comfortable.", "Ismerős körön fuss; közben tudj teljes mondatokban beszélni.") : T("Try a different route at the same easy effort.", "Próbálj ki másik útvonalat ugyanolyan könnyű erőkifejtéssel.")),
            _ => (T("Easy spin", "Könnyű tekerés"), week % 2 == 0 ? T("Find a relaxed rhythm; don't chase average speed.", "Találj kényelmes ritmust, ne az átlagsebességet üldözd.") : T("Practise smooth gear changes while keeping the ride conversational.", "Gyakorold a finom váltásokat végig beszélgetős erőkifejtés mellett."))
        };
        return (title, focus + why);
    }
}
