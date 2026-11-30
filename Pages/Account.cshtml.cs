using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TrainerApp.Services;

namespace TrainerApp.Pages;

[Authorize]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class AccountModel(StravaLogins logins, StravaService strava, StravaHistoryService history) : PageModel
{
    public bool Hu => Request.Cookies["Lang"] == "hu";
    public string T(string en, string hu) => Hu ? hu : en;
    public string? Name => logins.Resolve(User)?.Name;
    public string? Error { get; private set; }
    [BindProperty] public bool ConfirmDelete { get; set; }

    public async Task<IActionResult> OnPostLogoutAsync() => await LeaveAsync("/");
    public async Task<IActionResult> OnPostSwitchAsync() => await LeaveAsync("/strava/login");

    private async Task<IActionResult> LeaveAsync(string destination)
    {
        if (logins.Resolve(User) is { } login) history.Forget(login);
        logins.End(User);
        await HttpContext.SignOutAsync();
        return LocalRedirect(destination);
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (logins.Resolve(User) is not { } login) return LocalRedirect("/");
        if (!ConfirmDelete)
        {
            Error = T("Confirm deletion before continuing.", "A folytatáshoz erősítsd meg a törlést.");
            return Page();
        }
        try
        {
            await strava.RevokeAndDeleteAsync(login, HttpContext.RequestAborted);
            history.Forget(login);
            return await LeaveAsync("/");
        }
        catch (StravaException e)
        {
            Error = e.Failure switch
            {
                StravaFailure.OwnershipConflict => T("A legacy plan has inconsistent ownership. Nothing was deleted; contact the administrator for review.",
                    "Egy régi terv tulajdonosi adatai eltérnek. Semmit sem töröltünk; kérd a rendszergazda segítségét."),
                StravaFailure.RateLimited => T("Strava's request limit was reached. Try later. Your diary was not deleted.",
                    "Elértük a Strava kérési korlátját. Próbáld később. A naplód nem lett törölve."),
                StravaFailure.Reconnect or StravaFailure.Permission => T("Reconnect with Strava, then try deleting again. Your diary was not deleted.",
                    "Kapcsolódj újra a Stravához, majd próbáld újra a törlést. A naplód nem lett törölve."),
                _ => T("Strava could not confirm disconnection. Your diary was not deleted. Try again later.",
                    "A Strava nem igazolta a leválasztást. A naplód nem lett törölve. Próbáld újra később.")
            };
            return Page();
        }
    }
}
