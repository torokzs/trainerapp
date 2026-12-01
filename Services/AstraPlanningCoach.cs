using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using TrainerApp.Models;

namespace TrainerApp.Services;

public sealed class AstraPlanningCoach(HttpClient http, IOptions<AzureOpenAISettings> settings, ILogger<AstraPlanningCoach> logger)
{
    public bool IsConfigured => settings.Value.IsConfigured;

    internal async Task<(CoachNoteStatus Status, string? Note)> ExplainAsync(Goal goal, IReadOnlyList<Goal> selected,
        SchedulePreferences prefs, TrainingMethodology method, DateTime today, bool hu,
        IEnumerable<Workout> eventCalendar, IEnumerable<Workout> jointCalendar, StravaHistory? strava = null, string? phasePlan = null, IReadOnlyList<string>? warnings = null,
        DateTime? calendarStart = null, CancellationToken ct = default)
    {
        if (!IsConfigured) return (CoachNoteStatus.Unconfigured, null);
        var from = calendarStart?.Date ?? today;
        var firstMonday = RaceCalendar.Monday(from);
        var end = goal.EventDate.Date;
        var rows = eventCalendar.Where(w => w.ScheduledDate >= from && w.ScheduledDate <= end)
            .OrderBy(w => w.ScheduledDate).ToLookup(w => RaceCalendar.Monday(w.ScheduledDate));
        var jointWeeks = jointCalendar.Where(w => w.ScheduledDate >= from && w.ScheduledDate <= end)
            .ToLookup(w => RaceCalendar.Monday(w.ScheduledDate));
        var weekCount = (RaceCalendar.Monday(end) - firstMonday).Days / 7 + 1;
        var past = rows.SelectMany(w => w).Where(w => w.ScheduledDate.Date < today && w.WorkoutType is not (WorkoutType.Rest or WorkoutType.Race)).ToList();
        // An allowlist, not entity serialization: even manual workouts may contain identifying free text.
        var history = selected.GroupBy(g => g.SportType).Select(group =>
        {
            var g = group.Key == goal.SportType ? goal : group.OrderBy(g => g.EventDate).ThenBy(g => g.Id).First();
            return (object)new { sport = g.SportType.ToString(), usualWeeklyMinutes = g.WeeklyMinutes,
                usualWeeklySessions = g.UsualSessions, regularTrainingWeeks = g.BaseWeeks,
                longestRecentMinutes = g.LongestMinutes, longestRecentKm = g.LongestKm };
        }).ToList();
        if (history.Count == 1 && prefs.OtherSportMinutesPerWeek is >= 0 and <= 3600)
            history.Add(new { sport = (goal.SportType == SportType.Run ? SportType.Ride : SportType.Run).ToString(),
                usualWeeklyMinutes = prefs.OtherSportMinutesPerWeek });
        // Planner texts name the athlete's events; event names are free text and never leave the app.
        var names = selected.Append(goal).Select(g => g.Name).Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct().OrderByDescending(n => n.Length).ToArray();
        string Redact(string text) => names.Aggregate(text, (t, name) => t.Replace(name, "[event]"));
        var profile = new
        {
            sport = goal.SportType.ToString(),
            race = new { distanceKm = goal.TargetDistanceKm, targetMinutes = goal.TargetTime?.TotalMinutes,
                elevationGainMeters = goal.ElevationGainMeters is double elevation && double.IsFinite(elevation) && elevation >= 0 ? (double?)elevation : null,
                daysToRace = (goal.EventDate.Date - today).Days,
                recentSameDistanceResultMinutes = goal.RecentResultMinutes },
            athleteEnteredHistoryBySport = history,
            stravaHistoryLast90Days = StravaAggregates(strava),
            futureWeeklyLimitsForAllSports = new { minutes = prefs.WeeklyLimit, automaticMinutes = !prefs.MaxMinutesPerWeek.HasValue, sessions = prefs.MaxSessionsPerWeek },
            confirmedWeeklyOtherTraining = prefs.CrossTraining.Select(s =>
                new { dayMondayIsOne = s.Day + 1, sport = s.Sport.ToString(), minutes = s.Minutes, selfRatedEffort = s.Effort }),
            selectedMethod = method.ToString(),
            datedPhases = phasePlan is null ? null : Redact(phasePlan),
            plannerWarnings = (warnings ?? []).Select(Redact).ToArray(),
            diaryProgress = new { currentWeek = (RaceCalendar.Monday(today) - firstMonday).Days / 7 + 1,
                scheduledTrainingSessionsBeforeToday = past.Count, markedCompleteBeforeToday = past.Count(w => w.IsCompleted) },
            scheduledWeeksForThisEvent = Enumerable.Range(0, weekCount).Select(n =>
            {
                var week = firstMonday.AddDays(n * 7);
                var sessions = rows[week];
                return new { week = n + 1, partialForThisEvent = week < from || week.AddDays(6) > end,
                    trainingMinutesForThisEvent = sessions.Where(w => w.WorkoutType is not (WorkoutType.Rest or WorkoutType.Race)).Sum(w => w.TargetDurationMinutes),
                    jointCalendarBySport = jointWeeks[week].GroupBy(w => w.SportType).Select(group => new {
                        sport = group.Key.ToString(),
                        trainingMinutesExcludingRaces = group.Where(w => w.WorkoutType is not (WorkoutType.Rest or WorkoutType.Race)).Sum(w => w.TargetDurationMinutes),
                        raceCount = group.Count(w => w.WorkoutType == WorkoutType.Race) }),
                    sessionsForThisEvent = sessions.Select(w => new { dayMondayIsOne = (w.ScheduledDate.Date - week).Days + 1,
                        kind = w.WorkoutType.ToString(), phase = w.Phase.ToString(), plannedMinutes = w.TargetDurationMinutes }) };
            })
        };
        var instruction = $"""
            Write directly to the athlete in {(hu ? "Hungarian" : "English")}. Give a detailed but readable explanation in four distinct
            plain-text paragraphs, separated by blank lines, about 220–350 words total. No markdown, generic encouragement or diagnosis.
            First: where you stand now. Distinguish the athlete-confirmed starting base from recent Strava evidence and diaryProgress.
            State the current plan week and what is marked complete when relevant. Unmarked sessions are not proof of inactivity.
            Second: explain the selected method, the goal it serves for this athlete and one real benefit and tradeoff.
            Contrast their confirmed sport-specific baseline with their shared future weekly time limit; a limit is not a training target.
            When stravaHistoryLast90Days is present, it is aggregated from the athlete's own Strava activities (weeksAgo 0 is the
            current, partial week). Compare recent sport-specific weekly minutes and the longest effort to comparable scheduled
            weeks. Do not present an incomplete week's total as a full week or calculate a percentage from a missing or zero baseline.
            Use its sport mix and intensity split; account for recurring other training such as Pilates or basketball by its
            intensity: easy sessions support recovery and mobility, hard ones add fatigue and need space around key sessions.
            Historical routines are not bookings. Only confirmedWeeklyOtherTraining reserves time in the future;
            never subtract or recommend a historical routine that the athlete left out of the weekly schedule.
            Where more than one sport is reported, distinguish their usual split from the actual planned minutes by sport.
            When confirmed other training occurs, explain its time and recovery implications using its effort rating;
            those separate reservations are not running/cycling minutes.
            Third: explain how load changes in at least two actual numbered weeks, citing trainingMinutesForThisEvent or a key
            session. Separate full weeks from partial weeks; explain the peak, recovery or taper only if they exist in these weeks.
            Fourth: relate the next scheduled key session and its surrounding easier days to the athlete's goal and known constraints.
            A partial or empty week is not proof of inadequate training. Race duration may be unknown and is excluded from training totals.
            Describe only the supplied calendar for this event. Do not prescribe or alter sessions, infer measurements, or promise outcomes.
            datedPhases lists the phases from today to race day; when the race is far away, explain that the early months build the base
            and the race-specific preparation starts later. plannerWarnings are facts the athlete must act on (for example fixed sessions
            that thin out on given dates); mention the most important one in plain words without repeating the full list.
            """;
        return await CompleteAsync(instruction, JsonSerializer.Serialize(profile), ct);
    }

