using System.Buffers.Text;
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Sockless.Port.Data;
using Sockless.Port.Web.Infrastructure;

namespace Sockless.Port.Web.Pages.Account;

/// <summary>
/// The passkeys of the signed-in user: the fingerprint, face or PIN of a device, in place of the password. Adding and removing one
/// asks for the password, every time, so someone at an unlocked computer can't do it.
/// </summary>
/// <remarks>Only for users with a password: with single sign-on alone, the provider decides at every sign-in, and a passkey would pass it by.</remarks>
public sealed class PasskeysModel(UserManager<PortUser> users, SignInManager<PortUser> signIn) : PageModel
{
    public const int Most = 10;

    public sealed record Passkey(string Id, string Name, DateTimeOffset AddedAt);

    public IReadOnlyList<Passkey> Passkeys { get; private set; } = [];

    /// <summary>What the browser needs to make a passkey. Set right after the password was checked.</summary>
    public string? CreationOptions { get; private set; }

    public Task<IActionResult> OnGetAsync() => WithUserAsync(ShowAsync);

    public Task<IActionResult> OnPostStartAsync(string? password) => WithPasswordAsync("Account: add passkey", password, async user =>
    {
        if ((await users.GetPasskeysAsync(user)).Count >= Most)
        {
            ModelState.AddModelError("", $"You have {Most} passkeys already. Remove one first.");
            return await ShowAsync(user);
        }

        // The question is also kept in an encrypted cookie for a few minutes. Only who has that can finish, so the password isn't asked again.
        CreationOptions = await signIn.MakePasskeyCreationOptionsAsync(new() { Id = user.Id, Name = user.UserName!, DisplayName = user.UserName! });
        Response.Headers.CacheControl = "no-store";
        AuditTrail.Skip(HttpContext); // nothing changed yet; the next step writes the entry
        return await ShowAsync(user);
    });

    public Task<IActionResult> OnPostAddAsync(string? credential, [StringLength(50)] string? name) => WithUserAsync(async user =>
    {
        AuditTrail.Action(HttpContext, "Account: add passkey");
        if (ModelState.IsValid && await MadeAsync(user, credential) is { } passkey)
        {
            passkey.Name = string.IsNullOrWhiteSpace(name) ? "Passkey" : name.Trim();
            AuditTrail.Target(HttpContext, passkey.Name);
            if ((await users.AddOrUpdatePasskeyAsync(user, passkey)).Succeeded)
            {
                Flash.Success(TempData, $"Added the passkey {passkey.Name}. You can sign in with it from now on.");
                return RedirectToPage();
            }
        }

        ModelState.AddModelError("", "The passkey was not added. Start again.");
        return await ShowAsync(user);
    });

    public Task<IActionResult> OnPostRemoveAsync(string? password, string id) => WithPasswordAsync("Account: remove passkey", password, async user =>
    {
        if (!Base64Url.IsValid(id) || await users.GetPasskeyAsync(user, Base64Url.DecodeFromChars(id)) is not { } passkey)
            return NotFound();
        AuditTrail.Target(HttpContext, passkey.Name);
        await users.RemovePasskeyAsync(user, passkey.CredentialId);
        Flash.Success(TempData, $"Removed the passkey {passkey.Name}. You can also delete it on your device.");
        return RedirectToPage();
    });

    private async Task<UserPasskeyInfo?> MadeAsync(PortUser user, string? credential)
    {
        if (string.IsNullOrEmpty(credential))
            return null;
        try
        {
            var answer = await signIn.PerformPasskeyAttestationAsync(credential);
            return answer.Succeeded && answer.UserEntity.Id == user.Id ? answer.Passkey : null;
        }
        catch (InvalidOperationException)
        {
            return null; // nobody asked for one in this browser, or too long ago
        }
    }

    private async Task<IActionResult> WithUserAsync(Func<PortUser, Task<IActionResult>> action)
    {
        if (await users.GetUserAsync(User) is not { } user)
            return Challenge();
        return await users.HasPasswordAsync(user) ? await action(user) : RedirectToPage("/Account/Index");
    }

    private Task<IActionResult> WithPasswordAsync(string auditAction, string? password, Func<PortUser, Task<IActionResult>> action) => WithUserAsync(async user =>
    {
        AuditTrail.Action(HttpContext, auditAction);
        AuditTrail.Target(HttpContext, user.UserName);
        // Counts like a failed sign-in, so this page can't be used to guess the password.
        var result = await signIn.CheckPasswordSignInAsync(user, password ?? "", lockoutOnFailure: true);
        if (result.Succeeded)
            return await action(user);

        ModelState.AddModelError("", result.IsLockedOut ? "Too many wrong passwords. Try again in a few minutes." : "The password is wrong.");
        return await ShowAsync(user);
    });

    private async Task<IActionResult> ShowAsync(PortUser user)
    {
        Passkeys = [.. (await users.GetPasskeysAsync(user)).OrderBy(p => p.CreatedAt).Select(p => new Passkey(Base64Url.EncodeToString(p.CredentialId), p.Name ?? "Passkey", p.CreatedAt))];
        return Page();
    }
}
