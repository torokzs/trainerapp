using TrainerApp.Models;

namespace TrainerApp.Services;

/// <summary>Dated phases of one race build: base until the specific block, then build, peak and taper.</summary>
public sealed record RacePhases(Goal Goal, DateTime Begin, DateTime SpecificStart, DateTime PeakStart, DateTime TaperStart, bool Compressed)
{
    public DateTime Race => Goal.EventDate.Date;

    public TrainingPhase At(DateTime date) =>
        date >= TaperStart ? TrainingPhase.Taper : date >= PeakStart ? TrainingPhase.Peak :
        date >= SpecificStart ? TrainingPhase.Build : TrainingPhase.Base;

    public IReadOnlyList<(TrainingPhase Phase, DateTime From, DateTime To)> Spans(DateTime today)
    {
        var bounds = new[] { (TrainingPhase.Base, Begin, SpecificStart), (TrainingPhase.Build, SpecificStart, PeakStart),
            (TrainingPhase.Peak, PeakStart, TaperStart), (TrainingPhase.Taper, TaperStart, Race.AddDays(1)) };
        return bounds.Select(b => (b.Item1, From: b.Item2 < today ? today : b.Item2, b.Item3))
            .Where(b => b.Item3 > b.From).Select(b => (b.Item1, b.From, b.Item3.AddDays(-1))).ToArray();
    }
}

public enum TimingStatus { Ok, Tight, Unavailable }

/// <summary>How long a method needs before this race and when it should ideally start.</summary>
public sealed record MethodTiming(TrainingMethodology Method, int NeededWeeks, int BuildUpWeeks, int SpecificWeeks,
    int WeeksLeft, DateTime OptimalStart, DateTime SpecificStart, TimingStatus Status);

public static class PlanPhases
{
    static bool Run(Goal g) => g.SportType == SportType.Run;

    public static int TargetFrequency(Goal g) => Run(g) ? g.TargetDistanceKm >= 30 ? 4 : 3 : g.TargetDistanceKm >= 100 ? 4 : 3;

    /// <summary>Weekly minutes a well-prepared recreational athlete typically reaches in the specific block
    /// (marathon: 50–60 km a week with a 30+ km long run at around 7 min/km).</summary>
    public static int DistanceMinutes(Goal g) => Run(g)
        ? g.TargetDistanceKm >= 40 ? 420 : g.TargetDistanceKm >= 30 ? 360 : g.TargetDistanceKm >= 21 ? 300 : g.TargetDistanceKm >= 10 ? 240 : 180
        : g.TargetDistanceKm >= 160 ? 420 : g.TargetDistanceKm >= 100 ? 330 : g.TargetDistanceKm >= 70 ? 270 : 200;

    /// <summary>Long session a specific block should start from.</summary>
    public static int EntryLong(Goal g) => Run(g)
        ? g.TargetDistanceKm >= 40 ? 90 : g.TargetDistanceKm >= 30 ? 75 : g.TargetDistanceKm >= 21 ? 60 : g.TargetDistanceKm >= 10 ? 40 : 30
        : g.TargetDistanceKm >= 160 ? 150 : g.TargetDistanceKm >= 100 ? 120 : g.TargetDistanceKm >= 70 ? 90 : 60;

    /// <summary>Longest session during the base phase: enough to stay durable without a race-length build.</summary>
    public static int BaseLongCap(Goal g) => Run(g)
        ? g.TargetDistanceKm >= 40 ? 120 : g.TargetDistanceKm >= 30 ? 100 : g.TargetDistanceKm >= 21 ? 90 : g.TargetDistanceKm >= 10 ? 70 : 50
        : g.TargetDistanceKm >= 160 ? 180 : g.TargetDistanceKm >= 100 ? 150 : g.TargetDistanceKm >= 70 ? 120 : 90;

