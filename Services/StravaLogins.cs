using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace TrainerApp.Services;

// This SQLite deployment is single-instance. A restart expires all browser logins,
// but does not touch the athlete's authorization or diary.
public sealed class StravaLogins
{
    private readonly ConcurrentDictionary<Guid, Login> logins = new();
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    public sealed class Login
    {
        private readonly CancellationTokenSource ended = new();
        internal Guid Id { get; } = Guid.NewGuid();
        public int UserId { get; }
        public long AthleteId { get; }
        public string Name { get; }
        public DateTimeOffset ExpiresAt { get; } = DateTimeOffset.UtcNow + Lifetime;
        public CancellationToken Ended => ended.Token;
        public bool Active => !Ended.IsCancellationRequested && DateTimeOffset.UtcNow < ExpiresAt;

        internal Login(int userId, long athleteId, string name) =>
            (UserId, AthleteId, Name) = (userId, athleteId, name);

        internal void StartExpiry(Action expire)
        {
            ended.Token.Register(expire);
            ended.CancelAfter(Lifetime);
        }

        internal void End() => ended.Cancel();

        public ClaimsPrincipal Principal() => new(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, UserId.ToString(CultureInfo.InvariantCulture)),
            new Claim(ClaimTypes.Sid, Id.ToString("N"))
        }, CookieAuthenticationDefaults.AuthenticationScheme));
    }

    internal Login Start(int userId, long athleteId, string name)
    {
        var login = new Login(userId, athleteId, name);
        logins[login.Id] = login;
        login.StartExpiry(() => logins.TryRemove(login.Id, out _));
        return login;
    }

    public Login? Resolve(ClaimsPrincipal principal) =>
        principal.Identity?.IsAuthenticated == true &&
        Guid.TryParseExact(principal.FindFirstValue(ClaimTypes.Sid), "N", out var sid) &&
        logins.TryGetValue(sid, out var login) && login.Active &&
        principal.FindFirstValue(ClaimTypes.NameIdentifier) == login.UserId.ToString(CultureInfo.InvariantCulture)
            ? login : null;

    public void End(ClaimsPrincipal principal) => Resolve(principal)?.End();

    public void EndAthlete(long athleteId)
    {
        foreach (var login in logins.Values.Where(x => x.AthleteId == athleteId))
            login.End();
    }
}
