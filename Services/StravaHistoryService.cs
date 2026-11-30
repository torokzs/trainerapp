using Microsoft.Extensions.Caching.Memory;
using TrainerApp.Models;

namespace TrainerApp.Services;

// Recent Strava training reduced to aggregates for planning. Kept only in memory, never in the database.
public sealed class StravaHistoryService(StravaService strava, IMemoryCache cache, UserSessionService session)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    public Task<StravaHistory?> GetAsync(CancellationToken ct) =>
        session.Login is { Active: true } login ? GetAsync(login, ct) : Task.FromResult<StravaHistory?>(null);

    internal async Task<StravaHistory?> GetAsync(StravaLogins.Login login, CancellationToken ct)
    {
        var key = Key(login);
        for (int attempt = 0; ; attempt++)
        {
            var load = cache.GetOrCreate(key, entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = Lifetime;
                // Shared by concurrent pages; bound only to the login, not to one page's lifetime.
                return new Lazy<Task<StravaHistory>>(() => FetchAsync(login));
            })!;
            try { return await load.Value.WaitAsync(ct); }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                if (cache.TryGetValue(key, out Lazy<Task<StravaHistory>>? current) && ReferenceEquals(current, load)) cache.Remove(key);
                // Another tab of the same athlete may have logged out while this login is still active.
                if (attempt == 0 && load.Value.IsCanceled && login.Active) continue;
                throw;
            }
        }
    }

    public void Forget(StravaLogins.Login login) => cache.Remove(Key(login));

    private async Task<StravaHistory> FetchAsync(StravaLogins.Login login)
    {
        var today = DateTime.Today;
        var after = new DateTimeOffset(today.AddDays(-StravaHistory.Days - 1), TimeSpan.Zero);
        var (activities, truncated) = await strava.ReadHistoryAsync(login, after, login.Ended);
        return StravaHistory.Build(activities, today, truncated);
    }

    private static (string, int, long) Key(StravaLogins.Login login) => ("strava-history", login.UserId, login.AthleteId);
}