    public static int SpecificWeeks(Goal g, TrainingMethodology m)
    {
        int weeks = Run(g)
            ? g.TargetDistanceKm >= 40 ? 16 : g.TargetDistanceKm >= 30 ? 14 : g.TargetDistanceKm >= 21 ? 12 : g.TargetDistanceKm >= 10 ? 8 : 6
            : g.TargetDistanceKm >= 160 ? 14 : g.TargetDistanceKm >= 100 ? 12 : g.TargetDistanceKm >= 70 ? 10 : 8;
        double factor = m switch
        {
            TrainingMethodology.EasyFoundation or TrainingMethodology.Threshold => .85,
            TrainingMethodology.HighVolume => 1.15,
            TrainingMethodology.BlockPeriodization => .95,
            _ => 1
        };
        return Math.Max(4, (int)Math.Round(weeks * factor));
    }

    /// <summary>Weeks needed before the specific block: long-session growth at ~5 %/week and the method's regular base.</summary>
    public static int BuildUpWeeks(Goal g, TrainingMethodology m)
    {
        double longest = Math.Max(20, g.LongestMinutes ?? 20);
        int growth = longest >= EntryLong(g) ? 0 : (int)Math.Ceiling(Math.Log(EntryLong(g) / longest) / Math.Log(1.05));
        int regular = Math.Max(0, TrainingMethodologyInfo.RequiredRegularWeeks(m) - (g.BaseWeeks ?? 0));
        return Math.Min(30, Math.Max(growth, regular));
    }

    public static MethodTiming Timing(Goal g, TrainingMethodology m, DateTime today)
    {
        var race = g.EventDate.Date;
        int specific = SpecificWeeks(g, m), buildUp = BuildUpWeeks(g, m), needed = buildUp + specific;
        int left = Math.Max(0, (race - today.Date).Days / 7);
        var status = left >= needed ? TimingStatus.Ok : left >= buildUp + .6 * specific ? TimingStatus.Tight : TimingStatus.Unavailable;
        if (m == TrainingMethodology.EasyFoundation && status == TimingStatus.Unavailable) status = TimingStatus.Tight;
        return new(m, needed, buildUp, specific, left, RaceCalendar.Monday(race.AddDays(-7 * needed)),
            RaceCalendar.Monday(race.AddDays(-7 * specific)), status);
    }

    public static RacePhases For(Goal g, TrainingMethodology m, DateTime begin)
    {
        begin = begin.Date;
        var race = g.EventDate.Date;
        var taper = race.AddDays(-RaceCalendar.TaperDays(g));
        if (taper < begin) taper = begin;
        var specific = RaceCalendar.Monday(race.AddDays(-7 * SpecificWeeks(g, m)));
        // Too close to race day: keep a short base (a fifth of the time) before the specific work starts.
        var floor = begin.AddDays(Math.Ceiling((taper - begin).TotalDays * .2));
        bool compressed = specific < floor;
        if (compressed) specific = floor;
        if (specific > taper) specific = taper;
        var peak = specific.AddDays(Math.Round((taper - specific).TotalDays * .6));
        if (peak > taper) peak = taper;
        return new(g, begin, specific, peak, taper, compressed);
    }

    public static string Name(TrainingPhase phase, bool hu) => phase switch
    {
        TrainingPhase.Base => hu ? "Alapozás" : "Base",
        TrainingPhase.Build => hu ? "Célzott felkészülés" : "Specific build",
        TrainingPhase.Peak => hu ? "Csúcsszakasz" : "Peak",
        _ => hu ? "Frissítés" : "Taper"
    };

    static readonly string[] HuMonths = ["jan.", "febr.", "márc.", "ápr.", "máj.", "jún.", "júl.", "aug.", "szept.", "okt.", "nov.", "dec."];

    public static string Date(DateTime d, bool hu) => hu ? $"{d.Year}. {HuMonths[d.Month - 1]} {d.Day}." : d.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>"from" form of a date: "2027. márc. 3-tól" / "from 3 Mar 2027".</summary>
    public static string From(DateTime d, bool hu)
    {
        if (!hu) return "from " + Date(d, false);
        int day = d.Day;
        string suffix = (day % 10) switch { 3 or 6 or 8 => "tól", 0 => day == 10 ? "től" : "tól", _ => "től" };
        return $"{d.Year}. {HuMonths[d.Month - 1]} {day}-{suffix}";
    }

