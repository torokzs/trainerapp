using TrainerApp.Models;

namespace TrainerApp.Services;

public record MethodComparison(TrainingMethodology Method, string Tradeoff, string? UnavailableReason = null);
public record RaceAdvice(TrainingMethodology? Method, string Reason, string Limitation,
    IReadOnlyList<MethodComparison> Alternatives, string Source);

public static class RaceAdvisor
{
    public static RaceAdvice Assess(Goal g, SchedulePreferences prefs, DateTime today, bool hu) =>
        Decide(g, ForAssessment(g, prefs), today.Date, hu, null);

    public static RaceAdvice Choose(Goal g, SchedulePreferences prefs, DateTime today, bool hu) =>
        Decide(g, ForAssessment(g, prefs), today.Date, hu, prefs.MethodChoices?.TryGetValue(g.Id, out var method) == true ? method : null);

    public static bool CanChoose(Goal g, SchedulePreferences prefs, DateTime today, TrainingMethodology method) =>
        Assess(g, prefs, today, false).Method.HasValue && Ineligible(g, ForAssessment(g, prefs), today, method, false) == null;

    public static SchedulePreferences ResolveBudget(SchedulePreferences p, IEnumerable<Goal> goals) =>
        p.WithEstimate(p.MaxMinutesPerWeek.HasValue || p.CrossTraining is null || p.CrossTraining.Any(s => s is null) ? null : SuggestedBudget(p, goals));
    private static SchedulePreferences ForAssessment(Goal g, SchedulePreferences p) => p.WeeklyLimit.HasValue ? p : ResolveBudget(p, [g]);
    internal static int RaceMinutes(SchedulePreferences p) => p.WeeklyLimit!.Value - p.CrossTraining.Sum(s => s.Minutes);
    internal static List<int> RaceDays(SchedulePreferences p) =>
        p.GetAvailableDayIndices().Where(i => !p.CrossTraining.Any(s => s.Day == i)).ToList();
    internal static int Slots(Goal g, SchedulePreferences p) =>
        Math.Min(g.UsualSessions!.Value, Math.Min(RaceDays(p).Count, p.MaxSessionsPerWeek - p.CrossTraining.Count));
    internal static int Gap(int a, int b) => Math.Min(Math.Abs(a - b), 7 - Math.Abs(a - b));
    internal static int EventDay(Goal g) => (g.EventDate.Date - RaceCalendar.Monday(g.EventDate)).Days;

    // A reserved session never shares the long, club or race day; a hard one also needs a buffer day around them.
    internal static bool Fits(CrossTrainingSlot s, SchedulePreferences p, int eventDay) =>
        !(s.Day == p.PreferredLongRunDay || s.Day == p.ClubTrainingDay || s.Day == eventDay ||
          s.IsHard && (Gap(s.Day, eventDay) <= 1 || Gap(s.Day, p.PreferredLongRunDay) <= 1 ||
          p.ClubTrainingDay is int c && p.ClubTrainingType is (WorkoutType.Tempo or WorkoutType.Intervals or WorkoutType.Long) && Gap(s.Day, c) <= 1 ||
          p.CrossTraining.Any(other => other.IsHard && other.Day != s.Day && Gap(other.Day, s.Day) <= 1)));

