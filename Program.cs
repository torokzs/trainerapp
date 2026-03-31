using Microsoft.EntityFrameworkCore;
using TrainerApp.Data;
using TrainerApp.Services;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorPages();
builder.Services.AddServerSideBlazor();
builder.Services.AddHttpContextAccessor();

// Database
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("DefaultConnection")));
builder.Services.AddDbContextFactory<AppDbContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("DefaultConnection")), ServiceLifetime.Scoped);

// Services
builder.Services.Configure<StravaSettings>(builder.Configuration.GetSection("Strava"));
builder.Services.Configure<AzureOpenAISettings>(builder.Configuration.GetSection("AzureOpenAI"));
builder.Services.AddHttpClient<StravaService>();
builder.Services.AddScoped<TrainingPlanGenerator>();
builder.Services.AddScoped<UserSessionService>();
builder.Services.AddScoped<LocalizationService>();

var app = builder.Build();

// Database migration
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();

    // Add columns that may not exist in older databases
    var conn = db.Database.GetDbConnection();
    await conn.OpenAsync();
    using var cmd = conn.CreateCommand();
    foreach (var (table, column, type, def) in new[]
    {
        ("Goals", "ElevationGainMeters", "REAL", "NULL"),
        ("Goals", "IsDeleted", "INTEGER", "0"),
        ("TrainingPlans", "AiDescription", "TEXT", "NULL"),
        ("TrainingPlans", "Methodology", "INTEGER", "0"),
        ("Activities", "UpdatedAt", "TEXT", "NULL"),
        ("Goals", "UpdatedAt", "TEXT", "NULL"),
        ("Workouts", "UpdatedAt", "TEXT", "NULL"),
        ("Workouts", "CompletedAt", "TEXT", "NULL"),
        ("TrainingPlans", "WeeklyVolumes", "TEXT", "NULL"),
        ("Goals", "SchedulePreferencesJson", "TEXT", "NULL"),
    })
    {
        try
        {
            cmd.CommandText = $"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {type} DEFAULT {def};";
            await cmd.ExecuteNonQueryAsync();
        }
        catch { /* column already exists */ }
    }

    // Add indexes if missing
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

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

app.UseStaticFiles();
app.UseRouting();

// Cookie helpers
CookieOptions SecureCookie(int days = 7) => new()
{
    HttpOnly = true,
    Secure = !app.Environment.IsDevelopment(),
    SameSite = SameSiteMode.Strict,
    Expires = DateTimeOffset.UtcNow.AddDays(days)
};

// OAuth state cookie needs Lax — Strict blocks it on cross-site redirect from Strava
CookieOptions OAuthStateCookie() => new()
{
    HttpOnly = true,
    Secure = !app.Environment.IsDevelopment(),
    SameSite = SameSiteMode.Lax,
    Expires = DateTimeOffset.UtcNow.AddMinutes(10)
};

// Strava OAuth callback
app.MapGet("/strava/callback", async (HttpContext ctx, StravaService strava) =>
{
    var code = ctx.Request.Query["code"].ToString();
    var state = ctx.Request.Query["state"].ToString();

    if (string.IsNullOrEmpty(code))
    {
        ctx.Response.Redirect("/?error=no_code");
        return;
    }

    // Validate OAuth state to prevent CSRF
    if (!ctx.Request.Cookies.TryGetValue("OAuthState", out var savedState) || state != savedState)
    {
        ctx.Response.Redirect("/?error=invalid_state");
        return;
    }
    ctx.Response.Cookies.Delete("OAuthState");

    var user = await strava.ExchangeCodeAsync(code);
    if (user == null)
    {
        ctx.Response.Redirect("/?error=auth_failed");
        return;
    }
    if (user.Id == -429) // rate limited sentinel
    {
        ctx.Response.Redirect("/?error=rate_limited");
        return;
    }

    ctx.Response.Cookies.Append("UserId", user.Id.ToString(), SecureCookie(30));

    // Only sync if >1 hour since last sync
    if (DateTime.UtcNow - user.LastSyncAt > TimeSpan.FromHours(1))
    {
        try { await strava.SyncActivitiesAsync(user); }
        catch (Exception ex) { app.Logger.LogWarning(ex, "Auto-sync failed"); }
    }

    ctx.Response.Redirect("/");
});

app.MapGet("/strava/login", (HttpContext ctx, StravaService strava) =>
{
    var state = Guid.NewGuid().ToString("N");
    ctx.Response.Cookies.Append("OAuthState", state, OAuthStateCookie());
    return Results.Redirect(strava.GetAuthorizationUrl(state));
});

app.MapGet("/strava/switch", async (HttpContext ctx, StravaService strava, AppDbContext db) =>
{
    if (ctx.Request.Cookies.TryGetValue("UserId", out var userIdStr) && int.TryParse(userIdStr, out var userId))
    {
        var user = await db.Users.FindAsync(userId);
        if (user != null) await strava.DeauthorizeAsync(user.AccessToken);
    }
    ctx.Response.Cookies.Delete("UserId");
    var state = Guid.NewGuid().ToString("N");
    ctx.Response.Cookies.Append("OAuthState", state, OAuthStateCookie());
    return Results.Redirect(strava.GetAuthorizationUrl(state));
});

app.MapGet("/strava/logout", async (HttpContext ctx, StravaService strava, AppDbContext db) =>
{
    if (ctx.Request.Cookies.TryGetValue("UserId", out var userIdStr) && int.TryParse(userIdStr, out var userId))
    {
        var user = await db.Users.FindAsync(userId);
        if (user != null) await strava.DeauthorizeAsync(user.AccessToken);
    }
    ctx.Response.Cookies.Delete("UserId");
    return Results.Redirect("/");
});

app.MapGet("/set-language/{lang}", (string lang, HttpContext ctx) =>
{
    ctx.Response.Cookies.Append("Lang", lang, SecureCookie(365));
    var referer = ctx.Request.Headers.Referer.ToString();
    return Results.Redirect(string.IsNullOrEmpty(referer) ? "/" : referer);
});

app.MapBlazorHub();
app.MapFallbackToPage("/_Host");

app.Run();