    public static string Describe(RacePhases p, DateTime today, bool hu)
    {
        string T(string en, string magyar) => hu ? magyar : en;
        today = today.Date;
        int Weeks(DateTime a, DateTime b) => Math.Max(1, (int)Math.Round((b - a).TotalDays / 7));
        var parts = new List<string>();
        if (p.SpecificStart > today.AddDays(6))
            parts.Add(T($"{Weeks(today, p.SpecificStart)} weeks of base building first: easy running, a gradually longer long run and your usual sports",
                $"Először {Weeks(today, p.SpecificStart)} hét alapozás: könnyű futások, fokozatosan hosszabbodó hosszú futás, a megszokott sportjaid mellett"));
        if (p.PeakStart > today && p.PeakStart > p.SpecificStart)
            parts.Add(T($"specific build {From(p.SpecificStart > today ? p.SpecificStart : today, false)} for {Weeks(p.SpecificStart > today ? p.SpecificStart : today, p.PeakStart)} weeks",
                $"{From(p.SpecificStart > today ? p.SpecificStart : today, true)} {Weeks(p.SpecificStart > today ? p.SpecificStart : today, p.PeakStart)} hét célzott felkészülés"));
        if (p.TaperStart > today && p.TaperStart > p.PeakStart)
            parts.Add(T($"peak block {From(p.PeakStart > today ? p.PeakStart : today, false)} with the longest sessions",
                $"{From(p.PeakStart > today ? p.PeakStart : today, true)} csúcsszakasz a leghosszabb edzésekkel"));
        parts.Add(T($"taper {From(p.TaperStart > today ? p.TaperStart : today, false)}", $"{From(p.TaperStart > today ? p.TaperStart : today, true)} frissítés a versenyig"));
        var text = string.Join("; ", parts) + ".";
        return char.ToUpper(text[0]) + text[1..];
    }
}

public enum CrossMode { Full, Biweekly, Paused, Conflict }

/// <summary>
/// Fixed sessions (basketball, pilates…) are never a blocker and always keep their usual length; only how often they
/// happen changes. Base: all of them. Specific build: one hard session weekly, the other hard ones every other week.
/// Peak: one hard session every other week. Taper and the week after a race: hard ones pause, light ones every other week.
/// </summary>
public static class CrossSchedule
{
    static int Gap(int a, int b) => RaceAdvisor.Gap(a, b);

    static bool Conflicts(CrossTrainingSlot s, SchedulePreferences p) => s.Day == p.PreferredLongRunDay || s.Day == p.ClubTrainingDay;

    static bool HardFits(CrossTrainingSlot s, SchedulePreferences p) => !Conflicts(s, p) && Gap(s.Day, p.PreferredLongRunDay) > 1 &&
        !(p.ClubTrainingDay is int c && p.ClubTrainingType is WorkoutType.Tempo or WorkoutType.Intervals && Gap(s.Day, c) <= 1);

    /// <summary>The one hard session kept during the specific build: the one farthest from the long day.</summary>
    public static CrossTrainingSlot? KeptHard(SchedulePreferences p) => p.CrossTraining.Where(s => s.IsHard && HardFits(s, p))
        .OrderByDescending(s => Gap(s.Day, p.PreferredLongRunDay)).ThenByDescending(s => s.Load).ThenBy(s => s.Day).FirstOrDefault();

    static int RequiredDays(TrainingPhase phase, IEnumerable<RacePhases> races) =>
        phase == TrainingPhase.Base ? 2 : races.Any(r => r.Goal.SportType == SportType.Run ? r.Goal.TargetDistanceKm >= 21 : r.Goal.TargetDistanceKm >= 100) ? 3 : 2;

