using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using TrainerApp.Data;
using TrainerApp.Services;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddAppTelemetry(builder.Configuration);
builder.Services.AddRazorPages();
builder.Services.AddServerSideBlazor();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
{
    options.Cookie.Name = builder.Environment.IsDevelopment() ? "TrainerApp.Auth" : "__Host-TrainerApp.Auth";
    options.Cookie.Path = "/";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    options.LoginPath = "/";
    options.SlidingExpiration = false;
    options.ExpireTimeSpan = StravaLogins.Lifetime;
    options.Events.OnValidatePrincipal = context =>
    {
        var logins = context.HttpContext.RequestServices.GetRequiredService<StravaLogins>();
        if (context.Principal == null || logins.Resolve(context.Principal) == null)
            context.RejectPrincipal();
        return Task.CompletedTask;
    };
});
builder.Services.AddAuthorization();
builder.Services.AddDbContextFactory<AppDbContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("DefaultConnection")));
builder.Services.Configure<StravaSettings>(builder.Configuration.GetSection("Strava"));
builder.Services.Configure<AzureOpenAISettings>(builder.Configuration.GetSection("AzureOpenAI"));
builder.Services.AddHttpClient<AstraPlanningCoach>(client =>
    {
        // The AI plan review reasons over the whole calendar and can take more than a minute.
        client.Timeout = TimeSpan.FromSeconds(150);
        client.MaxResponseContentBufferSize = 128 * 1024;
    })
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddHttpClient<StravaService>(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(15);
        client.MaxResponseContentBufferSize = 2 * 1024 * 1024;
    })
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<StravaLogins>();
builder.Services.AddSingleton<StravaRequestGate>();
builder.Services.AddMemoryCache();
builder.Services.AddScoped<StravaHistoryService>();
builder.Services.AddScoped<TrainingPlanGenerator>();
builder.Services.AddScoped<UserSessionService>();
builder.Services.AddScoped<LocalizationService>();
builder.Services.AddGifts(builder.Configuration);

