using Microsoft.Extensions.Caching.Memory;
using TrainerApp.Models;

namespace TrainerApp.Services;

// Recent Strava training reduced to aggregates for planning. Kept only in memory, never in the database.
public sealed class StravaHistoryService(StravaService strava, IMemoryCache cache, UserSessionService session)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);
    private static readonly object CacheLock = new();

    public Task<StravaHistory?> GetAsync(CancellationToken ct, IProgress<int>? weeksRead = null) =>
        session.Login is { Active: true } login ? GetAsync(login, ct, weeksRead) : Task.FromResult<StravaHistory?>(null);

    private sealed class HistoryLoad
    {
        public event Action<int>? Advanced;
        private int weeksRead;
        public int WeeksRead => Volatile.Read(ref weeksRead);
        public Lazy<Task<StravaHistory>> Result { get; }
        public HistoryLoad(Func<Action<int>, Task<StravaHistory>> fetch) => Result = new(() => fetch(Report));
        private void Report(int weeks)
        {
            if (weeks <= WeeksRead) return;
            Volatile.Write(ref weeksRead, weeks);
            Advanced?.Invoke(weeks);
        }
    }

    internal async Task<StravaHistory?> GetAsync(StravaLogins.Login login, CancellationToken ct, IProgress<int>? weeksRead = null)
    {
        var key = Key(login);
        ct.ThrowIfCancellationRequested();
        login.Ended.ThrowIfCancellationRequested();
        HistoryLoad load;
        lock (CacheLock)
        {
            load = cache.GetOrCreate(key, entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = Lifetime;
                entry.AddExpirationToken(new Microsoft.Extensions.Primitives.CancellationChangeToken(login.Ended));
                return new HistoryLoad(report => FetchAsync(login, report));
            })!;
        }
        if (weeksRead != null)
        {
            load.Advanced += weeksRead.Report;
            if (load.WeeksRead > 0) weeksRead.Report(load.WeeksRead);
        }
        try { return await load.Result.Value.WaitAsync(ct); }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            lock (CacheLock)
                if (cache.TryGetValue(key, out HistoryLoad? current) && ReferenceEquals(current, load)) cache.Remove(key);
            throw;
        }
        finally { if (weeksRead != null) load.Advanced -= weeksRead.Report; }
    }

    public void Forget(StravaLogins.Login login) => cache.Remove(Key(login));

    private async Task<StravaHistory> FetchAsync(StravaLogins.Login login, Action<int> report)
    {
        var today = DateTime.Today;
        var last = DateOnly.FromDateTime(today);
        var after = last.AddDays(1 - StravaHistory.Days);
        var (activities, truncated) = await strava.ReadHistoryAsync(login, after, login.Ended, oldest =>
            report(Math.Clamp((last.DayNumber - oldest.DayNumber) / 7, 0, StravaHistory.PlanningWeeks - 1)));
        var history = StravaHistory.Build(activities, today, truncated);
        if (!truncated) report(StravaHistory.PlanningWeeks);
        return history;
    }

    private static (string, Guid) Key(StravaLogins.Login login) => ("strava-history", login.Id);
}