    /// <summary>Representative fixed sessions for a phase, without a specific week's race-day rules.</summary>
    public static List<CrossTrainingSlot> Typical(SchedulePreferences p, TrainingPhase phase)
    {
        var kept = KeptHard(p);
        return p.CrossTraining.Where(s => !Conflicts(s, p)).Select(s => phase switch
        {
            TrainingPhase.Base => s,
            TrainingPhase.Taper => s.IsHard ? null : s,
            _ => s.IsHard && s != kept ? null : s
        }).OfType<CrossTrainingSlot>().ToList();
    }

    // Every-other-week sessions alternate: two biweekly basketball nights never fall into the same week.
    static bool KeepWeek(DateTime monday, CrossTrainingSlot s, SchedulePreferences p)
    {
        int index = p.CrossTraining.Where(x => x.IsHard == s.IsHard).OrderBy(x => x.Day).ToList().IndexOf(s);
        return ((monday - new DateTime(2000, 1, 3)).Days / 7 + Math.Max(0, index)) % 2 == 0;
    }

    /// <summary>Mode of every fixed session in the week starting on <paramref name="monday"/>.</summary>
    public static IReadOnlyList<(CrossTrainingSlot Slot, CrossMode Mode)> Modes(DateTime monday, SchedulePreferences p, IReadOnlyList<RacePhases> races)
    {
        var kept = KeptHard(p);
        var upcoming = races.Where(r => r.Race >= monday).ToArray();
        var phaseNow = TrainingPhase.Base;
        var result = new List<(CrossTrainingSlot Slot, CrossMode Mode)>();
        foreach (var s in p.CrossTraining)
        {
            var date = monday.AddDays(s.Day);
            CrossMode mode;
            if (Conflicts(s, p)) mode = CrossMode.Conflict;
            else if (upcoming.Length == 0) mode = CrossMode.Full;
            else if (races.Any(r => (r.Race - date).Days is 0 or 1)) mode = CrossMode.Paused;
            else
            {
                var phase = races.Any(r => (date - r.Race).Days is >= 1 and <= 7) ? TrainingPhase.Taper : upcoming.Max(r => r.At(date));
                if (phase > phaseNow) phaseNow = phase;
                mode = phase switch
                {
                    TrainingPhase.Base => CrossMode.Full,
                    TrainingPhase.Taper => s.IsHard ? CrossMode.Paused : CrossMode.Biweekly,
                    TrainingPhase.Build => !s.IsHard || s == kept ? CrossMode.Full : CrossMode.Biweekly,
                    _ => !s.IsHard ? CrossMode.Full : s == kept ? CrossMode.Biweekly : CrossMode.Paused
                };
            }
            result.Add((s, mode));
        }
        // Leave enough days for the race sport: drop the heaviest hard sessions first, then the light ones.
        int required = RequiredDays(phaseNow, upcoming);
        bool Active((CrossTrainingSlot Slot, CrossMode Mode) r) => r.Mode == CrossMode.Full || r.Mode == CrossMode.Biweekly && KeepWeek(monday, r.Slot, p);
        int Free()
        {
            int days = p.GetAvailableDayIndices().Count(d => !result.Any(r => r.Slot.Day == d && Active(r)));
            return Math.Min(days, p.MaxSessionsPerWeek - result.Count(Active));
        }
        foreach (var i in Enumerable.Range(0, result.Count).Where(i => Active(result[i]))
                     .OrderByDescending(i => result[i].Slot.IsHard).ThenByDescending(i => result[i].Slot.Load).ToArray())
        {
            if (upcoming.Length == 0 || Free() >= required) break;
            result[i] = (result[i].Slot, CrossMode.Paused);
        }
        return result;
    }

    /// <summary>Fixed sessions that actually happen in the week starting on <paramref name="monday"/>.</summary>
    public static List<CrossTrainingSlot> Week(DateTime monday, SchedulePreferences p, IReadOnlyList<RacePhases> races) =>
        Modes(monday, p, races).Select(x => x.Mode switch
        {
            CrossMode.Full => x.Slot,
            CrossMode.Biweekly when KeepWeek(monday, x.Slot, p) => x.Slot,
            _ => null
        }).OfType<CrossTrainingSlot>().ToList();

