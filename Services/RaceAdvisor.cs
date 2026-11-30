using TrainerApp.Models;

namespace TrainerApp.Services;

public record MethodComparison(TrainingMethodology Method, string Tradeoff);
public record RaceAdvice(TrainingMethodology? Method, string Reason, string Limitation,
    IReadOnlyList<MethodComparison> Alternatives, string Source);

public static class RaceAdvisor
{
    public static RaceAdvice Assess(Goal g, SchedulePreferences prefs, DateTime today, bool hu)
    {
        string T(string en, string magyar) => hu ? magyar : en;
        var run = g.SportType == SportType.Run;
        var source = run && g.TargetDistanceKm >= 30 ? "https://pubmed.ncbi.nlm.nih.gov/39616560/" :
            run ? "https://pubmed.ncbi.nlm.nih.gov/39888556/" : "https://pubmed.ncbi.nlm.nih.gov/36640771/";
        RaceAdvice Stop(string why) => new(null, why, "", [], source);
        var days = (g.EventDate.Date - today.Date).Days;
        if (days <= 0 || days > 730 || g.TargetDistanceKm is < 0.5 or > 500)
            return Stop(T("Choose a future event within two years and check the distance.", "Válassz jövőbeli, két éven belüli versenyt, és ellenőrizd a távot."));
        if (g.UsualSessions is null || g.WeeklyMinutes is null || g.LongestMinutes is null || g.BaseWeeks is null)
            return Stop(T("Enter your usual weekly minutes, sessions, weeks of regular training and longest recent session. A future time budget is not training history.",
                "Add meg a szokásos heti perceket, alkalmakat, a rendszeres edzés heteit és a leghosszabb edzés idejét. A jövőbeni időkeret nem edzésmúlt."));
        if (g.UsualSessions is < 1 or > 14 || g.WeeklyMinutes is < 15 or > 3600 || g.LongestMinutes is < 5 or > 1440 ||
            g.BaseWeeks is < 1 or > 5200 || g.LongestKm is <= 0 || g.RecentResultMinutes is <= 0)
            return Stop(T("A race build needs a recent, regular training base. Check your entries or start with a period of easy, regular training and reassess.",
                "A versenytervhez közelmúltbeli rendszeres edzésalap kell. Ellenőrizd az adatokat, vagy előbb alakíts ki könnyű, rendszeres hetet, majd térj vissza."));
        if (prefs.AvailableDays is not { Length: 7 } || prefs.PreferredLongRunDay is < 0 or > 6 ||
            !prefs.AvailableDays[prefs.PreferredLongRunDay] || prefs.ClubTrainingDay is < 0 or > 6 ||
            (prefs.ClubTrainingDay is int club && (!prefs.AvailableDays[club] ||
                (club == prefs.PreferredLongRunDay && prefs.ClubTrainingType != WorkoutType.Long))) ||
            prefs.MaxSessionsPerWeek is < 1 or > 7 || prefs.MaxMinutesPerWeek is null or < 15 or > 3600)
            return Stop(T("Set the weekly time limit and choose available, compatible long and club days.",
                "Add meg a heti időkeretet; a hosszú és a klubedzés elérhető, egymással összeegyeztethető napra essen."));
        var sessions = Math.Min(Math.Min(prefs.TrainingDaysCount, prefs.MaxSessionsPerWeek), g.UsualSessions.Value);
        if (prefs.ClubTrainingDay.HasValue && prefs.ClubTrainingDay != prefs.PreferredLongRunDay && sessions < 2)
            return Stop(T("There is room for only one session. Remove the club day or adjust your schedule.", "Csak egy alkalom fér bele. Vedd ki a klubnapot, vagy módosíts a beosztáson."));
        var endurance = g.TargetDistanceKm >= (run ? 21 : 100);
        bool farFromDistance = g.LongestKm is double km ? km < g.TargetDistanceKm * 0.5 :
            g.LongestMinutes < (run ? 75 : 90);
        if (endurance && farFromDistance && days < (run && g.TargetDistanceKm >= 40 ? 70 : 42))
            return Stop(T($"Your longest session is {g.LongestMinutes} min and the {g.TargetDistanceKm:g} km event is {days} days away. Choose a shorter distance or a later date; dropping the time goal alone does not close the gap.",
                $"A leghosszabb edzésed {g.LongestMinutes} perc, a {g.TargetDistanceKm:g} km-es versenyig {days} nap van. Válassz rövidebb távot vagy későbbi dátumot; az időcél elhagyása önmagában nem elég."));
        if (g.TargetTime is TimeSpan time && g.RecentResultMinutes is int prior && time.TotalMinutes < prior * (days < 42 ? .95 : .8))
            return Stop(T("Compared with your recent result at this distance, revise the time target or allow more preparation.",
                "Az azonos távú friss eredményedhez képest módosítsd az időcélt, vagy hagyj több felkészülési időt."));
        var method = !g.TargetTime.HasValue || g.BaseWeeks < 8 || sessions < 2 || prefs.MaxMinutesPerWeek < 60 ? TrainingMethodology.EasyFoundation :
            g.BaseWeeks >= 40 && sessions >= 4 && !endurance && prefs.MaxMinutesPerWeek >= 180 ? TrainingMethodology.Polarized : TrainingMethodology.Pyramidal;
        var facts = T($"{g.WeeklyMinutes} usual min/week, {sessions} usable sessions, {g.LongestMinutes} min longest session and {days} days to race day. ",
            $"A szokásos heted {g.WeeklyMinutes} perc, {sessions} alkalommal számolhatunk, a leghosszabb edzésed {g.LongestMinutes} perc, a rajtig {days} nap van. ");
        var why = method switch
        {
            TrainingMethodology.EasyFoundation => run
                ? T("Build time on your feet with easy runs; try planned walk breaks on the long day if useful.", "Könnyű futásokkal növeld a talpon töltött időt; a hosszú napon kipróbálhatod a tervezett sétaszakaszokat.")
                : T("Build comfortable time in the saddle and practise steady effort over the event terrain.", "A kényelmesen nyeregben töltött időt építsd, és gyakorold az egyenletes erőkifejtést a versenyhez hasonló terepen."),
            TrainingMethodology.Polarized => T("Your regular base and available days leave room for a distinct quality session between easy days.", "A rendszeres alapod és az elérhető napjaid mellett egy elkülönített minőségi edzés is elfér a könnyű napok között."),
            _ => run ? T("Keep most minutes easy; practise controlled race effort for the time goal without treating goal pace as current fitness.", "A percek többsége legyen könnyű; az időcélhoz gyakorolj kontrollált versenyerőfeszítést, de a céltempó még nem a jelenlegi edzéstempód.")
                : T("Use mostly easy riding plus controlled, sustained efforts for the time target. Match effort to terrain rather than speed.", "Többnyire könnyű tekerés mellé illessz tartós, kontrollált szakaszokat az időcélhoz. Terepen ne a sebességből ítéld meg az intenzitást.")
        };
        var alternatives = new List<MethodComparison>();
        if (method != TrainingMethodology.EasyFoundation)
            alternatives.Add(new(TrainingMethodology.EasyFoundation, T("Easier to recover from, but offers less practice at your target effort.", "Könnyebben kipihenhető, de kevesebb alkalmat ad a célhoz illő erőkifejtés gyakorlására.")));
        if (method != TrainingMethodology.Pyramidal)
            alternatives.Add(new(TrainingMethodology.Pyramidal, T("Controlled moderate work can build race rhythm; it also takes recovery away from your long session.", "A mérsékelt szakaszok segítik a versenyritmust, de a hosszú edzésed mellett regenerációt igényelnek.")));
        if (method != TrainingMethodology.Polarized)
            alternatives.Add(new(TrainingMethodology.Polarized, T($"A distinct hard stimulus can help, but on a {sessions}-session week it takes a substantial share of your schedule.", $"Az elkülönített intenzív inger hasznos lehet, de a heti {sessions} alkalmad jelentős részét igénybe veszi.")));
        alternatives.Add(new(TrainingMethodology.BlockPeriodization, T("A focused block can rehearse a specific demand, but concentrates fatigue rather than adding training time.", "Egy fókuszált blokk segíthet egy versenyigényt gyakorolni, de sűríti a fáradtságot, nem teremt több edzésidőt.")));
        alternatives.Add(new(TrainingMethodology.Threshold, run
            ? T("Tempo segments rehearse sustained effort. A threshold-heavy week leaves less recovery for your long run.", "A tempós szakaszok segítik a tartós terhelés gyakorlását. Egy küszöbközpontú hét viszont kevesebb regenerációt hagy a hosszú futásodra.")
            : T("Sustained work is specific to a time trial or climb, but riding hard most days is not a substitute for comfortable time in the saddle.", "A tartós erőkifejtés időfutamra vagy emelkedőre hasznos, de a gyakori erős edzés nem helyettesíti a kényelmesen nyeregben töltött időt.")));
        alternatives.Add(new(TrainingMethodology.HighVolume, T($"More easy volume can develop endurance, but only within your {prefs.MaxMinutesPerWeek}-minute budget; more volume is not itself an intensity strategy.",
            $"A több könnyű edzés javíthatja az állóképességet, de csak a heti {prefs.MaxMinutesPerWeek} perces kereteden belül. A mennyiség önmagában nem intenzitási módszer.")));
        if (g.ElevationGainMeters > 0) why += T($" Practise pacing on terrain resembling the event's {g.ElevationGainMeters:g} m of climbing.", $" A verseny {g.ElevationGainMeters:g} méteres szintemelkedéséhez hasonló terepen is gyakorold az erőbeosztást.");
        var limiter = g.TargetTime.HasValue && !g.RecentResultMinutes.HasValue
            ? T("No recent result at this distance: target time is an aspiration, not a predicted finish.", "Friss, azonos távú eredmény nélkül az időcél kívánság, nem célidő-előrejelzés.")
            : T("These are starting guidelines, not a performance or injury-prevention guarantee.", "Ez kiindulási javaslat, nem eredmény- vagy sérülésmentességi garancia.");
        if (endurance && farFromDistance)
            limiter += T(" The event is substantially longer than your recent long session. Reassess after the base phase; consider a later date rather than catching up missed training.",
                " A verseny jóval hosszabb a megszokott hosszú edzésednél. Az alapozás végén értékeld újra a célt; elmaradt edzések pótlása helyett fontolj meg későbbi dátumot.");
        return new(method, facts + why, limiter, alternatives, source);
    }
}
