using Microsoft.AspNetCore.Mvc;
using Sockless.Port.Access;
using Sockless.Port.Docker.Models;
using Sockless.Port.Engines;
using Sockless.Port.Nexus;
using Sockless.Port.Stacks;
using Sockless.Port.Web.Infrastructure;

namespace Sockless.Port.Web.Pages.Engine.Templates;

/// <summary>
/// Sets up Sockless Nexus: its address and how a reverse proxy reaches it.
/// Saving makes the password and setup code, creates the stack (not deployed) and opens its review.
/// </summary>
public sealed class NexusModel(EngineConnections connections, StackStore store) : EndpointPageModel(connections)
{
    protected override EndpointPermission ReadPermission => EndpointPermission.Operate;

    protected override EndpointPermission WritePermission => EndpointPermission.Operate;

    [BindProperty]
    public string? Name { get; set; } = NexusSetup.DefaultName;

    [BindProperty]
    public NexusOptions Form { get; set; } = new();

    /// <summary>The networks Nexus can join; null when the engine can't be asked.</summary>
    public IReadOnlyList<NetworkSummary>? Networks { get; private set; }

    public StackContent? Preview { get; private set; }

    public override string? AuditTarget => $"{Name} ({NexusSetup.Title}{(string.IsNullOrWhiteSpace(Form.Hostname) ? "" : $", {Form.Hostname}")})";

    protected override async Task<IActionResult?> LoadAsync(CancellationToken cancellationToken)
    {
        AuditTrail.Action(HttpContext, "Templates: create stack");
        if (Client is not { } client)
            return null;
        try
        {
            Networks = NexusSetup.Joinable(await client.ListNetworksAsync(cancellationToken));
        }
        catch (Exception ex) when (EngineFailures.IsFailure(ex, cancellationToken))
        {
            // The form says that the networks aren't known.
        }
        return null;
    }

    public void OnGet()
    {
    }

    /// <summary>Shows the files, without the password and setup code: those are made when saving.</summary>
    [NoAudit]
    public IActionResult OnPostPreview()
    {
        Check();
        if (ModelState.IsValid)
            Preview = NexusSetup.Files(Form, NexusKeys.Placeholder, Client?.ApiVersion);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken cancellationToken)
    {
        var name = Name = Name?.Trim() ?? "";
        if (StackNames.Problem(name) is { } problem)
            ModelState.AddModelError(nameof(Name), problem);
        else if (await store.GetAsync(EndpointId, name, cancellationToken) is not null)
            ModelState.AddModelError(nameof(Name), $"There's already a stack named {name}. Choose another name.");
        else if (await StackPageModel.InUseAsync(Client, Connection.Name, name, cancellationToken) is { } inUse)
            ModelState.AddModelError(nameof(Name), inUse);
        Check();
        if (!ModelState.IsValid)
            return Page();

        try
        {
            await store.CreateAsync(EndpointId, name, NexusSetup.Files(Form, NexusKeys.Generate(), Client?.ApiVersion), adopted: false,
                StackKind.Compose, cancellationToken, template: $"{NexusSetup.Title} (Built-in)");
        }
        catch (StackRejectedException ex)
        {
            ModelState.AddModelError(nameof(Name), ex.Message);
            return Page();
        }

        var proxy = NexusSetup.BackendUrl(Form, name) is { } backend ? $" Let your reverse proxy send {NexusSetup.PageUrl(Form)} to {backend}." : "";
        Flash.Success(TempData, $"Saved {name} with a new password and setup code. Check its files and deploy it.{proxy} Then open {NexusSetup.PageUrl(Form)} and enter NEXUS_SETUP_CODE from .env.");
        return RedirectToPage("/Engine/Stacks/Editor", new { endpointId = EndpointId, stackName = name, review = "true" });
    }

    /// <summary>Puts what's wrong with the form on its fields.</summary>
    private void Check()
    {
        foreach (var problem in NexusSetup.Problems(Form, Networks))
            ModelState.AddModelError($"{nameof(Form)}.{problem.Field}", problem.Message);
    }
}
