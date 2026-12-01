using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TrainerApp.Data;

namespace TrainerApp.Services;

/// <summary>
/// A personal gift layer (hearts, a winter mood and love notes) for chosen athletes. Strava never shares e-mail
/// addresses, so recipients are named by Strava athlete ID or claim a private link. Personal details live in app
/// settings (Gift__StravaAthleteIds, Gift__ClaimCode, Gift__Name, Gift__From), never in the repository.
/// </summary>
public sealed class GiftSettings
{
    public string? StravaAthleteIds { get; set; }
    public string? ClaimCode { get; set; }
    public string? Name { get; set; }
    public string? From { get; set; }
}

public sealed record GiftState(bool Enabled, bool Welcomed, string Name, string From);

public static class GiftModes
{
    public const int Auto = 0, On = 1, Off = 2;
}

public sealed class GiftService(IDbContextFactory<AppDbContext> factory, IOptions<GiftSettings> options)
{
    private const int MinimumCodeLength = 12;
    private GiftSettings Settings => options.Value;

    public string From => string.IsNullOrWhiteSpace(Settings.From) ? "a Te Mikulásod" : Settings.From.Trim();

    public string DisplayName(string? stravaFirstName) =>
        !string.IsNullOrWhiteSpace(Settings.Name) ? Settings.Name.Trim()
        : !string.IsNullOrWhiteSpace(stravaFirstName) ? stravaFirstName.Trim()
        : "Kincsem";

    public bool IsListed(long athleteId) =>
        (Settings.StravaAthleteIds ?? "")
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(athleteId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public bool IsClaimCode(string? code)
    {
        var expected = Settings.ClaimCode?.Trim();
        if (string.IsNullOrEmpty(expected) || expected.Length < MinimumCodeLength || string.IsNullOrEmpty(code)) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(code.Trim()), Encoding.UTF8.GetBytes(expected));
    }

    /// <summary>Null when the athlete is not a gift recipient; otherwise the current switch and welcome state.</summary>
    public async Task<GiftState?> GetAsync(int userId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var user = await db.Users.AsNoTracking().Where(u => u.Id == userId)
            .Select(u => new { u.StravaAthleteId, u.FirstName, u.GiftMode, u.GiftWelcomedAt })
            .FirstOrDefaultAsync(ct);
        if (user == null || (user.GiftMode == GiftModes.Auto && !IsListed(user.StravaAthleteId))) return null;
        return new GiftState(user.GiftMode != GiftModes.Off, user.GiftWelcomedAt != null, DisplayName(user.FirstName), From);
    }

    public Task SetEnabledAsync(int userId, bool enabled, CancellationToken ct = default) =>
        UpdateAsync(userId, enabled ? GiftModes.On : GiftModes.Off, welcomed: null, ct);

    /// <summary>Switches the layer on and shows the welcome card again.</summary>
    public Task ClaimAsync(int userId, CancellationToken ct = default) => UpdateAsync(userId, GiftModes.On, welcomed: false, ct);

    public async Task MarkWelcomedAsync(int userId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(set => set.SetProperty(u => u.GiftWelcomedAt, DateTime.UtcNow), ct);
    }

    private async Task UpdateAsync(int userId, int mode, bool? welcomed, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var users = db.Users.Where(u => u.Id == userId);
        if (welcomed == false)
            await users.ExecuteUpdateAsync(set => set.SetProperty(u => u.GiftMode, mode).SetProperty(u => u.GiftWelcomedAt, (DateTime?)null), ct);
        else
            await users.ExecuteUpdateAsync(set => set.SetProperty(u => u.GiftMode, mode), ct);
    }

    public static string ClaimCookieName(bool development) => development ? "TrainerApp.Gift" : "__Host-TrainerApp.Gift";

    public static CookieOptions ClaimCookieOptions(HttpContext ctx, bool development, TimeSpan lifetime) => new()
    {
        Path = "/",
        HttpOnly = true,
        Secure = !development || ctx.Request.IsHttps,
        SameSite = SameSiteMode.Lax,
        MaxAge = lifetime
    };
}

/// <summary>The gift's words and calendar. Messages stay Hungarian whatever the interface language.</summary>
public static class GiftContent
{
    private static readonly TimeZoneInfo Budapest = FindBudapest();

    private static readonly string[] Everyday =
    [
        "{0}, minden lépésednél büszke vagyok rád.",
        "A célvonalnál egy nagy öleléssel várlak.",
        "Nem a tempó számít: akkor is szeretlek, ha sétálsz.",
        "Minden kilométered egy kis szívdobbanás nekem.",
        "Erős vagy, kitartó és gyönyörű. A verseny csak a bizonyíték lesz.",
        "Ha elfáradsz, gondolj rá: otthon tea és egy lábmasszázs vár.",
        "A pulzusomat te emeled meg a legjobban.",
        "Pihenőnap? Akkor ma hagyd, hogy kényeztesselek.",
        "42,195 km? Én egy életen át futnék melletted.",
        "Te vagy a kedvenc edzőtársam, akkor is, ha csak a kanapéról szurkolok.",
        "Minden reggel újra beléd szeretek, edzés előtt és után is.",
        "{0}, a legszebb rajtszám a mosolyod.",
    ];

    private static readonly string[] Winter =
    [
        "Ho-ho-ho! Idén te vagy a legjobb a Mikulás listáján.",
        "A csizmádba ma energiazselé és egy puszi került.",
        "Hideg van kint, de melletted mindig meleg.",
        "Idén szán helyett futócipőben jön a Mikulás. És nagyon szeret.",
    ];

    public static DateOnly Today(DateTime utcNow) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utcNow, Budapest));

    /// <summary>From the middle of November until Epiphany the layer wears its Mikulás touches.</summary>
    public static bool IsWinter(DateOnly day) => day is { Month: 12 } or { Month: 11, Day: >= 15 } or { Month: 1, Day: <= 6 };

    public static IReadOnlyList<string> Messages(DateOnly day, string name)
    {
        var list = new List<string>();
        if (day is { Month: 12, Day: 6 }) list.Add("Boldog Mikulást, {0}! Ez az ajándék minden edzéseden veled lesz.");
        if (day is { Month: 12, Day: >= 24 and <= 26 }) list.Add("Boldog karácsonyt, {0}! Te vagy a legszebb ajándékom.");
        var pool = IsWinter(day) ? Winter.Concat(Everyday).ToArray() : Everyday;
        // A different first note every day; the special greetings always lead.
        var start = day.DayNumber % pool.Length;
        list.AddRange(pool.Skip(start).Concat(pool.Take(start)));
        return list.Select(m => string.Format(System.Globalization.CultureInfo.InvariantCulture, m, name)).ToList();
    }

    private static TimeZoneInfo FindBudapest()
    {
        foreach (var id in new[] { "Europe/Budapest", "Central Europe Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.Utc;
    }
}

public static class GiftSetup
{
    public static IServiceCollection AddGifts(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<GiftSettings>(configuration.GetSection("Gift"));
        services.AddScoped<GiftService>();
        return services;
    }
}
