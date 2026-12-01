using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TrainerApp.Data;
using TrainerApp.Models;

namespace TrainerApp.Services;

public sealed record StravaActivitySummary(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("sport_type")] string? Sport,
    [property: JsonPropertyName("start_date")] DateTimeOffset Start,
    [property: JsonPropertyName("distance")] double Meters,
    [property: JsonPropertyName("moving_time")] int Seconds);

public sealed class StravaService(HttpClient http, IOptions<StravaSettings> options,
    IDbContextFactory<AppDbContext> factory, StravaRequestGate gate, StravaLogins logins,
    IDataProtectionProvider protection)
{
    private const string Host = "https://www.strava.com";
    public const int PageSize = 20;
    private readonly StravaSettings settings = options.Value;
    private readonly IDataProtector tokens = protection.CreateProtector("TrainerApp.Strava.OAuthTokens.v1");
    private const string ProtectedPrefix = "dp1:";

    public string GetAuthorizationUrl(string state) =>
        $"{Host}/oauth/authorize?client_id={Uri.EscapeDataString(settings.ClientId)}" +
        $"&redirect_uri={Uri.EscapeDataString(settings.RedirectUri)}&response_type=code" +
        $"&scope=read,activity:read_all&approval_prompt=force&state={Uri.EscapeDataString(state)}";

    public async Task<StravaLogins.Login> SignInAsync(string code, CancellationToken ct)
    {
        using var response = await PostTokenAsync("authorization_code", "code", code, ct);
        RequireSuccess(response);
        var grant = await ReadAsync<Grant>(response, ct);
        if (grant.Athlete is not { Id: > 0 } athlete) throw new StravaException(StravaFailure.Unavailable);
        var mutex = gate.ForAthlete(athlete.Id);
        await mutex.WaitAsync(ct);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var user = await db.Users.SingleOrDefaultAsync(u => u.StravaAthleteId == athlete.Id, ct);
            if (user == null)
            {
                user = new AppUser { StravaAthleteId = athlete.Id };
                db.Users.Add(user);
            }
            ApplyGrant(user, grant);
            // Only the active login needs a display name. No persistent profile copy.
            user.FirstName = user.LastName = "";
            user.ProfileImageUrl = null;
            await db.SaveChangesAsync(ct);
            return logins.Start(user.Id, athlete.Id, $"{athlete.FirstName} {athlete.LastName}".Trim());
        }
        finally { mutex.Release(); }
    }

    public async Task<IReadOnlyList<StravaActivitySummary>> ReadActivitiesAsync(StravaLogins.Login login, int page, CancellationToken ct)
    {
        if (page < 1) throw new ArgumentOutOfRangeException(nameof(page));
        var (rows, _) = await ReadPagesAsync(login, _ => $"{Host}/api/v3/athlete/activities?page={page}&per_page={PageSize}",
            PageSize, 1, row =>
            {
                var activity = row.Deserialize<StravaActivitySummary>();
                if (activity is not { Id: > 0, Seconds: >= 0, Meters: >= 0 } || activity.Start == default)
                    throw new StravaException(StravaFailure.Unavailable);
                return activity;
            }, ct);
        return rows;
    }

    public const int HistoryPageSize = 100, HistoryPages = 10;

    // Recent training facts for planning; titles, ids, routes and streams are dropped while reading.
    // Read newest first (no `after`, which would sort oldest first), so a page cap can only drop the oldest weeks.
    public async Task<(IReadOnlyList<StravaHistoryActivity> Activities, bool Truncated)> ReadHistoryAsync(
        StravaLogins.Login login, DateOnly after, CancellationToken ct, Action<DateOnly>? scannedThrough = null)
    {
        var cutoff = after.ToDateTime(TimeOnly.MinValue);
        long before = DateTimeOffset.UtcNow.AddDays(2).ToUnixTimeSeconds();
        var (rows, full) = await ReadPagesAsync(login,
            page => $"{Host}/api/v3/athlete/activities?before={before}&page={page}&per_page={HistoryPageSize}",
            HistoryPageSize, HistoryPages, ToHistory, ct, read =>
            {
                if (read.Count == 0) return false;
                var oldest = read[^1].LocalStart;
                scannedThrough?.Invoke(DateOnly.FromDateTime(oldest));
                return oldest < cutoff;
            });
        return (rows.Where(r => r.LocalStart >= cutoff).ToList(), full && rows[^1].LocalStart >= cutoff);
    }

    private static StravaHistoryActivity ToHistory(JsonElement row)
    {
        static double? Number(JsonElement row, string name) =>
            row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;
        static string? Text(JsonElement row, string name) =>
            row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var seconds = Number(row, "moving_time");
        var meters = Number(row, "distance");
        if (!row.TryGetProperty("start_date_local", out var start) || start.ValueKind != JsonValueKind.String ||
            !start.TryGetDateTime(out var local) || seconds is not (>= 0d and <= 2_000_000d) || meters is not >= 0d)
            throw new StravaException(StravaFailure.Unavailable);
        // start_date_local carries the athlete's wall-clock time; keep it literally for weekday patterns.
        return new StravaHistoryActivity(Text(row, "sport_type") ?? Text(row, "type") ?? "", DateTime.SpecifyKind(local, DateTimeKind.Unspecified),
            meters.Value, (int)seconds.Value, Number(row, "average_heartrate"), Number(row, "max_heartrate"),
            Number(row, "total_elevation_gain") ?? 0, Number(row, "workout_type") is double type ? (int)type : null,
            Number(row, "athlete_count") is double athletes ? (int)athletes : null);
    }

    private async Task<(List<T> Rows, bool Full)> ReadPagesAsync<T>(StravaLogins.Login login, Func<int, string> url,
        int perPage, int maxPages, Func<JsonElement, T> map, CancellationToken ct, Func<List<T>, bool>? done = null)
    {
        EnsureActive(login);
        gate.CheckReadBudget();
        var mutex = gate.ForAthlete(login.AthleteId);
        await mutex.WaitAsync(ct);
        try
        {
            gate.CheckReadBudget();
            await using var db = await factory.CreateDbContextAsync(ct);
            var user = await FindAccountAsync(db, login, ct);
            await RefreshAsync(db, user, force: false, ct);
            var result = new List<T>();
            bool refreshed = false;
            for (int page = 1; ; )
            {
                EnsureActive(login);
                using var request = new HttpRequestMessage(HttpMethod.Get, url(page));
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Unwrap(user.AccessToken));
                using var response = await SendAsync(request, read: true, ct);
                if (response.StatusCode == HttpStatusCode.Unauthorized && !refreshed)
                {
                    refreshed = true;
                    gate.CheckReadBudget();
                    await RefreshAsync(db, user, force: true, ct);
                    continue;
                }
                RequireSuccess(response);
                var rows = await ReadAsync<JsonElement[]>(response, ct);
                if (rows.Length > perPage) throw new StravaException(StravaFailure.Unavailable);
                foreach (var row in rows)
                {
                    if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("athlete", out var athlete) ||
                        athlete.ValueKind != JsonValueKind.Object || !athlete.TryGetProperty("id", out var id) ||
                        id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out long owner) || owner != login.AthleteId)
                        throw new StravaException(StravaFailure.Unavailable);
                    try { result.Add(map(row)); }
                    catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
                    {
                        throw new StravaException(StravaFailure.Unavailable);
                    }
                }
                EnsureActive(login);
                var reachedCutoff = done?.Invoke(result) == true;
                if (rows.Length < perPage || page == maxPages || reachedCutoff) return (result, rows.Length == perPage);
                page++;
                gate.CheckReadBudget();
            }
        }
        finally { mutex.Release(); }
    }

    public async Task RevokeAndDeleteAsync(StravaLogins.Login login, CancellationToken ct)
    {
        var mutex = gate.ForAthlete(login.AthleteId);
        await mutex.WaitAsync(ct);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var user = await FindAccountAsync(db, login, ct);
            // Legacy databases did not enforce agreement between plan and goal
            // ownership. Never let a foreign-key cascade cross those boundaries.
            if (await db.TrainingPlans.IgnoreQueryFilters().AnyAsync(p => p.UserId != p.Goal.UserId &&
                (p.UserId == user.Id || p.Goal.UserId == user.Id), ct))
                throw new StravaException(StravaFailure.OwnershipConflict);
            try
            {
                await RefreshAsync(db, user, force: false, ct);
                for (int attempt = 0; ; attempt++)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, $"{Host}/oauth/deauthorize")
                    {
                        Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["access_token"] = Unwrap(user.AccessToken) })
                    };
                    using var response = await SendAsync(request, read: false, ct);
                    if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                    {
                        await RefreshAsync(db, user, force: true, ct);
                        continue;
                    }
                    RequireSuccess(response);
                    break;
                }
            }
            catch (StravaException e) when (e.Failure == StravaFailure.Reconnect && user.RefreshToken.Length == 0)
            {
                // Strava confirmed that the refresh grant was already revoked.
            }
            // The POST was explicitly confirmed. Finish locally even if the browser
            // disconnected while Strava was acknowledging revocation.
            await db.Users.Where(u => u.Id == login.UserId && u.StravaAthleteId == login.AthleteId).ExecuteDeleteAsync();
            logins.EndAthlete(login.AthleteId);
        }
        finally { mutex.Release(); }
    }

    private static void EnsureActive(StravaLogins.Login login)
    {
        if (!login.Active) throw new StravaException(StravaFailure.Reconnect);
    }

    private static async Task<AppUser> FindAccountAsync(AppDbContext db, StravaLogins.Login login, CancellationToken ct)
    {
        EnsureActive(login);
        return await db.Users.SingleOrDefaultAsync(u => u.Id == login.UserId && u.StravaAthleteId == login.AthleteId, ct)
            ?? throw new StravaException(StravaFailure.Reconnect);
    }

    private async Task RefreshAsync(AppDbContext db, AppUser user, bool force, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(user.RefreshToken)) throw new StravaException(StravaFailure.Reconnect);
        if (!force && user.TokenExpiresAt > DateTime.UtcNow.AddMinutes(5) && user.AccessToken.Length > 0) return;
        // Once sent, the provider may rotate this grant. Finish reading and saving
        // it even if the viewer navigates away; the HTTP timeout still applies.
        ct.ThrowIfCancellationRequested();
        using var response = await PostTokenAsync("refresh_token", "refresh_token", Unwrap(user.RefreshToken), CancellationToken.None);
        if (!response.IsSuccessStatusCode)
        {
            if ((response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized) &&
                await IsInvalidRefreshGrantAsync(response, CancellationToken.None))
            {
                user.AccessToken = user.RefreshToken = user.FirstName = user.LastName = "";
                user.ProfileImageUrl = null;
                user.TokenExpiresAt = DateTime.UnixEpoch;
                await db.SaveChangesAsync(CancellationToken.None);
                logins.EndAthlete(user.StravaAthleteId);
                throw new StravaException(StravaFailure.Reconnect);
            }
            RequireSuccess(response);
        }
        ApplyGrant(user, await ReadAsync<Grant>(response, CancellationToken.None));
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private static async Task<bool> IsInvalidRefreshGrantAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var error = await ReadAsync<JsonElement>(response, ct);
        if (error.ValueKind != JsonValueKind.Object) return false;
        if (error.TryGetProperty("error", out var code) && code.ToString() == "invalid_grant") return true;
        return error.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array &&
            errors.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.Object &&
                e.TryGetProperty("field", out var field) && field.ToString() == "refresh_token" &&
                e.TryGetProperty("code", out var reason) && reason.ToString() == "invalid");
    }

    private void ApplyGrant(AppUser user, Grant grant)
    {
        if (string.IsNullOrWhiteSpace(grant.Access) || string.IsNullOrWhiteSpace(grant.Refresh) ||
            grant.Expires <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() || grant.Expires > 253402300799)
            throw new StravaException(StravaFailure.Unavailable);
        user.AccessToken = ProtectedPrefix + tokens.Protect(grant.Access);
        user.RefreshToken = ProtectedPrefix + tokens.Protect(grant.Refresh);
        user.TokenExpiresAt = DateTimeOffset.FromUnixTimeSeconds(grant.Expires).UtcDateTime;
    }

    private string Unwrap(string token)
    {
        // Existing installations stored plaintext grants. Reconnect or refresh
        // rewrites them without requiring an export or logging their contents.
        if (!token.StartsWith(ProtectedPrefix, StringComparison.Ordinal)) return token;
        try { return tokens.Unprotect(token[ProtectedPrefix.Length..]); }
        catch (CryptographicException) { throw new StravaException(StravaFailure.Reconnect); }
    }

    private async Task<HttpResponseMessage> PostTokenAsync(string grant, string key, string value, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Host}/oauth/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = settings.ClientId, ["client_secret"] = settings.ClientSecret,
                ["grant_type"] = grant, [key] = value
            })
        };
        return await SendAsync(request, read: false, ct);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, bool read, CancellationToken ct)
    {
        if (!read) gate.CheckOAuthBudget();
        try
        {
            var response = await http.SendAsync(request, ct);
            try { gate.Observe(response, read); }
            catch { response.Dispose(); throw; }
            return response;
        }
        catch (HttpRequestException) { throw new StravaException(StravaFailure.Unavailable); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new StravaException(StravaFailure.Unavailable); }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        try { return await response.Content.ReadFromJsonAsync<T>(ct) ?? throw new StravaException(StravaFailure.Unavailable); }
        catch (JsonException) { throw new StravaException(StravaFailure.Unavailable); }
    }

    private static void RequireSuccess(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
            throw new StravaException(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => StravaFailure.Reconnect,
                HttpStatusCode.Forbidden => StravaFailure.Permission,
                _ => StravaFailure.Unavailable
            });
    }

    private sealed record Grant([property: JsonPropertyName("access_token")] string? Access,
        [property: JsonPropertyName("refresh_token")] string? Refresh,
        [property: JsonPropertyName("expires_at")] long Expires, Athlete? Athlete);
    private sealed record Athlete(long Id, string? FirstName, string? LastName);
}
