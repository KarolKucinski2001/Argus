using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace _bootstrap_scaffold.Pages.Account;

[AllowAnonymous]
public sealed class SignOutModel : PageModel
{
    public IActionResult OnGet(string? returnUrl)
    {
        var destination = ReturnPath.LocalOrDefault(Url, returnUrl, "/");
        // Only the Argus session ends here: Entra's end-session page does not reliably
        // redirect personal accounts back, which stranded users on Microsoft's page.
        return SignOut(
            new AuthenticationProperties { RedirectUri = destination },
            CookieAuthenticationDefaults.AuthenticationScheme);
    }
}
