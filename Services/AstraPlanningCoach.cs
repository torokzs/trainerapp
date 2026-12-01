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

    private async Task<(CoachNoteStatus Status, string? Note)> CompleteAsync(string instruction, string input, CancellationToken ct)
    {
        var payload = new
        {
            model = AzureOpenAISettings.AstraDeployment,
            reasoning_effort = "medium",
            max_completion_tokens = 4000,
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
            if (TryReadNote(data.RootElement, out var note)) return (CoachNoteStatus.Available, note);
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

    private static bool TryReadNote(JsonElement result, out string? note)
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
        return !string.IsNullOrWhiteSpace(note) && note.Length <= 4500;
    }

    private static bool IsAstra(string model)
    {
        const string prefix = AzureOpenAISettings.AstraDeployment + "-";
        return model == AzureOpenAISettings.AstraDeployment ||
            (model.StartsWith(prefix, StringComparison.Ordinal) &&
             DateOnly.TryParseExact(model.AsSpan(prefix.Length), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _));
    }
}