    // Statistical summaries only: no names, ids, dates, routes, coordinates or heart-rate values.
    internal static object? StravaAggregates(StravaHistory? h)
    {
        h = h?.RecentForCoach;
        if (h is not { Activities: > 0 }) return null;
        object? Discipline(DisciplineHistory d) => d.Sessions == 0 ? null : new
        {
            sessions90Days = d.Sessions,
            minutesPerWeekLast4Weeks = d.MinutesPerWeek,
            kmPerWeekLast4Weeks = d.KmPerWeek,
            sessionsPerWeekLast4Weeks = d.SessionsPerWeek,
            averageMinutesPerWeek13Weeks = d.AverageWeeklyMinutes,
            longestSessionMinutesLast6Weeks = d.LongestMinutes,
            longestSessionKmLast6Weeks = d.LongestKm,
            consecutiveRegularWeeks = d.RegularWeeks,
            averagePaceSecondsPerKm = d.PaceSecondsPerKm,
            averageSpeedKmh = d.SpeedKmh,
            intensityPercent = new { easy = d.EasyPercent, moderate = d.ModeratePercent, hard = d.HardPercent },
            last4VsPrevious4WeeksPercent = d.TrendPercent
        };
        var last = h.Weeks.Count - 1;
        return new
        {
            activityCount = h.Activities,
            olderActivitiesOmitted = h.Truncated,
            intensityFromHeartRate = h.HeartRate,
            run = Discipline(h.Run),
            ride = Discipline(h.Ride),
            otherTrainingMinutesPerWeekLast4Weeks = h.OtherMinutesPerWeek,
            sportMix = h.Mix.Select(m => new { sport = m.Sport?.ToString() ?? m.Cross?.ToString(), sessions = m.Sessions,
                minutes = m.Minutes, percentOfTime = m.Percent }),
            weeklyMinutes = h.Weeks.Select((w, i) => new { weeksAgo = last - i, run = w.RunMinutes, ride = w.RideMinutes,
                other = w.OtherMinutes, sessions = w.Sessions }),
            recurringOtherTraining = h.Routines.Select(r => new { dayMondayIsOne = r.Slot.Day + 1, sport = r.Slot.Sport.ToString(),
                typicalMinutes = r.Slot.Minutes, effort = r.Slot.Effort, intensity = r.Intensity.ToString(), weeksSeenOf8 = r.Weeks })
        };
    }
    internal sealed record PlanReview(PlanOverrides Overrides, string Summary);

