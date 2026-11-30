using System.Net;

namespace TrainerApp.Services;

public enum StravaFailure { RateLimited, Reconnect, Permission, Unavailable, OwnershipConflict }

public sealed class StravaException(StravaFailure failure, DateTimeOffset? retryAt = null) : Exception
{
    public StravaFailure Failure { get; } = failure;
    public DateTimeOffset? RetryAt { get; } = retryAt;
}

public sealed class StravaRequestGate
{
    // Refresh tokens rotate. Serialize reads, refreshes, exchanges and deletion for
    // the same athlete without retaining a growing dictionary of athlete IDs.
    private readonly SemaphoreSlim[] locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1)).ToArray();
    private readonly object rateLock = new();
    private DateTimeOffset readAfter, oauthAfter;

    internal SemaphoreSlim ForAthlete(long athleteId) => locks[(int)((ulong)athleteId % (uint)locks.Length)];

    internal void CheckReadBudget()
    {
        lock (rateLock)
            if (readAfter > DateTimeOffset.UtcNow)
                throw new StravaException(StravaFailure.RateLimited, readAfter);
    }

    internal void CheckOAuthBudget()
    {
        lock (rateLock)
            if (oauthAfter > DateTimeOffset.UtcNow)
                throw new StravaException(StravaFailure.RateLimited, oauthAfter);
    }

    internal void Observe(HttpResponseMessage response, bool read)
    {
        var now = DateTimeOffset.UtcNow;
        var quarter = DateTimeOffset.FromUnixTimeSeconds((now.ToUnixTimeSeconds() / 900 + 1) * 900);
        var daily = new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
        DateTimeOffset reset = default;
        foreach (var prefix in new[] { "X-RateLimit", "X-ReadRateLimit" })
        {
            if (!TryPair(response, prefix + "-Limit", out var limit) || !TryPair(response, prefix + "-Usage", out var usage)) continue;
            if (usage.Day >= limit.Day) reset = daily;
            else if (usage.Quarter >= limit.Quarter && reset < quarter) reset = quarter;
        }
        bool limited = response.StatusCode == HttpStatusCode.TooManyRequests;
        if (limited)
        {
            var retry = response.Headers.RetryAfter;
            var after = retry?.Date ?? (retry?.Delta is { } delta ? now + delta : quarter);
            if (after > reset) reset = after;
            if (reset <= now) reset = quarter;
        }
        if (reset > now)
        {
            lock (rateLock)
            {
                if (read && reset > readAfter) readAfter = reset;
                if (!read && limited && reset > oauthAfter) oauthAfter = reset;
            }
        }
        if (limited) throw new StravaException(StravaFailure.RateLimited, reset);
    }

    private static bool TryPair(HttpResponseMessage response, string name, out (int Quarter, int Day) pair)
    {
        pair = default;
        if (!response.Headers.TryGetValues(name, out var values)) return false;
        var parts = string.Join(",", values).Split(',');
        if (parts.Length != 2 || !int.TryParse(parts[0], out int a) || !int.TryParse(parts[1], out int b)) return false;
        pair = (a, b);
        return true;
    }
}