    /// <summary>Plain-language, dated description of how each fixed session changes up to the last race.</summary>
    public static List<string> Warnings(SchedulePreferences p, IReadOnlyList<RacePhases> races, DateTime today, bool hu)
    {
        string T(string en, string magyar) => hu ? magyar : en;
        var result = new List<string>();
        if (p.CrossTraining.Count == 0 || races.Count == 0) return result;
        var start = RaceCalendar.Monday(today);
        var end = races.Max(r => r.Race);
        var weeks = new List<(DateTime Monday, IReadOnlyList<(CrossTrainingSlot Slot, CrossMode Mode)> Modes)>();
        for (var mon = start; mon <= end; mon = mon.AddDays(7)) weeks.Add((mon, Modes(mon, p, races)));
        string[] days = hu ? ["hétfő", "kedd", "szerda", "csütörtök", "péntek", "szombat", "vasárnap"]
            : ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"];
        var lines = new List<string>();
        foreach (var slot in p.CrossTraining)
        {
            var label = $"{CrossTrainingPatterns.Name(slot.Sport, hu)} ({days[slot.Day]}, {slot.Minutes} {T("min", "perc")}, {CrossTrainingPatterns.EffortLabel(slot.Effort, hu)})";
            var modes = weeks.Select(w => (w.Monday, Mode: w.Modes.First(m => m.Slot == slot).Mode)).ToList();
            if (modes.All(m => m.Mode == CrossMode.Full)) continue;
            if (modes.Any(m => m.Mode == CrossMode.Conflict))
            {
                lines.Add(label + ": " + (slot.Day == p.PreferredLongRunDay
                    ? T("falls on your long-run day, so it is left out. Move it to another day to keep it.", "a hosszú futás napjára esik, ezért kimarad. Tedd át másik napra, ha meg szeretnéd tartani.")
                    : T("falls on your club day, so it is left out. Move it to another day to keep it.", "a klubedzés napjára esik, ezért kimarad. Tedd át másik napra, ha meg szeretnéd tartani.")));
                continue;
            }
            string Text(CrossMode m) => m switch
            {
                CrossMode.Full => T("as usual", "a megszokott módon"),
                CrossMode.Biweekly => T("every other week, at full length", "kéthetente, teljes hosszban"),
                _ => T("paused", "szünetel")
            };
            var segments = new List<string>();
            CrossMode? previous = null;
            foreach (var (monday, mode) in modes)
            {
                if (mode == previous) continue;
                var date = monday.AddDays(slot.Day) < today ? today : monday.AddDays(slot.Day);
                segments.Add(previous == null ? T($"now {Text(mode)}", $"most {Text(mode)}") : $"{From(date)} {Text(mode)}");
                previous = mode;
            }
            lines.Add(label + ": " + string.Join(" → ", segments) + ".");
        }
        if (lines.Count == 0) return result;
        var hard = p.CrossTraining.Where(s => s.IsHard).ToArray();
        var load = hard.Length == 0 ? "" : T($" Your hard fixed sessions ({hard.Sum(s => s.Minutes)} min/week) are about as tiring as {CrossTrainingPatterns.RunEquivalent(hard.Sum(s => s.Minutes), (int)Math.Round(hard.Average(s => s.Effort)), false)[2..]}.",
            $" A kemény fix edzéseid (heti {hard.Sum(s => s.Minutes)} perc) terhelése {CrossTrainingPatterns.RunEquivalent(hard.Sum(s => s.Minutes), (int)Math.Round(hard.Average(s => s.Effort)), true)}nak felel meg.");
        result.Add(T("Your fixed sessions need to change as the race gets closer — the calendar already plans with this:", "A fix edzéseiden a verseny közeledtével változtatni kell – a naptár már így tervez:") + load);
        result.AddRange(lines);
        return result;

        string From(DateTime d) => PlanPhases.From(d, hu);
    }
}