    /// <summary>
    /// The AI coach reviews the calculated calendar like an experienced endurance coach and may adjust, week by week,
    /// the long-run distance and the quality session. The calendar clips every change to its safety limits.
    /// Returns null when the AI is unavailable or its answer is unusable; the calculated calendar then stays.
    /// </summary>
    internal async Task<PlanReview?> ReviewAsync(IReadOnlyList<Goal> selected, SchedulePreferences prefs, DateTime today, bool hu,
        CalendarDraft draft, StravaHistory? strava = null, CancellationToken ct = default)
    {
        if (!IsConfigured || selected.Count == 0) return null;
        prefs = RaceAdvisor.ResolveBudget(prefs, selected);
        var events = selected.OrderBy(g => g.EventDate).ThenBy(g => g.Id).ToList();
        var methods = new Dictionary<int, TrainingMethodology>();
        var paces = new Dictionary<int, double>();
        foreach (var g in events)
        {
            var decision = RaceAdvisor.Choose(g, prefs, today, hu);
            if (decision.Method is not { } method) return null;
            methods[g.Id] = method;
            paces[g.Id] = LongRunLadder.Pace(g, decision.PlanningTime, prefs.RunReference);
        }
        var phases = RaceCalendar.Phases(events.Select(g => (g, methods[g.Id])).ToList(), today);
        var names = events.Select(g => g.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().OrderByDescending(n => n.Length).ToArray();
        string Redact(string text) => names.Aggregate(text, (t, name) => t.Replace(name, "[event]"));
        int Index(int goalId) => events.FindIndex(g => g.Id == goalId) + 1;
        var first = RaceCalendar.Monday(today);
        var weekCount = (RaceCalendar.Monday(events[^1].EventDate) - first).Days / 7 + 1;
        var rows = draft.Workouts.SelectMany(kv => kv.Value.Select(w => (Goal: kv.Key, Workout: w)))
            .ToLookup(r => r.Workout.WeekNumber);
        var profile = new
        {
            today = new { weekday = ((int)today.DayOfWeek + 6) % 7 + 1 },
            events = events.Select(g => new
            {
                @event = Index(g.Id), sport = g.SportType.ToString(), distanceKm = g.TargetDistanceKm,
                satisfiedFinishMinutes = g.TargetTime?.TotalMinutes, delightedFinishMinutes = g.StretchTime?.TotalMinutes,
                raceWeek = (RaceCalendar.Monday(g.EventDate) - first).Days / 7 + 1, daysToRace = (g.EventDate.Date - today).Days,
                method = methods[g.Id].ToString(),
                longRunPaceSecondsPerKm = g.SportType == SportType.Run ? Math.Round(paces[g.Id]) : (double?)null,
                athleteBase = new { usualWeeklyMinutes = g.WeeklyMinutes, usualWeeklySessions = g.UsualSessions,
                    regularTrainingWeeks = g.BaseWeeks, longestRecentMinutes = g.LongestMinutes, longestRecentKm = g.LongestKm },
                phases = phases.First(p => p.Goal.Id == g.Id).Spans(today).Select(s => new {
                    phase = s.Phase.ToString(), fromWeek = (RaceCalendar.Monday(s.From) - first).Days / 7 + 1,
                    toWeek = (RaceCalendar.Monday(s.To) - first).Days / 7 + 1 })
            }),
            stravaHistory = StravaAggregates(strava),
            weeklyLimitAllSports = new { minutes = prefs.WeeklyLimit, sessions = prefs.MaxSessionsPerWeek },
            plannerWarnings = draft.Warnings.Select(Redact).ToArray(),
            weeks = Enumerable.Range(1, weekCount).Select(n => new
            {
                week = n,
                cutbackWeek = n % 4 == 0,
                fixedOtherSessions = CrossSchedule.Week(first.AddDays((n - 1) * 7), prefs, phases)
                    .Select(s => new { dayMondayIsOne = s.Day + 1, sport = s.Sport.ToString(), minutes = s.Minutes, effort = s.Effort }),
                sessions = rows[n].OrderBy(r => r.Workout.ScheduledDate).Select(r => new
                {
                    @event = Index(r.Goal), dayMondayIsOne = r.Workout.DayOfWeek + 1, sport = r.Workout.SportType.ToString(),
                    kind = r.Workout.WorkoutType.ToString(), minutes = r.Workout.TargetDurationMinutes,
                    km = r.Workout.TargetDistanceKm is double km ? Math.Round(km, 1) : (double?)null
                })
            })
        };
        var instruction = $$"""
            You are an elite endurance coach (marathon, half marathon, 10K and road cycling) reviewing a calculated weekly
            training calendar for one amateur athlete. Use current best practice (Pfitzinger, Daniels, Hanson, Seiler's
            polarized and pyramidal models, Friel for cycling) and the athlete's own data: the event, the satisfied and
            delighted finish times, the athlete-entered base and the Strava aggregates (weeksAgo 0 is the current, partial week).
            Judge the plan as a whole, then decide, week by week, only two things:
            1) longKm: the long run of a running event (whole or half kilometres).
               Marathon: build gradually from the athlete's recent longest run; include several runs of 21 km or more and
               one or two runs of 30-32 km, the last of them 3-5 weeks before race day; three-week taper.
               Half marathon: long runs up to 18-21 km; two-week taper. Every fourth week (cutbackWeek) about 70 %.
               Never more than 3 km above the longest run so far; never longer in cutback or taper weeks.
            2) quality: "Tempo" (comfortably hard, threshold), "Intervals" (VO2max repetitions) or "None" for that event's
               week. Pyramidal and threshold methods: a tempo session most build and peak weeks; polarized: intervals;
               easy-foundation and high-volume: mostly none. No quality in cutback weeks, in the last 4 days before a race or
               next to hard fixed sessions (e.g. basketball with effort 7+ is a hard day). Cycling events may use "Tempo" for
               tempo rides.
            Fixed other sessions (basketball, Pilates…) are confirmed bookings; they already thin out near the race.
            Count their real strain: a 100-minute basketball game at high effort is close to a hard long run.
            Return ONLY a JSON object, no markdown:
            {"changes":[{"event":1,"week":9,"longKm":24},{"event":1,"week":11,"quality":"Tempo"}],"summary":"..."}
            List only weeks you change (at most 40 entries); an empty changes array means the calendar is already right.
            Each entry has event and week, plus longKm and/or quality. The example values are not advice.
            summary: 2-4 plain sentences in {{(hu ? "Hungarian" : "English")}}, addressed to the athlete, saying what you
            checked and what you changed and why (e.g. which weeks got longer runs or tempo work). No markdown, no promises.
            """;
        var (status, text) = await CompleteAsync(instruction, JsonSerializer.Serialize(profile), ct, "medium", 12000, 8000);
        if (status != CoachNoteStatus.Available) return null;
        var review = ReadReview(text!, events, weekCount);
        if (review == null) logger.LogWarning("AI plan review returned an unusable answer; the calculated calendar stays");
        return review;
    }

    internal static PlanReview? ReadReview(string text, IReadOnlyList<Goal> events, int weekCount)
    {
        text = text.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            text = text.Trim('`').Trim();
            if (text.StartsWith("json", StringComparison.OrdinalIgnoreCase)) text = text[4..];
        }
        try
        {
            using var json = JsonDocument.Parse(text);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("changes", out var changes) ||
                changes.ValueKind != JsonValueKind.Array || changes.GetArrayLength() > 60 ||
                !root.TryGetProperty("summary", out var summaryElement) || summaryElement.ValueKind != JsonValueKind.String) return null;
            var summary = summaryElement.GetString()!.Trim();
            if (summary.Length is 0 or > 1200) return null;
            var overrides = new PlanOverrides();
            foreach (var item in changes.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !Number(item, "event", out var index) || !Number(item, "week", out var week) ||
                    index < 1 || index > events.Count || week < 1 || week > weekCount) return null;
                var goal = events[index - 1];
                if (item.TryGetProperty("longKm", out var km) && km.ValueKind != JsonValueKind.Null)
                {
                    if (km.ValueKind != JsonValueKind.Number || !km.TryGetDouble(out var value) || !double.IsFinite(value) ||
                        value is < 3 or > 45 || goal.SportType != SportType.Run) return null;
                    overrides.LongKm[(goal.Id, week)] = value;
                }
                if (item.TryGetProperty("quality", out var quality) && quality.ValueKind != JsonValueKind.Null)
                {
                    if (quality.ValueKind != JsonValueKind.String) return null;
                    overrides.Quality[(goal.Id, week)] = quality.GetString() switch
                    {
                        "Tempo" => WorkoutType.Tempo, "Intervals" => WorkoutType.Intervals, "None" => WorkoutType.Easy,
                        _ => throw new FormatException()
                    };
                }
            }
            return new(overrides, summary);
        }
        catch (JsonException) { return null; }
        catch (FormatException) { return null; }
    }

    internal async Task<IReadOnlyList<CrossTrainingSlot>> RecognizeAsync(IReadOnlyList<CrossTrainingEntry> entries, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsConfigured) throw new PlanInputException("AI is not configured. Use local recognition or enter the sessions manually.");
        if (entries.Count is < 2 or > CrossTrainingPatterns.MaxEntries ||
            entries.Any(e => e == null || !CrossTrainingPatterns.Valid(e, DateTime.Today)) ||
            entries.DistinctBy(e => (e.Date.Date, e.Sport)).Count() != entries.Count)
            throw new PlanInputException("Check the manual entries: use 2–32 distinct sessions from the past eight weeks, 5–480 minutes and an effort from 1 to 10.");
        var candidates = CrossTrainingPatterns.Detect(entries);

        var origin = RaceCalendar.Monday(entries.Min(e => e.Date));
        var samples = entries.OrderBy(e => e.Date).Select(e => new { sport = e.Sport.ToString(),
            week = (RaceCalendar.Monday(e.Date) - origin).Days / 7, day = ((int)e.Date.DayOfWeek + 6) % 7,
            minutes = e.Minutes, effort = e.Effort });
        var prompt = JsonSerializer.Serialize(new { samples,
            candidates = candidates.Select(s => new { day = s.Day, sport = s.Sport.ToString(), minutes = s.Minutes, effort = s.Effort }) });
        const string instruction = """
            Review recurring sessions from an athlete's own entries (Monday=0; effort is self-rated, 1–10).
            Compare the same weekday and sport across distinct weeks; judge whether durations AND effort ratings
            support a repeatable pattern rather than a one-off or a sporadic mix of hard and easy sessions.
            Pick only representative slots from candidates, copying their day, sport, minutes and effort exactly.
            Return ONLY a JSON object {"slots":[{"day":0,"sport":"Pilates","minutes":45,"effort":3}]}.
            The example is not evidence; an empty slots array is valid. Do not prescribe workouts.
            """;
        var (status, text) = await CompleteAsync(instruction, prompt, ct);
        if (status != CoachNoteStatus.Available)
            throw new PlanInputException(status == CoachNoteStatus.Unavailable
                ? "AI is temporarily unavailable. Try again later or use local recognition."
                : "AI could not return a usable result. Use local recognition or enter the sessions manually.");
        return ReadSlots(text!, candidates);
    }

    private static IReadOnlyList<CrossTrainingSlot> ReadSlots(string text, IReadOnlyList<CrossTrainingSlot> candidates)
    {
        var invalid = new PlanInputException("AI returned an invalid or unobserved suggestion. Use local recognition or enter the sessions manually.");
        try
        {
            using var json = JsonDocument.Parse(text);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1 ||
                !root.TryGetProperty("slots", out var slots) || slots.ValueKind != JsonValueKind.Array ||
                slots.GetArrayLength() > candidates.Count) throw invalid;
            var result = new List<CrossTrainingSlot>();
            foreach (var item in slots.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Count() != 4 ||
                    !item.TryGetProperty("sport", out var sport) || sport.ValueKind != JsonValueKind.String ||
                    !Number(item, "day", out var day) || !Number(item, "minutes", out var minutes) ||
                    !Number(item, "effort", out var effort)) throw invalid;
                var matching = candidates.FirstOrDefault(c => c.Day == day && c.Sport.ToString() == sport.GetString() &&
                    c.Minutes == minutes && c.Effort == effort);
                if (matching == null || result.Contains(matching)) throw invalid;
                result.Add(matching);
            }
            return result;
        }
        catch (JsonException) { throw invalid; }
        catch (InvalidOperationException) { throw invalid; }
    }

    private static bool Number(JsonElement item, string key, out int number)
    {
        number = default;
        return item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out number);
    }

    private async Task<(CoachNoteStatus Status, string? Note)> CompleteAsync(string instruction, string input, CancellationToken ct,
        string effort = "medium", int maxTokens = 4000, int maxChars = 4500)
    {
        var payload = new
        {
            model = AzureOpenAISettings.AstraDeployment,
            reasoning_effort = effort,
            max_completion_tokens = maxTokens,
            messages = new[] { new { role = "system", content = instruction },
                new { role = "user", content = input } }
        };

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, AzureOpenAISettings.ChatEndpoint)
                { Content = JsonContent.Create(payload) };
            request.Headers.Add("api-key", settings.Value.ApiKey);
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Astra coach request failed with HTTP {Status}", (int)response.StatusCode);
                return (response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
                    (int)response.StatusCode >= 500 ? CoachNoteStatus.Unavailable : CoachNoteStatus.Error, null);
            }
            using var data = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            if (TryReadNote(data.RootElement, maxChars, out var note)) return (CoachNoteStatus.Available, note);
            logger.LogWarning("Astra coach returned an unexpected model, incomplete completion or invalid note");
        }
        catch (HttpRequestException) { logger.LogWarning("Astra coach connection failed"); return (CoachNoteStatus.Unavailable, null); }
        catch (IOException) { logger.LogWarning("Astra coach response could not be read"); return (CoachNoteStatus.Unavailable, null); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { logger.LogWarning("Astra coach timed out"); return (CoachNoteStatus.Unavailable, null); }
        catch (JsonException) { logger.LogWarning("Invalid Astra coach response"); }
        catch (InvalidOperationException) { logger.LogWarning("Invalid Astra coach response or request configuration"); }
        catch (FormatException) { logger.LogWarning("Invalid Astra coach credential format"); }
        return (CoachNoteStatus.Error, null);
    }

    private static bool TryReadNote(JsonElement result, int maxChars, out string? note)
    {
        note = null;
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("model", out var model) ||
            model.ValueKind != JsonValueKind.String || !IsAstra(model.GetString()!) ||
            !result.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() != 1) return false;
        var choice = choices[0];
        if (choice.ValueKind != JsonValueKind.Object || !choice.TryGetProperty("finish_reason", out var reason) ||
            reason.ValueKind != JsonValueKind.String || !reason.ValueEquals("stop") || !choice.TryGetProperty("message", out var message) ||
            message.ValueKind != JsonValueKind.Object || (message.TryGetProperty("refusal", out var refusal) &&
                refusal.ValueKind != JsonValueKind.Null) || !message.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.String) return false;
        note = content.GetString()?.Trim();
        return !string.IsNullOrWhiteSpace(note) && note.Length <= maxChars;
    }

    private static bool IsAstra(string model)
    {
        const string prefix = AzureOpenAISettings.AstraDeployment + "-";
        return model == AzureOpenAISettings.AstraDeployment ||
            (model.StartsWith(prefix, StringComparison.Ordinal) &&
             DateOnly.TryParseExact(model.AsSpan(prefix.Length), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _));
    }
}
