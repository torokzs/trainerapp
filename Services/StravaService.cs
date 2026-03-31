using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TrainerApp.Data;
using TrainerApp.Models;

namespace TrainerApp.Services;

public class StravaRateLimitInfo
{
    public int ReadUsage15Min { get; set; }
    public int ReadLimit15Min { get; set; } = 100;
    public int ReadUsageDaily { get; set; }
    public int ReadLimitDaily { get; set; } = 1000;
    public int Remaining15Min => ReadLimit15Min - ReadUsage15Min;
    public int RemainingDaily => ReadLimitDaily - ReadUsageDaily;
    public bool IsNearLimit => Remaining15Min <= 5 || RemainingDaily <= 10;

    public DateTime NextResetUtc
    {
        get
        {
            var now = DateTime.UtcNow;
            var mins = now.Minute;
            var nextQuarter = mins < 15 ? 15 : mins < 30 ? 30 : mins < 45 ? 45 : 60;
            return new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc)
                .AddMinutes(nextQuarter);
        }
    }

    public string NextResetLocal => NextResetUtc.ToLocalTime().ToString("HH:mm");
}

public class StravaService
{
    private readonly HttpClient _http;
    private readonly StravaSettings _settings;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<StravaService> _logger;

    private const string BaseUrl = "https://www.strava.com";
    private const string ApiUrl = "https://www.strava.com/api/v3";

    // Track rate limits across calls within this scoped instance
    private readonly StravaRateLimitInfo _rateLimit = new();

    public StravaService(HttpClient http, IOptions<StravaSettings> settings,
        IServiceScopeFactory scopeFactory, ILogger<StravaService> logger)
    {
        _http = http;
        _settings = settings.Value;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public string GetAuthorizationUrl(string? state = null)
    {
        var url = $"{BaseUrl}/oauth/authorize?client_id={_settings.ClientId}" +
               $"&redirect_uri={Uri.EscapeDataString(_settings.RedirectUri)}" +
               "&response_type=code&scope=read,activity:read_all&approval_prompt=force";
        if (!string.IsNullOrEmpty(state))
            url += $"&state={Uri.EscapeDataString(state)}";
        return url;
    }

    public async Task<AppUser?> ExchangeCodeAsync(string code)
    {
        var payload = new Dictionary<string, string>
        {
            ["client_id"] = _settings.ClientId,
            ["client_secret"] = _settings.ClientSecret,
            ["code"] = code,
            ["grant_type"] = "authorization_code"
        };

        var response = await _http.PostAsync($"{BaseUrl}/oauth/token", new FormUrlEncodedContent(payload));
        UpdateRateLimits(response);

        if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
        {
            _logger.LogWarning("Strava rate limit hit during auth. Next reset: {Reset}", _rateLimit.NextResetLocal);
            return new AppUser { Id = -429 };
        }

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("Strava token exchange failed: {Status}", response.StatusCode);
            return null;
        }

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();

        var athleteId = json.GetProperty("athlete").GetProperty("id").GetInt64();
        var firstName = json.GetProperty("athlete").GetProperty("firstname").GetString() ?? "";
        var lastName = json.GetProperty("athlete").GetProperty("lastname").GetString() ?? "";
        var profile = json.GetProperty("athlete").GetProperty("profile").GetString();
        var accessToken = json.GetProperty("access_token").GetString()!;
        var refreshToken = json.GetProperty("refresh_token").GetString()!;
        var expiresAt = DateTimeOffset.FromUnixTimeSeconds(json.GetProperty("expires_at").GetInt64()).UtcDateTime;

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var user = await db.Users.FirstOrDefaultAsync(u => u.StravaAthleteId == athleteId);
        if (user == null)
        {
            user = new AppUser { StravaAthleteId = athleteId };
            db.Users.Add(user);
        }

        user.FirstName = firstName;
        user.LastName = lastName;
        user.ProfileImageUrl = profile;
        user.AccessToken = accessToken;
        user.RefreshToken = refreshToken;
        user.TokenExpiresAt = expiresAt;

        await db.SaveChangesAsync();
        return user;
    }

    private void UpdateRateLimits(HttpResponseMessage response)
    {
        // Read the "non-upload" (read) rate limits — these are the stricter ones for activity fetching
        if (response.Headers.TryGetValues("X-ReadRateLimit-Limit", out var readLimits))
        {
            var parts = string.Join("", readLimits).Split(',');
            if (parts.Length >= 2)
            {
                int.TryParse(parts[0], out var l15); _rateLimit.ReadLimit15Min = l15 > 0 ? l15 : 100;
                int.TryParse(parts[1], out var ld); _rateLimit.ReadLimitDaily = ld > 0 ? ld : 1000;
            }
        }
        if (response.Headers.TryGetValues("X-ReadRateLimit-Usage", out var readUsage))
        {
            var parts = string.Join("", readUsage).Split(',');
            if (parts.Length >= 2)
            {
                int.TryParse(parts[0], out var u15); _rateLimit.ReadUsage15Min = u15;
                int.TryParse(parts[1], out var ud); _rateLimit.ReadUsageDaily = ud;
            }
        }
        // Fallback to overall limits if read-specific headers missing
        else if (response.Headers.TryGetValues("X-RateLimit-Usage", out var overallUsage))
        {
            var parts = string.Join("", overallUsage).Split(',');
            if (parts.Length >= 2)
            {
                int.TryParse(parts[0], out var u15); _rateLimit.ReadUsage15Min = u15;
                int.TryParse(parts[1], out var ud); _rateLimit.ReadUsageDaily = ud;
            }
        }

        _logger.LogDebug("Strava rate: {Used15}/{Limit15} (15min), {UsedDay}/{LimitDay} (daily), remaining: {Rem15} / {RemDay}",
            _rateLimit.ReadUsage15Min, _rateLimit.ReadLimit15Min,
            _rateLimit.ReadUsageDaily, _rateLimit.ReadLimitDaily,
            _rateLimit.Remaining15Min, _rateLimit.RemainingDaily);
    }