    // Adds recurring Strava sessions that fit around the race schedule; may move the long day once to make room.
    public static RoutinePlacement PlaceRoutines(SchedulePreferences p, IReadOnlyList<HistoryRoutine> routines, IReadOnlyCollection<Goal> goals)
    {
        var eventDays = goals.Select(EventDay).Distinct().ToArray();
        bool Valid() => p.CrossTraining.All(s => eventDays.All(e => Fits(s, p, e))) &&
            goals.All(g => g.UsualSessions is not int usual || Slots(g, p) >= Math.Min(usual, 3));
        List<HistoryRoutine> added = [], skipped = [];
        int? movedFrom = null;
        foreach (var r in routines.OrderByDescending(r => r.Weeks).ThenBy(r => r.Slot.Effort))
        {
            if (p.CrossTraining.Any(s => s.Day == r.Slot.Day)) { skipped.Add(r); continue; }
            p.CrossTraining.Add(r.Slot);
            if (Valid()) { added.Add(r); continue; }
            var original = p.PreferredLongRunDay;
            if (movedFrom == null && p.ClubTrainingType != WorkoutType.Long)
                foreach (var day in new[] { 6, 5, 0, 1, 2, 3, 4 }.Where(d => d != original && p.AvailableDays[d] &&
                    d != p.ClubTrainingDay && p.CrossTraining.All(s => s.Day != d)))
                {
                    p.PreferredLongRunDay = day;
                    if (Valid()) { movedFrom = original; break; }
                }
            if (movedFrom == original && p.PreferredLongRunDay != original) { added.Add(r); continue; }
            p.PreferredLongRunDay = original;
            p.CrossTraining.Remove(r.Slot);
            skipped.Add(r);
        }
        return new(added, skipped, movedFrom);
    }

    // Product scope and planning guardrails, not pace conversions or readiness predictions.
    internal static (int MinimumRehearsal, int LongCeiling) LongRange(Goal g) =>
        (g.SportType, g.TargetDistanceKm) switch
        {
            (SportType.Run, >= 40) => (120, 175), (SportType.Run, >= 30) => (95, 155),
            (SportType.Run, >= 21) => (70, 125), (SportType.Run, >= 10) => (0, 100),
            (SportType.Run, _) => (0, 75), (_, >= 160) => (150, 270), (_, >= 100) => (110, 240),
            (_, >= 70) => (75, 180), _ => (0, 135)
        };

    // The most the calendar can use: fixed sessions plus each race sport's progression cap (usual load +65 %),
    // never below what the required long rehearsal needs (long session ≤ 60 % of the race-sport minutes)
    // or what race week needs (the race plus the fixed sessions before it).
    public static int? SuggestedBudget(SchedulePreferences p, IEnumerable<Goal> goals)
    {
        var timed = goals.Where(g => g.WeeklyMinutes.HasValue).ToList();
        if (timed.Count == 0) return null;
        var growth = timed.GroupBy(g => g.SportType)
            .Sum(s => s.Max(g => Math.Max(g.WeeklyMinutes!.Value * 1.65, LongRange(g).MinimumRehearsal / .6)));
        var total = Math.Max(p.CrossTraining.Sum(s => s.Minutes) + growth, timed.Max(RaceWeekMinutes));
        return Math.Clamp((int)Math.Ceiling(total / 15) * 15, 15, 3600);
        double RaceWeekMinutes(Goal g) => (g.TargetTime?.TotalMinutes ?? 0) + p.CrossTraining.Where(s => s.Day <= EventDay(g)).Sum(s => s.Minutes);
    }

    internal static bool QualityDay(int i, SchedulePreferences p) =>
        Gap(i, p.PreferredLongRunDay) > 1 && !p.CrossTraining.Any(s => s.IsHard && Gap(i, s.Day) <= 1) &&
        !(p.ClubTrainingDay.HasValue && p.ClubTrainingType is (WorkoutType.Intervals or WorkoutType.Tempo) && i != p.ClubTrainingDay) &&
        (p.ClubTrainingDay != i || p.ClubTrainingType is WorkoutType.Intervals or WorkoutType.Tempo);

