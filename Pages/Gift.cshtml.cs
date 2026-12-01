using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TrainerApp.Services;

namespace TrainerApp.Pages;

[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class GiftModel(GiftService gifts, StravaLogins logins, AppTelemetry telemetry, IWebHostEnvironment env) : PageModel
{
    public string Name { get; private set; } = "";
    public bool Winter { get; } = GiftContent.IsWinter(GiftContent.Today(DateTime.UtcNow));

    public async Task<IActionResult> OnGetAsync(string? code)
    {
        // An unknown code looks exactly like an ordinary visit, so the link cannot be guessed by probing.
        if (!gifts.IsClaimCode(code)) return LocalRedirect("/");
        if (logins.Resolve(User) is { } login)
        {
            await gifts.ClaimAsync(login.UserId, HttpContext.RequestAborted);
            telemetry.EventFor(login.UserId, "GiftClaimed", ("via", "link"));
            return LocalRedirect("/");
        }
        // The claim completes in the Strava callback, after the recipient signs in.
        Response.Cookies.Append(GiftService.ClaimCookieName(env.IsDevelopment()), code!.Trim(),
            GiftService.ClaimCookieOptions(HttpContext, env.IsDevelopment(), TimeSpan.FromHours(1)));
        Name = gifts.DisplayName(null);
        telemetry.EventFor(null, "GiftTeaserShown");
        return Page();
    }
}
