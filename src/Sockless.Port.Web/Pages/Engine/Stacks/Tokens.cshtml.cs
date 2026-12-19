using Microsoft.AspNetCore.Mvc;
using Sockless.Port.Access;
using Sockless.Port.Engines;
using Sockless.Port.Stacks;
using Sockless.Port.Web.Infrastructure;

namespace Sockless.Port.Web.Pages.Engine.Stacks;

/// <summary>The tokens other programs use for this stack's API (<see cref="StackApi"/>).</summary>
public sealed class TokensModel(EngineConnections connections, StackStore store, StackJobs jobs, StackTokens tokens) : StackPageModel(connections, store, jobs)
{
    /// <summary>A token can do what an operator can, so only operators see and make them.</summary>
    protected override EndpointPermission ReadPermission => WritePermission;

    [BindProperty]
    public string? Name { get; set; }

    [BindProperty]
    public bool MayOperate { get; set; }

    public IReadOnlyList<StackToken> Tokens { get; private set; } = [];

    /// <summary>The token just made; never on a GET.</summary>
    public string? NewToken { get; private set; }

    /// <summary>Where the API is, from the address this page was opened at.</summary>
    public string ApiUrl => $"{Request.Scheme}://{Request.Host}{Request.PathBase}{StackApi.Path}";

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken) => IsManaged ? await ShowAsync(cancellationToken) : RedirectToDetail();

    public async Task<IActionResult> OnPostCreateAsync(CancellationToken cancellationToken)
    {
        if (Definition is not { } stack)
            return RedirectToDetail();
        AuditTrail.Action(HttpContext, "Stacks: create API token");
        AuditTrail.Target(HttpContext, $"{StackName}: {Name?.Trim()}");
        try
        {
            NewToken = await tokens.CreateAsync(stack.Id, Name, MayOperate, HttpContext.Access()!.UserName, cancellationToken);
            ModelState.Clear();
            (Name, MayOperate) = (null, false);
        }
        catch (StackRejectedException ex)
        {
            ModelState.AddModelError(nameof(Name), ex.Message);
        }
        return await ShowAsync(cancellationToken);
    }

    public async Task<IActionResult> OnPostRemoveAsync(int tokenId, CancellationToken cancellationToken)
    {
        if (Definition is not { } stack)
            return RedirectToDetail();
        AuditTrail.Action(HttpContext, "Stacks: remove API token");
        var name = await tokens.RemoveAsync(stack.Id, tokenId, cancellationToken);
        AuditTrail.Target(HttpContext, name is null ? StackName : $"{StackName}: {name}");
        if (name is null)
            Flash.Error(TempData, "That token was already removed.");
        else
            Flash.Success(TempData, $"Removed the token {name}. Calls with it now fail.");
        return RedirectToPage("/Engine/Stacks/Tokens", new { endpointId = EndpointId, stackName = StackName });
    }

    private async Task<IActionResult> ShowAsync(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        Tokens = await tokens.ListAsync(Definition!.Id, cancellationToken);
        return Page();
    }

    private RedirectToPageResult RedirectToDetail() => RedirectToPage("/Engine/Stacks/Detail", new { endpointId = EndpointId, stackName = StackName });
}