    private static string? Ineligible(Goal g, SchedulePreferences p, DateTime today, TrainingMethodology method, bool hu)
    {
        string T(string en, string magyar) => hu ? magyar : en;
        if (method == TrainingMethodology.EasyFoundation) return null;
        var (sessions, minutes) = method switch
        {
            TrainingMethodology.Pyramidal => (2, 60), TrainingMethodology.Polarized => (3, 150),
            TrainingMethodology.Threshold => (3, 120), TrainingMethodology.HighVolume => (3, 180),
            TrainingMethodology.BlockPeriodization => (4, 180), _ => (0, 0)
        };
        if (sessions == 0) return T("Unknown training method.", "Ismeretlen edzésmódszer.");
        var baseWeeks = TrainingMethodologyInfo.RequiredRegularWeeks(method);
        List<string> missing = [];
        if (g.BaseWeeks < baseWeeks) missing.Add(T($"Regular training: {g.BaseWeeks} of {baseWeeks} weeks. If you have trained longer than the Strava window, correct your history.", $"Rendszeres edzés: {g.BaseWeeks} hét a szükséges {baseWeeks} helyett. Ha régebb óta edzel, pontosítsd az edzésmúltat."));
        if (Slots(g, p) < sessions) missing.Add(T($"Usable sessions at the start: {Slots(g,p)}; needs {sessions}.", $"Beilleszthető sportági alkalom induláskor: {Slots(g,p)}; szükséges: {sessions}."));
        if (g.WeeklyMinutes < minutes) missing.Add(T($"Recent sport volume: {g.WeeklyMinutes} min/week; needs {minutes}.", $"Szokásos sportági idő: {g.WeeklyMinutes} perc/hét; szükséges: {minutes}."));
        if (RaceMinutes(p) < minutes) missing.Add(T($"Remaining time: {RaceMinutes(p)} min/week; needs {minutes}.", $"Megmaradó idő: {RaceMinutes(p)} perc/hét; szükséges: {minutes}."));
        if (method == TrainingMethodology.BlockPeriodization && (g.EventDate.Date - today.Date).Days < 56)
            missing.Add(T("The race is less than eight weeks away.", "A versenyig nincs meg a szükséges nyolc hét."));
        if (method != TrainingMethodology.HighVolume)
        {
            if (p.CrossTraining.Count(s => s.IsHard) >= 2)
                missing.Add(T("Two hard cross-training sessions already occupy the week's hard days.", "Már legalább két intenzív keresztedzés terheli a hetet."));
            else if (!RaceCalendar.SelectDays(RaceDays(p), Slots(g, p), p).Any(i => QualityDay(i, p)))
                missing.Add(T("No separate quality day fits around the long, club and hard sessions.", "A hosszú, a klub- és az intenzív edzések mellett nem marad külön minőségi nap."));
        }
        return missing.Count == 0 ? null : string.Join(" ", missing);
    }