var app = builder.Build();
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();
    var conn = db.Database.GetDbConnection();
    await conn.OpenAsync();
    using var cmd = conn.CreateCommand();
    foreach (var (table, column, definition) in new[]
    {
        ("Goals", "ElevationGainMeters", "REAL NULL"),
        ("Goals", "IsDeleted", "INTEGER DEFAULT 0"),
        ("TrainingPlans", "AiDescription", "TEXT NULL"),
        ("TrainingPlans", "Methodology", "INTEGER DEFAULT 0"),
        ("Activities", "UpdatedAt", "TEXT NULL"),
        ("Goals", "UpdatedAt", "TEXT NULL"),
        ("Workouts", "UpdatedAt", "TEXT NULL"),
        ("Workouts", "CompletedAt", "TEXT NULL"),
        ("TrainingPlans", "WeeklyVolumes", "TEXT NULL"),
        ("Goals", "SchedulePreferencesJson", "TEXT NULL"),
        ("Goals", "WeeklyMinutes", "INTEGER NULL"),
        ("Goals", "UsualSessions", "INTEGER NULL"),
        ("Goals", "LongestMinutes", "INTEGER NULL"),
        ("Goals", "BaseWeeks", "INTEGER NULL"),
        ("Goals", "LongestKm", "REAL NULL"),
        ("Goals", "RecentResultMinutes", "INTEGER NULL"),
        ("Goals", "StretchTime", "TEXT NULL"),
        ("TrainingPlans", "ManualBaseline", "INTEGER NOT NULL DEFAULT 0"),
        ("TrainingPlans", "NeedsRebuild", "INTEGER NOT NULL DEFAULT 0"),
        ("Users", "GiftMode", "INTEGER NOT NULL DEFAULT 0"),
        ("Users", "GiftWelcomedAt", "TEXT NULL"),
    })
    {
        cmd.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = '{column}' COLLATE NOCASE";
        if (Convert.ToInt64(await cmd.ExecuteScalarAsync()) != 0) continue;
        cmd.CommandText = $"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {definition};";
        await cmd.ExecuteNonQueryAsync();
    }

    foreach (var sql in new[]
    {
        "CREATE INDEX IF NOT EXISTS IX_Activities_UserId_StartDate ON Activities(UserId, StartDate);",
        "CREATE INDEX IF NOT EXISTS IX_Goals_UserId_IsActive ON Goals(UserId, IsActive);",
        "CREATE INDEX IF NOT EXISTS IX_Workouts_ScheduledDate ON Workouts(TrainingPlanId, ScheduledDate);",
    })
    {
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

app.UseStaticFiles();
app.UseRouting();
app.Use(async (ctx, next) =>
{
    ctx.Response.Headers.CacheControl = "no-store";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    await next();
});
app.UseAuthentication();
app.UseTelemetryUser();
app.UseAuthorization();

var stateCookieName = app.Environment.IsDevelopment() ? "TrainerApp.OAuthState" : "__Host-TrainerApp.OAuthState";
CookieOptions BrowserCookie(HttpContext ctx, TimeSpan lifetime) => new()
{
    Path = "/",
    HttpOnly = true,
    Secure = !app.Environment.IsDevelopment() || ctx.Request.IsHttps,
    SameSite = SameSiteMode.Lax,
    MaxAge = lifetime
};

app.MapGet("/strava/login", (HttpContext ctx, StravaService strava) =>
{
    var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    ctx.Response.Cookies.Append(stateCookieName, state, BrowserCookie(ctx, TimeSpan.FromMinutes(10)));
    return Results.Redirect(strava.GetAuthorizationUrl(state));
});

app.MapGet("/strava/callback", async (HttpContext ctx, StravaService strava, StravaLogins logins, AppTelemetry telemetry, GiftService gifts) =>
{
    var state = ctx.Request.Query["state"].ToString();
    if (state.Length != 64 || !ctx.Request.Cookies.TryGetValue(stateCookieName, out var savedState) || savedState != state)
    {
        telemetry.EventFor(null, "StravaConnectFailed", ("reason", "InvalidState"));
        return Results.LocalRedirect("/?error=invalid_state");
    }
    ctx.Response.Cookies.Delete(stateCookieName, BrowserCookie(ctx, TimeSpan.Zero));
    var code = ctx.Request.Query["code"].ToString();
    if (string.IsNullOrWhiteSpace(code) || ctx.Request.Query.ContainsKey("error"))
    {
        telemetry.EventFor(null, "StravaConnectFailed", ("reason", "Declined"));
        return Results.LocalRedirect("/?error=no_code");
    }
    try
    {
        var login = await strava.SignInAsync(code, ctx.RequestAborted);
        logins.End(ctx.User);
        await ctx.SignInAsync(login.Principal(), new AuthenticationProperties { IsPersistent = true, ExpiresUtc = login.ExpiresAt });
        telemetry.EventFor(login.UserId, "StravaConnected");
        var giftCookie = GiftService.ClaimCookieName(app.Environment.IsDevelopment());
        if (ctx.Request.Cookies.TryGetValue(giftCookie, out var giftCode))
        {
            ctx.Response.Cookies.Delete(giftCookie, GiftService.ClaimCookieOptions(ctx, app.Environment.IsDevelopment(), TimeSpan.Zero));
            if (gifts.IsClaimCode(giftCode))
            {
                try
                {
                    await gifts.ClaimAsync(login.UserId, ctx.RequestAborted);
                    telemetry.EventFor(login.UserId, "GiftClaimed", ("via", "strava"));
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    telemetry.Exception(e, "GiftClaim");
                }
            }
        }
        return Results.LocalRedirect("/?connected=1");
    }
    catch (StravaException e)
    {
        telemetry.EventFor(null, "StravaConnectFailed", ("reason", e.Failure));
        return Results.LocalRedirect(e.Failure == StravaFailure.RateLimited ? "/?error=rate_limited" : "/?error=auth_failed");
    }
});

app.MapGet("/set-language/{lang}", (string lang, HttpContext ctx) =>
{
    if (lang is "en" or "hu")
        ctx.Response.Cookies.Append("Lang", lang, BrowserCookie(ctx, TimeSpan.FromDays(365)));
    var path = ctx.Request.Query["returnUrl"].ToString();
    return Results.LocalRedirect(path is "/goals" or "/goals/race" or "/goals/history" or "/goals/schedule" or "/goals/method" or "/activities" or "/plan" or "/account" ? path : "/");
});

app.MapRazorPages();
app.MapBlazorHub(options => options.CloseOnAuthenticationExpiration = true);
app.MapFallbackToPage("/_Host");
app.Run();