    public async Task DeauthorizeAsync(string accessToken)
    {
        try
        {
            var payload = new Dictionary<string, string> { ["access_token"] = accessToken };
            await _http.PostAsync($"{BaseUrl}/oauth/deauthorize", new FormUrlEncodedContent(payload));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Strava deauthorize failed (non-critical)");
        }
    }

    public async Task<bool> RefreshTokenIfNeeded(AppUser user)
    {
        if (user.TokenExpiresAt > DateTime.UtcNow.AddMinutes(5))
            return true;

        var payload = new Dictionary<string, string>
        {
            ["client_id"] = _settings.ClientId,
            ["client_secret"] = _settings.ClientSecret,
            ["refresh_token"] = user.RefreshToken,
            ["grant_type"] = "refresh_token"
        };

        var response = await _http.PostAsync($"{BaseUrl}/oauth/token", new FormUrlEncodedContent(payload));
        UpdateRateLimits(response);
        if (!response.IsSuccessStatusCode) return false;

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        user.AccessToken = json.GetProperty("access_token").GetString()!;
        user.RefreshToken = json.GetProperty("refresh_token").GetString()!;
        user.TokenExpiresAt = DateTimeOffset.FromUnixTimeSeconds(json.GetProperty("expires_at").GetInt64()).UtcDateTime;

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Users.Update(user);
        await db.SaveChangesAsync();

        return true;
    }

    public async Task<List<Activity>> FetchActivitiesAsync(AppUser user, int page = 1, int perPage = 200, long? after = null)
    {
        await RefreshTokenIfNeeded(user);

        var url = $"{ApiUrl}/athlete/activities?page={page}&per_page={perPage}";
        if (after.HasValue)
            url += $"&after={after.Value}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", user.AccessToken);

        var response = await _http.SendAsync(request);
        UpdateRateLimits(response);

        if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
        {
            _logger.LogWarning("Rate limited fetching activities. Next reset: {Reset}", _rateLimit.NextResetLocal);
            return new();
        }

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("Failed to fetch activities: {Status}", response.StatusCode);
            return new();
        }

        var items = await response.Content.ReadFromJsonAsync<JsonElement>();
        var activities = new List<Activity>();

        foreach (var item in items.EnumerateArray())
        {
            var type = item.GetProperty("type").GetString();
            if (type != "Run" && type != "Ride") continue;

            activities.Add(new Activity
            {
                StravaActivityId = item.GetProperty("id").GetInt64(),
                UserId = user.Id,
                SportType = type == "Run" ? SportType.Run : SportType.Ride,
                Name = item.GetProperty("name").GetString() ?? "",
                DistanceMeters = item.GetProperty("distance").GetDouble(),
                ElapsedTimeSeconds = item.GetProperty("elapsed_time").GetInt32(),
                MovingTimeSeconds = item.GetProperty("moving_time").GetInt32(),
                AverageSpeed = item.TryGetProperty("average_speed", out var spd) ? spd.GetDouble() : null,
                MaxSpeed = item.TryGetProperty("max_speed", out var mspd) ? mspd.GetDouble() : null,
                AverageHeartRate = item.TryGetProperty("average_heartrate", out var ahr) ? ahr.GetDouble() : null,
                MaxHeartRate = item.TryGetProperty("max_heartrate", out var mhr) ? mhr.GetDouble() : null,
                TotalElevationGain = item.TryGetProperty("total_elevation_gain", out var elev) ? elev.GetDouble() : null,
                StartDate = DateTime.Parse(item.GetProperty("start_date").GetString()!).ToUniversalTime()
            });
        }

        return activities;
    }

    public async Task SyncActivitiesAsync(AppUser user)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        // Only sync last 90 days — that's all the AI uses for fitness metrics
        long? afterTimestamp = null;
        if (user.LastSyncAt > DateTime.MinValue)
        {
            afterTimestamp = new DateTimeOffset(user.LastSyncAt).ToUnixTimeSeconds();
        }
        else
        {
            afterTimestamp = new DateTimeOffset(DateTime.UtcNow.AddDays(-90)).ToUnixTimeSeconds();
        }

        var existingIds = await db.Activities
            .Where(a => a.UserId == user.Id)
            .Select(a => a.StravaActivityId)
            .ToHashSetAsync();

        int page = 1;
        bool hasMore = true;
        int totalAdded = 0;

        while (hasMore)
        {
            // Check rate limit budget before each page
            if (_rateLimit.Remaining15Min <= 2)
            {
                _logger.LogWarning("Stopping sync — approaching rate limit ({Remaining} remaining). Next reset: {Reset}",
                    _rateLimit.Remaining15Min, _rateLimit.NextResetLocal);
                break;
            }

            var activities = await FetchActivitiesAsync(user, page, 200, afterTimestamp);
            if (activities.Count == 0)
            {
                hasMore = false;
                continue;
            }

            foreach (var activity in activities)
            {
                if (!existingIds.Contains(activity.StravaActivityId))
                {
                    db.Activities.Add(activity);
                    totalAdded++;
                }
            }

            page++;
            if (activities.Count < 200) hasMore = false;
        }

        user.LastSyncAt = DateTime.UtcNow;
        db.Users.Update(user);
        await db.SaveChangesAsync();

        _logger.LogInformation("Sync complete: {Added} new activities added for user {UserId}. Rate: {Used15}/{Limit15} (15min)",
            totalAdded, user.Id, _rateLimit.ReadUsage15Min, _rateLimit.ReadLimit15Min);
    }
}