    private static RaceAdvice Decide(Goal g, SchedulePreferences p, DateTime today, bool hu, TrainingMethodology? choice)
    {
        string T(string en, string magyar) => hu ? magyar : en;
        bool run = g.SportType == SportType.Run;
        var source = !run ? "https://pubmed.ncbi.nlm.nih.gov/36640771/" : g.TargetDistanceKm >= 30 ?
            "https://pubmed.ncbi.nlm.nih.gov/39616560/" : "https://pubmed.ncbi.nlm.nih.gov/39888556/";
        RaceAdvice Stop(string why) => choice.HasValue ? throw new PlanInputException($"{g.Name}: {why}") : new(null, why, "", [], source);
        var days = (g.EventDate.Date - today).Days;
        if (!Enum.IsDefined(g.SportType) || days is <= 0 or > 730 || !double.IsFinite(g.TargetDistanceKm) ||
            g.TargetDistanceKm < .5 || g.TargetDistanceKm > (run ? 42.3 : 200))
            return Stop(T("Choose a future event within two years. This planner covers runs up to the marathon and rides up to 200 km, not ultra-distance preparation.",
                "Válassz két éven belüli jövőbeli versenyt. Ez a tervező maratonig terjedő futást és legfeljebb 200 km-es kerékpározást támogat, ultratávú felkészülést nem."));
        if (g.UsualSessions is null || g.WeeklyMinutes is null || g.LongestMinutes is null || g.BaseWeeks is null)
            return Stop(T("Enter your usual weekly minutes, sessions, weeks of regular training and longest recent session. A future budget is not training history.",
                "Add meg a szokásos heti perceket, alkalmakat, a rendszeres edzés heteit és a leghosszabb edzés idejét. A jövőbeni időkeret nem edzésmúlt."));
        if (g.UsualSessions is < 1 or > 14 || g.WeeklyMinutes is < 15 or > 3600 || g.LongestMinutes is < 5 or > 1440 ||
            g.BaseWeeks is < 1 or > 5200 || g.LongestKm is double km && (!double.IsFinite(km) || km <= 0) ||
            g.RecentResultMinutes is <= 0 || g.TargetTime?.TotalMinutes is <= 0 || p.OtherSportMinutesPerWeek is < 0 or > 3600)
            return Stop(T("Check the manually entered history and event target; a race build needs a recent regular base.",
                "Ellenőrizd a kézzel megadott előzményeket és a versenycélt; a versenytervhez közelmúltbeli rendszeres alap kell."));
        if (p.AvailableDays is not { Length: 7 } || p.PreferredLongRunDay is < 0 or > 6 || !p.AvailableDays[p.PreferredLongRunDay] ||
            p.ClubTrainingDay is < 0 or > 6 || (p.ClubTrainingDay is int club && (!p.AvailableDays[club] ||
            ((club == p.PreferredLongRunDay) != (p.ClubTrainingType == WorkoutType.Long)) ||
            p.ClubTrainingType is WorkoutType.Race or WorkoutType.Rest)) ||
            p.MaxSessionsPerWeek is < 1 or > 7 || p.WeeklyLimit is null or < 15 or > 3600)
            return Stop(T("Set a weekly limit and compatible, available long and club days.",
                "Adj meg heti keretet, valamint elérhető, egymással összeegyeztethető hosszú és klubnapot."));
        if (p.CrossTraining == null || p.CrossTraining.Any(s => s is null || s.Day is < 0 or > 6 || s.Minutes is < 5 or > 480 ||
            s.Effort is < 1 or > 10 || !Enum.IsDefined(s.Sport)) || p.CrossTraining.Select(s => s.Day).Distinct().Count() != p.CrossTraining.Count)
            return Stop(T("Check cross-training days, minutes and effort (1–10); use at most one slot per day.",
                "Ellenőrizd a kiegészítő edzés napját, perceit és erőkifejtését (1–10); naponta egy alkalom adható meg."));
        var eventDay = EventDay(g);
        if (p.CrossTraining.Any(s => !Fits(s, p, eventDay)))
            return Stop(T("Move the conflicting cross-training slot, long/club day or event. Hard sessions need an intervening day before or after a long, hard or race day.",
                "Helyezd át az ütköző kiegészítő edzést, hosszú/klubnapot vagy versenyt. Intenzív edzés és hosszú, intenzív vagy versenynap között legyen egy köztes nap."));
        var slots = Slots(g, p);
        var budget = RaceMinutes(p);
        if (slots < 1 || budget < Math.Max(15, slots * 5) || (p.ClubTrainingDay.HasValue && p.ClubTrainingDay != p.PreferredLongRunDay && slots < 2))
            return Stop(T("Not enough weekly sessions or minutes remain for the long and reserved sessions. Change the schedule.",
                "Nem marad elég heti alkalom vagy perc a hosszú és a rögzített edzésekre. Módosítsd a beosztást."));
        var eventWeekSlots = p.CrossTraining.Where(s => s.Day <= eventDay && RaceCalendar.Monday(g.EventDate).AddDays(s.Day) >= today).ToArray();
        if (g.TargetTime?.TotalMinutes + eventWeekSlots.Sum(s => s.Minutes) > p.WeeklyLimit || eventWeekSlots.Length >= p.MaxSessionsPerWeek)
        {
            var need = (int)Math.Ceiling((g.TargetTime?.TotalMinutes ?? 0) + eventWeekSlots.Sum(s => s.Minutes));
            return Stop(T($"Race week needs {need} min (the race plus {eventWeekSlots.Sum(s => s.Minutes)} min of fixed sessions) and {eventWeekSlots.Length + 1} sessions. Raise the weekly limits or remove a fixed session.",
                $"A versenyhétre {need} perc kell (a verseny és {eventWeekSlots.Sum(s => s.Minutes)} perc fix alkalom), valamint {eventWeekSlots.Length + 1} alkalom. Emeld a heti keretet, vagy vegyél ki egy fix alkalmat."));
        }
        var (minimum, _) = LongRange(g);
        var far = g.LongestKm is { } longestKm ? longestKm < g.TargetDistanceKm / 2 : g.LongestMinutes < (run ? 75 : 90);
        int loadingWeeks = Math.Max(0, (days - RaceCalendar.TaperDays(g)) / 7);
        // Even an uninterrupted build cannot outgrow the long-session progression or the shared budget.
        var reachable = Math.Min(g.LongestMinutes.Value * (1 + .08 * (2 * (loadingWeeks / 4) + Math.Min(loadingWeeks % 4, 2))),
            Math.Min(budget - (slots - 1) * 10, budget * .60));
        if (minimum > 0 && (slots < 2 || reachable < minimum || far && days < (run && g.TargetDistanceKm >= 40 ? 70 : 42)))
            return Stop(T($"With {slots} usable sessions, {budget} min/week, a {g.LongestMinutes}-min recent long session and {days} days, there is not room to prepare for {g.TargetDistanceKm:g} km. Allow more time, choose a shorter event or revise the schedule; do not cram.",
                $"{slots} beilleszthető alkalommal, heti {budget} perccel, {g.LongestMinutes} perces közelmúltbeli hosszú edzéssel és {days} nappal nem fér bele a {g.TargetDistanceKm:g} km-es felkészülés. Adj több időt, válassz rövidebb távot vagy módosítsd a beosztást; ne zsúfold össze az edzéseket."));
        if (g.TargetTime is TimeSpan time && g.RecentResultMinutes is int prior && time.TotalMinutes < prior * (days < 42 ? .95 : .8))
            return Stop(T("Compared with your recent result at this distance, revise the time target or allow more preparation.",
                "Az azonos távú friss eredményedhez képest módosítsd az időcélt, vagy hagyj több felkészülési időt."));

        var recommended = !g.TargetTime.HasValue ? TrainingMethodology.EasyFoundation :
            g.BaseWeeks >= 40 && slots >= 4 && minimum == 0 && Ineligible(g, p, today, TrainingMethodology.Polarized, hu) == null ? TrainingMethodology.Polarized :
            Ineligible(g, p, today, TrainingMethodology.Pyramidal, hu) == null ? TrainingMethodology.Pyramidal : TrainingMethodology.EasyFoundation;
        var selected = choice ?? recommended;
        if (choice.HasValue && Ineligible(g, p, today, selected, hu) is { } whyNot)
            throw new PlanInputException($"{g.Name}: {whyNot}");
        string Tradeoff(TrainingMethodology m) => m switch
        {
            TrainingMethodology.EasyFoundation => run
                ? T("Build easy time on your feet, using rehearsed walk breaks if helpful; less practice at sustained race effort.", "Könnyű futással építi a talpon töltött időt, igény szerint begyakorolt sétákkal; kevesebb a tartós versenyerőfeszítés.")
                : T("Build comfortable time in the saddle; less practice at sustained race effort.", "A kényelmesen nyeregben töltött időt építi; kevesebb a tartós versenyerőfeszítés."),
            TrainingMethodology.Pyramidal => T("Mostly easy minutes with controlled, moderate race-effort segments for specificity; allow recovery after them.", "A könnyű percek mellé kontrollált, mérsékelt versenyritmus társul; utána regenerációra is időt kell hagyni."),
            TrainingMethodology.Polarized => T("Easy volume plus a separate day of short, hard repeats; sharper stimulus, less sustained race-rhythm practice.", "Könnyű edzésidő és külön napon rövid, erős ismétlések; élesebb inger, de kevesebb tartós versenyritmus."),
            TrainingMethodology.Threshold => T("Repeat comfortably hard, sustained efforts with easy recoveries; more specific to a time trial or climb, more fatiguing than easy volume.", "Tartós, kontrolláltan erős szakaszok könnyű pihenőkkel; időfutamra vagy emelkedőre célzottabb, de fárasztóbb a könnyű edzésnél."),
            TrainingMethodology.BlockPeriodization => T("Alternate blocks focused on sustained efforts and short hard repeats, without stacking hard days; requires a regular base and recovery time.", "Tartós erőkifejtésre, majd rövid erős ismétlésekre összpontosító blokkok, egymásra zsúfolt intenzív napok nélkül; rendszeres alap és regeneráció kell hozzá."),
            _ => T("Emphasize longer easy support sessions, not extra intensity; limited by both history and the remaining weekly minutes.", "Hosszabb könnyű kiegészítő sportági edzéseket helyez előtérbe, nem több intenzitást; az előzmények és a maradék heti keret szab határt.")
        };
        var alternatives = Enum.GetValues<TrainingMethodology>().Where(m => m != selected).Select(m =>
            new MethodComparison(m, Tradeoff(m), Ineligible(g, p, today, m, hu))).ToArray();
        var facts = T($"{g.WeeklyMinutes} usual sport min/week, {slots} usable sessions, {g.LongestMinutes} min longest and {days} days to race day. ",
            $"A szokásos sportági heted {g.WeeklyMinutes} perc, {slots} alkalommal számolhatunk, a leghosszabb edzésed {g.LongestMinutes} perc, a rajtig {days} nap van. ");
        if (selected != recommended) facts += T($"Your choice instead of {TrainingMethodologyInfo.GetDisplayName(recommended)}: ",
            $"Az ajánlott {TrainingMethodologyInfo.GetDisplayName(recommended, true)} helyett ezt választottad: ");
        else facts += recommended switch
        {
            TrainingMethodology.EasyFoundation => !g.TargetTime.HasValue
                ? T("For a finish goal, prioritize repeatable easy sessions. ", "A teljesítési célhoz legyen első a rendszeresen ismételhető könnyű edzés. ")
                : T("Your current base or schedule leaves little room for a separate quality day. ", "A jelenlegi alapod vagy időbeosztásod kevés teret ad egy külön minőségi napnak. "),
            TrainingMethodology.Polarized => T("Your established base and available days can support a distinct hard stimulus for this shorter event. ", "A tartós alapod és az elérhető napjaid mellett ezen a rövidebb távon elfér egy elkülönített erős inger. "),
            _ => T("For your time goal, practise sustained effort without displacing the long session. ", "Az időcélhoz a hosszú edzés megőrzése mellett gyakorold a tartós erőkifejtést. ")
        };
        var limit = g.TargetTime.HasValue && !g.RecentResultMinutes.HasValue
            ? T("No recent result at this distance: target time is an aspiration, not a predicted finish or training pace.", "Friss, azonos távú eredmény nélkül az időcél kívánság, nem célidő-előrejelzés vagy edzéstempó.")
            : T("Effort-based starting guidelines, not a performance or injury-prevention guarantee.", "Ezek erőkifejtésen alapuló kiindulási javaslatok, nem eredmény- vagy sérülésmentességi garanciák.");
        if (minimum > 0 && far) limit += T(" Reassess your long-session tolerance after the base phase.", " Az alapozás végén értékeld újra, hogyan viseled a hosszú edzést.");
        var why = facts + Tradeoff(selected);
        if (g.ElevationGainMeters > 0) why += T($" Practise pacing on terrain resembling the event's {g.ElevationGainMeters:g} m of climbing.", $" A verseny {g.ElevationGainMeters:g} méteres szintemelkedéséhez hasonló terepen is gyakorold az erőbeosztást.");
        return new(selected, why, limit, alternatives, source);
    }
}
