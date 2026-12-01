using TrainerApp.Models;

namespace TrainerApp.Services;

public record MethodComparison(TrainingMethodology Method, string Tradeoff, string? UnavailableReason = null, MethodTiming? Timing = null);
public record RaceAdvice(TrainingMethodology? Method, string Reason, string Limitation,
    IReadOnlyList<MethodComparison> Alternatives, string Source)
{
    /// <summary>Things the athlete should know or change; never a reason to refuse a calendar.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public IReadOnlyList<MethodTiming> Timings { get; init; } = [];
    public RacePhases? Phases { get; init; }
    public string PhasePlan { get; init; } = "";
    public TimeSpan? PlanningTime { get; init; }
    /// <summary>The warning about a long session that cannot reach the rehearsal length (the calendar re-checks it).</summary>
    public string? LongRunWarning { get; init; }
}

public static class RaceAdvisor
{
    public static RaceAdvice Assess(Goal g, SchedulePreferences prefs, DateTime today, bool hu) =>
        Decide(g, ForAssessment(g, prefs), today.Date, hu, null);

    public static RaceAdvice Choose(Goal g, SchedulePreferences prefs, DateTime today, bool hu) =>
        Decide(g, ForAssessment(g, prefs), today.Date, hu, prefs.MethodChoices?.TryGetValue(g.Id, out var method) == true ? method : null);

    public static bool CanChoose(Goal g, SchedulePreferences prefs, DateTime today, TrainingMethodology method) =>
        Assess(g, prefs, today, false).Method.HasValue && Ineligible(g, ForAssessment(g, prefs), today.Date, method, false) == null;

    public static string? WhyNot(Goal g, SchedulePreferences prefs, DateTime today, TrainingMethodology method, bool hu) =>
        Ineligible(g, ForAssessment(g, prefs), today.Date, method, hu);

    public static SchedulePreferences ResolveBudget(SchedulePreferences p, IEnumerable<Goal> goals) =>
        p.WithEstimate(p.MaxMinutesPerWeek.HasValue || p.CrossTraining is null || p.CrossTraining.Any(s => s is null) ? null : SuggestedBudget(p, goals));
    private static SchedulePreferences ForAssessment(Goal g, SchedulePreferences p) => p.WeeklyLimit.HasValue ? p : ResolveBudget(p, [g]);
    internal static int RaceMinutes(SchedulePreferences p) => p.WeeklyLimit!.Value - p.CrossTraining.Sum(s => s.Minutes);
    internal static List<int> RaceDays(SchedulePreferences p) =>
        p.GetAvailableDayIndices().Where(i => !p.CrossTraining.Any(s => s.Day == i)).ToList();
    internal static int Slots(Goal g, SchedulePreferences p) =>
        Math.Min(g.UsualSessions!.Value, Math.Min(RaceDays(p).Count, p.MaxSessionsPerWeek - p.CrossTraining.Count));
    /// <summary>Sessions the race sport can grow into during the build (the usual count rises towards the distance's target).</summary>
    internal static int PotentialSlots(Goal g, SchedulePreferences p) =>
        Math.Max(0, Math.Min(Math.Max(g.UsualSessions ?? 1, PlanPhases.TargetFrequency(g)), Math.Min(RaceDays(p).Count, p.MaxSessionsPerWeek - p.CrossTraining.Count)));
    internal static int Gap(int a, int b) => Math.Min(Math.Abs(a - b), 7 - Math.Abs(a - b));
    internal static int EventDay(Goal g) => (g.EventDate.Date - RaceCalendar.Monday(g.EventDate)).Days;
    /// <summary>Fixed sessions as they look in the specific build (one hard session kept, conflicts removed).</summary>
    internal static SchedulePreferences BuildLevel(SchedulePreferences p) => p.WithCross(CrossSchedule.Typical(p, TrainingPhase.Build));

    // A reserved session never shares the long, club or race day; a hard one also needs a buffer day around them.
    internal static bool Fits(CrossTrainingSlot s, SchedulePreferences p, int eventDay) =>
        !(s.Day == p.PreferredLongRunDay || s.Day == p.ClubTrainingDay || s.Day == eventDay ||
          s.IsHard && (Gap(s.Day, eventDay) <= 1 || Gap(s.Day, p.PreferredLongRunDay) <= 1 ||
          p.ClubTrainingDay is int c && p.ClubTrainingType is (WorkoutType.Tempo or WorkoutType.Intervals or WorkoutType.Long) && Gap(s.Day, c) <= 1 ||
          p.CrossTraining.Any(other => other.IsHard && other.Day != s.Day && Gap(other.Day, s.Day) <= 1)));

