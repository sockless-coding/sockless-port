using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Sockless.Port.Access;
using Sockless.Port.Web.Infrastructure;

namespace Sockless.Port.Web.Pages.Settings;

/// <summary>The tokens other programs use to read the inventory (<see cref="InventoryApi"/>).</summary>
public sealed class ProgramsModel(InventoryTokens tokens) : PageModel
{
    [BindProperty]
    public string? Name { get; set; }

    public IReadOnlyList<InventoryToken> Tokens { get; private set; } = [];

    /// <summary>The token just made; never on a GET.</summary>
    public string? NewToken { get; private set; }

    /// <summary>Where the API is, from the address this page was opened at.</summary>
    public string ApiUrl => $"{Request.Scheme}://{Request.Host}{Request.PathBase}{InventoryApi.Path}";

    public Task<IActionResult> OnGetAsync(CancellationToken cancellationToken) => ShowAsync(cancellationToken);

    public async Task<IActionResult> OnPostCreateAsync(CancellationToken cancellationToken)
    {
        AuditTrail.Action(HttpContext, "Settings: create inventory token");
        AuditTrail.Target(HttpContext, Name?.Trim() ?? "");
        try
        {
            NewToken = await tokens.CreateAsync(Name, HttpContext.Access()!.UserName, cancellationToken);
            ModelState.Clear();
            Name = null;
        }
        catch (InventoryTokenRejectedException ex)
        {
            ModelState.AddModelError(nameof(Name), ex.Message);
        }
        return await ShowAsync(cancellationToken);
    }

    public async Task<IActionResult> OnPostRemoveAsync(int tokenId, CancellationToken cancellationToken)
    {
        AuditTrail.Action(HttpContext, "Settings: remove inventory token");
        var name = await tokens.RemoveAsync(tokenId, cancellationToken);
        AuditTrail.Target(HttpContext, name ?? "");
        if (name is null)
            Flash.Error(TempData, "That token was already removed.");
        else
            Flash.Success(TempData, $"Removed the token {name}. Calls with it now fail.");
        return RedirectToPage("/Settings/Programs");
    }

    private async Task<IActionResult> ShowAsync(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        Tokens = await tokens.ListAsync(cancellationToken);
        return Page();
    }
}