    // Adds recurring Strava sessions. Prefers placements that fit cleanly (may move the long day once);
    // otherwise keeps the session anyway when it does not share the long or club day, because the calendar thins it later.
    public static RoutinePlacement PlaceRoutines(SchedulePreferences p, IReadOnlyList<HistoryRoutine> routines, IReadOnlyCollection<Goal> goals)
    {
        var eventDays = goals.Select(EventDay).Distinct().ToArray();
        bool Clean() => p.CrossTraining.All(s => eventDays.All(e => Fits(s, p, e))) &&
            goals.All(g => g.UsualSessions is not int usual || Slots(g, p) >= Math.Min(usual, 3));
        bool Loose() => p.CrossTraining.All(s => s.Day != p.PreferredLongRunDay && s.Day != p.ClubTrainingDay) && RaceDays(p).Count >= 2;
        List<HistoryRoutine> added = [], skipped = [];
        int? movedFrom = null;
        foreach (var r in routines.OrderByDescending(r => r.Weeks).ThenBy(r => r.Slot.Effort))
        {
            if (p.CrossTraining.Any(s => s.Day == r.Slot.Day)) { skipped.Add(r); continue; }
            p.CrossTraining.Add(r.Slot);
            if (Clean()) { added.Add(r); continue; }
            var original = p.PreferredLongRunDay;
            if (movedFrom == null && p.ClubTrainingType != WorkoutType.Long)
                foreach (var day in new[] { 6, 5, 0, 1, 2, 3, 4 }.Where(d => d != original && p.AvailableDays[d] &&
                    d != p.ClubTrainingDay && p.CrossTraining.All(s => s.Day != d)))
                {
                    p.PreferredLongRunDay = day;
                    if (Clean()) { movedFrom = original; break; }
                }
            if (movedFrom == original && p.PreferredLongRunDay != original) { added.Add(r); continue; }
            p.PreferredLongRunDay = original;
            if (Loose()) { added.Add(r); continue; }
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

    // The most the calendar can use: fixed sessions plus each race sport's specific-block volume — the larger of
    // usual load +65 %, what the distance typically needs, and the peak long session plus the other sessions of the week.
    public static int? SuggestedBudget(SchedulePreferences p, IEnumerable<Goal> goals)
    {
        var timed = goals.Where(g => g.WeeklyMinutes.HasValue).ToList();
        if (timed.Count == 0) return null;
        double PeakWeek(Goal g)
        {
            bool run = g.SportType == SportType.Run;
            double pace = LongRunLadder.Pace(g, g.TargetTime, p.RunReference);
            double peakLong = run ? LongRunLadder.Peak(g, pace) * pace / 60 : LongRunLadder.Peak(g, pace);
            return peakLong + (PlanPhases.TargetFrequency(g) - 1) * (run ? 70 : 110);
        }
        var growth = timed.GroupBy(g => g.SportType).Sum(s => s.Max(g =>
            Math.Max(Math.Max(g.WeeklyMinutes!.Value * 1.65, PlanPhases.DistanceMinutes(g)), PeakWeek(g))));
        var total = Math.Max(p.CrossTraining.Sum(s => s.Minutes) + growth, timed.Max(g => g.TargetTime?.TotalMinutes ?? 0));
        return Math.Clamp((int)Math.Ceiling(total / 15) * 15, 15, 3600);
    }

    internal static bool QualityDay(int i, SchedulePreferences p) =>
        Gap(i, p.PreferredLongRunDay) > 1 && !p.CrossTraining.Any(s => s.IsHard && Gap(i, s.Day) <= 1) &&
        !(p.ClubTrainingDay.HasValue && p.ClubTrainingType is (WorkoutType.Intervals or WorkoutType.Tempo) && i != p.ClubTrainingDay) &&
        (p.ClubTrainingDay != i || p.ClubTrainingType is WorkoutType.Intervals or WorkoutType.Tempo);

    /// <summary>
    /// The finish time the paces are planned for: the satisfied time, unless recent Strava runs show it is far out of
    /// reach for now (then the realistic edge), or a Strava estimate when no time was given.
    /// </summary>
    public static TimeSpan? PlanningTime(Goal g, SchedulePreferences p, DateTime today)
    {
        if (g.SportType != SportType.Run) return g.TargetTime;
        var achievable = Achievable(g, p, today);
        if (g.TargetTime is not TimeSpan target) return achievable?.Current;
        return achievable is { } a && target < a.Best * .95 ? Round(a.Best * .95) : target;
    }

    static TimeSpan Round(TimeSpan t) => TimeSpan.FromMinutes(Math.Round(t.TotalMinutes));

    /// <summary>Today's equivalent from the best recent run and the realistic improvement until race day (≈0.3 %/week, ≤8 %).</summary>
    static (TimeSpan Current, TimeSpan Best)? Achievable(Goal g, SchedulePreferences p, DateTime today)
    {
        if (g.SportType != SportType.Run || p.RunReference is not RunBenchmark best || (today - best.Date).Days > 180) return null;
        var current = TimeSpan.FromSeconds(Math.Round(best.Equivalent(g.TargetDistanceKm)));
        double weeks = Math.Max(0, (g.EventDate.Date - today).Days / 7.0);
        return (current, current * (1 - Math.Min(.08, .003 * weeks)));
    }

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
        if (g.UsualSessions is null || g.WeeklyMinutes is null || g.LongestMinutes is null || g.BaseWeeks is null || p.WeeklyLimit is null)
            return T("Enter your training history first.", "Előbb add meg az edzésmúltadat.");
        var build = BuildLevel(p);
        var timing = PlanPhases.Timing(g, method, today);
        List<string> missing = [];
        if (timing.Status == TimingStatus.Unavailable)
        {
            missing.Add(T($"Needs about {timing.NeededWeeks} weeks ({timing.BuildUpWeeks} weeks of build-up + {timing.SpecificWeeks} weeks of specific training); {timing.WeeksLeft} weeks remain.",
                $"Kb. {timing.NeededWeeks} hét kell hozzá ({timing.BuildUpWeeks} hét felépítés + {timing.SpecificWeeks} hét célzott felkészülés), a versenyig {timing.WeeksLeft} hét van."));
            int regular = TrainingMethodologyInfo.RequiredRegularWeeks(method);
            if (g.BaseWeeks < regular)
                missing.Add(T($"So far you have {g.BaseWeeks} weeks of regular training instead of the {regular} this method builds on.",
                    $"Eddig {g.BaseWeeks} hét rendszeres edzésed van a módszerhez szükséges {regular} helyett."));
        }
        int slots = PotentialSlots(g, build);
        if (slots < sessions)
            missing.Add(T($"At most {slots} sessions per week fit next to your fixed sessions; needs {sessions}.",
                $"A fix edzéseid mellett hetente legfeljebb {slots} alkalom fér el; ehhez {sessions} kell."));
        int projected = (int)Math.Round(g.WeeklyMinutes.Value * (1 + Math.Min(.25, .03 * timing.WeeksLeft)));
        if (projected < minutes)
            missing.Add(T($"From your usual {g.WeeklyMinutes} min/week about {projected} min can be built up; needs {minutes}.",
                $"A szokásos heti {g.WeeklyMinutes} percedből a felkészülés alatt kb. {projected} perc építhető fel; ehhez {minutes} kell."));
        else if (RaceMinutes(build) < minutes)
            missing.Add(T($"Your weekly limit leaves {RaceMinutes(build)} min next to the fixed sessions; needs {minutes}.",
                $"A heti keretből a fix edzések mellett {RaceMinutes(build)} perc marad; ehhez {minutes} kell."));
        if (method == TrainingMethodology.BlockPeriodization && (g.EventDate.Date - today.Date).Days < 56)
            missing.Add(T("The race is less than eight weeks away.", "A versenyig nincs meg a szükséges nyolc hét."));
        if (method != TrainingMethodology.HighVolume && slots >= sessions &&
            !RaceCalendar.SelectDays(RaceDays(build), slots, build).Any(i => QualityDay(i, build)))
            missing.Add(T("No separate quality day fits around the long, club and hard sessions.", "A hosszú, a klub- és az intenzív edzések mellett nem marad külön minőségi nap."));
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
        if (choice is { } chosen && !Enum.IsDefined(chosen))
            return Stop(T("Unknown training method.", "Ismeretlen edzésmódszer."));
        var build = BuildLevel(p);
        var slots = PotentialSlots(g, build);
        var budget = RaceMinutes(build);
        if (slots < 1 || budget < 15)
            return Stop(T("No day or time is left for the race sport next to the fixed sessions. Free at least one day or raise the weekly limit.",
                "A fix edzések mellett nem marad nap vagy idő a versenysportra. Szabadíts fel legalább egy napot, vagy emeld a heti keretet."));

        var warnings = new List<string>();
        var sport = run ? T("runs", "futás") : T("rides", "tekerés");
        int wanted = PlanPhases.TargetFrequency(g);
        if (slots < Math.Min(wanted, 3))
            warnings.Add(T($"Only {slots} {sport} per week fit next to your fixed sessions; {wanted} would be ideal for {g.TargetDistanceKm:g} km. Free a day if you can.",
                $"A fix edzéseid mellett hetente csak {slots} {sport} fér el; {g.TargetDistanceKm:g} km-hez {wanted} lenne ideális. Ha tudsz, szabadíts fel egy napot."));
        if (p.MaxMinutesPerWeek.HasValue && budget < PlanPhases.DistanceMinutes(g) * .75)
            warnings.Add(T($"Your weekly limit leaves {budget} min for {sport}; this distance typically needs about {PlanPhases.DistanceMinutes(g)} min in the specific block. Raise the limit or leave it empty so the planner adapts it to your fitness.",
                $"A heti keretből {budget} perc marad a versenysportra; ehhez a távhoz a célzott szakaszban kb. {PlanPhases.DistanceMinutes(g)} perc a jellemző. Emeld a keretet, vagy hagyd üresen, és a tervező az edzettségedhez igazítja."));
        var (minimum, _) = LongRange(g);
        string? longRunWarning = null;
        var achievable = Achievable(g, p, today);
        var planning = PlanningTime(g, p, today);
        if (g.TargetTime is TimeSpan target && achievable is { } a && p.RunReference is { } best)
        {
            var from = T($"Your best recent run ({best.Km:0.#} km in {TrainingTargets.Time(TimeSpan.FromSeconds(best.Seconds))}) suggests about {TrainingTargets.Time(a.Current)} today",
                $"A legjobb friss futásod ({best.Km:0.#} km, {TrainingTargets.Time(TimeSpan.FromSeconds(best.Seconds))}) alapján ma kb. {TrainingTargets.Time(a.Current)} a reális idő");
            if (planning != target)
                warnings.Add(from + T($"; with good training {TrainingTargets.Time(a.Best)} is within reach by race day. {TrainingTargets.Time(target)} is out of reach for now, so paces are planned for {TrainingTargets.Time(planning!.Value)} — they can be sharpened if training goes well.",
                    $", jó felkészüléssel a versenyig {TrainingTargets.Time(a.Best)} érhető el. A {TrainingTargets.Time(target)} egyelőre túl gyors, ezért a tempókat {TrainingTargets.Time(planning!.Value)} időre tervezem – ha jól mennek az edzések, később gyorsíthatunk."));
            else if (target < a.Best)
                warnings.Add(from + T($". {TrainingTargets.Time(target)} is ambitious: paces are planned for it, so listen to your body and adjust after a few weeks.",
                    $". A {TrainingTargets.Time(target)} ambiciózus: a tempókat erre tervezem, figyeld a tested, és pár hét után igazítunk rajta."));
        }
        if (g.TargetTime is TimeSpan time && g.RecentResultMinutes is int prior && time.TotalMinutes < prior * (days < 42 ? .95 : .8))
            warnings.Add(T("Compared with your recent result at this distance, the time target is very ambitious.",
                "Az azonos távú friss eredményedhez képest nagyon ambiciózus az időcél."));
        if (!g.TargetTime.HasValue && run)
            warnings.Add(T("Add the finish time you would be satisfied with so the paces can be planned for it.",
                "Add meg, milyen idővel lennél elégedett, hogy a tempókat ahhoz tervezhessem."));

        // Without a finish time or a Strava estimate there is no pace to train for: easy, repeatable volume first.
        var recommended = planning is null ? TrainingMethodology.EasyFoundation :
            g.BaseWeeks >= 40 && slots >= 4 && minimum == 0 && Ineligible(g, p, today, TrainingMethodology.Polarized, hu) == null ? TrainingMethodology.Polarized :
            Ineligible(g, p, today, TrainingMethodology.Pyramidal, hu) == null ? TrainingMethodology.Pyramidal : TrainingMethodology.EasyFoundation;
        var selected = choice ?? recommended;
        if (choice.HasValue && Ineligible(g, p, today, selected, hu) is { } whyNot)
        {
            warnings.Add(T($"{TrainingMethodologyInfo.GetDisplayName(selected)} no longer fits ({whyNot}), so the calendar uses {TrainingMethodologyInfo.GetDisplayName(recommended)}.",
                $"A választott {TrainingMethodologyInfo.GetDisplayName(selected, true).ToLowerInvariant()} most nem illik ({whyNot}), ezért a naptár a(z) {TrainingMethodologyInfo.GetDisplayName(recommended, true).ToLowerInvariant()} szerint készül."));
            selected = recommended;
        }
        var timings = Enum.GetValues<TrainingMethodology>().ToDictionary(m => m, m => PlanPhases.Timing(g, m, today));
        if (timings[selected].Status == TimingStatus.Tight)
            warnings.Add(T($"{TrainingMethodologyInfo.GetDisplayName(selected)} ideally needs {timings[selected].NeededWeeks} weeks; {timings[selected].WeeksLeft} remain, so the base phase is shorter.",
                $"Ehhez a módszerhez ideálisan {timings[selected].NeededWeeks} hét kell, {timings[selected].WeeksLeft} hét van: az alapozás rövidebb lesz."));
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
            new MethodComparison(m, Tradeoff(m), Ineligible(g, p, today, m, hu), timings[m])).ToArray();
        var facts = T($"{g.WeeklyMinutes} usual sport min/week, up to {slots} sessions per week, {g.LongestMinutes} min longest and {days / 7} weeks to race day. ",
            $"A szokásos sportági heted {g.WeeklyMinutes} perc, hetente legfeljebb {slots} alkalommal számolhatunk, a leghosszabb edzésed {g.LongestMinutes} perc, a rajtig {days / 7} hét van. ");
        if (selected != recommended) facts += T($"Your choice instead of {TrainingMethodologyInfo.GetDisplayName(recommended)}: ",
            $"Az ajánlott {TrainingMethodologyInfo.GetDisplayName(recommended, true).ToLowerInvariant()} helyett ezt választottad: ");
        else facts += recommended switch
        {
            TrainingMethodology.EasyFoundation => planning is null
                ? T("For a finish goal, prioritize repeatable easy sessions. ", "A teljesítési célhoz legyen első a rendszeresen ismételhető könnyű edzés. ")
                : T("Your current base or schedule leaves little room for a separate quality day. ", "A jelenlegi alapod vagy időbeosztásod kevés teret ad egy külön minőségi napnak. "),
            TrainingMethodology.Polarized => T("Your established base and available days can support a distinct hard stimulus for this shorter event. ", "A tartós alapod és az elérhető napjaid mellett ezen a rövidebb távon elfér egy elkülönített erős inger. "),
            _ => T("For your time goal, practise sustained effort without displacing the long session. ", "Az időcélhoz a hosszú edzés megőrzése mellett gyakorold a tartós erőkifejtést. ")
        };
        var limit = T("Effort-based starting guidelines, not a performance or injury-prevention guarantee.", "Ezek kiindulási javaslatok, nem eredmény- vagy sérülésmentességi garanciák.");
        var why = facts + Tradeoff(selected);
        if (g.ElevationGainMeters > 0) why += T($" Practise pacing on terrain resembling the event's {g.ElevationGainMeters:g} m of climbing.", $" A verseny {g.ElevationGainMeters:g} méteres szintemelkedéséhez hasonló terepen is gyakorold az erőbeosztást.");
        var phases = PlanPhases.For(g, selected, today);
        // The long-run ladder from today's longest run: does it reach the usual rehearsal before the long run shortens?
        double pace = LongRunLadder.Pace(g, planning, p.RunReference);
        double rehearsal = LongRunLadder.Rehearsal(g, pace);
        if (rehearsal > 0)
        {
            double reachable = Math.Min(LongRunLadder.Reachable(g, pace, phases, today, p.PreferredLongRunDay),
                run ? Math.Floor(budget * .6 * 60 / pace * 2) / 2 : budget * .6);
            if (reachable < rehearsal)
                warnings.Add(longRunWarning = run
                    ? T($"The long run can only be built safely to about {reachable:0.#} km; at least {rehearsal:0.#} km is advisable for this distance. The calendar builds as far as is safe; a later race or a shorter distance would suit you better.",
                        $"A hosszú futást csak kb. {reachable:0.#} km-ig lehet biztonságosan felépíteni; ennél a távnál legalább {rehearsal:0.#} km-es próba ajánlott. A naptár a biztonságos maximumig épít; egy későbbi verseny vagy rövidebb táv jobban illene hozzád.")
                    : T($"There is not enough time to build the long ride safely to {rehearsal:0} min (about {reachable:0} min fits). The calendar builds as far as is safe; a later race or a shorter distance would suit you better.",
                        $"A hosszú tekerést nem lehet biztonságosan {rehearsal:0} percig felépíteni (kb. {reachable:0} perc fér bele). A naptár a biztonságos maximumig épít; egy későbbi verseny vagy rövidebb táv jobban illene hozzád."));
        }
        return new(selected, why, limit, alternatives, source)
        {
            Warnings = warnings, Timings = timings.Values.ToArray(), Phases = phases,
            PhasePlan = PlanPhases.Describe(phases, today, hu), PlanningTime = planning, LongRunWarning = longRunWarning
        };
    }
}
