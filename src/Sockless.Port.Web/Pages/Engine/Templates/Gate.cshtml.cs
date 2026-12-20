using Microsoft.AspNetCore.Mvc;
using Sockless.Port.Access;
using Sockless.Port.Containers;
using Sockless.Port.Docker.Models;
using Sockless.Port.Engines;
using Sockless.Port.Gate;
using Sockless.Port.Stacks;
using Sockless.Port.Web.Infrastructure;

namespace Sockless.Port.Web.Pages.Engine.Templates;

/// <summary>
/// Sets up Sockless Gate: its address, the networks Traefik joins and the CrowdSec enrolment key.
/// Saving makes the passwords and keys, creates the stack (not deployed) and opens its review.
/// </summary>
public sealed class GateModel(EngineConnections connections, StackStore store) : EndpointPageModel(connections)
{
    protected override EndpointPermission ReadPermission => EndpointPermission.Operate;

    protected override EndpointPermission WritePermission => EndpointPermission.Operate;

    [BindProperty]
    public string? Name { get; set; } = GateSetup.DefaultName;

    [BindProperty]
    public GateOptions Form { get; set; } = new();

    /// <summary>The networks Traefik can join; null when the engine can't be asked.</summary>
    public IReadOnlyList<NetworkSummary>? Networks { get; private set; }

    public StackContent? Preview { get; private set; }

    /// <summary>The engine is older than Docker 28, or is Podman: it chooses itself which network replies leave through.</summary>
    public bool NoGatewayPriority => Client is { } client && client.ApiVersion < GateSetup.GatewayPriorityApi;

    public override string? AuditTarget => $"{Name} ({GateSetup.Title}, {Form.Hostname})";

    protected override async Task<IActionResult?> LoadAsync(CancellationToken cancellationToken)
    {
        AuditTrail.Action(HttpContext, "Templates: create stack");
        if (Client is not { } client)
            return null;
        try
        {
            Networks = GateSetup.Joinable(await client.ListNetworksAsync(cancellationToken));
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

    /// <summary>Shows the files, without the passwords and keys: those are made when saving.</summary>
    [NoAudit]
    public async Task<IActionResult> OnPostPreviewAsync(CancellationToken cancellationToken)
    {
        var edge = await CheckAsync(cancellationToken);
        if (ModelState.IsValid)
            Preview = GateSetup.Files(Form, GateKeys.Placeholder, edge, Client?.ApiVersion);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken cancellationToken)
    {
        var name = Name = Name?.Trim() ?? "";
        if (StackNames.Problem(name) is { } problem)
            ModelState.AddModelError(nameof(Name), problem);
        else if (await store.GetAsync(EndpointId, name, cancellationToken) is not null)
            ModelState.AddModelError(nameof(Name), $"There's already a stack named {name}. Choose another name.");
        else if (await InUseAsync(name, cancellationToken) is { } inUse)
            ModelState.AddModelError(nameof(Name), inUse);
        var edge = await CheckAsync(cancellationToken);
        if (!ModelState.IsValid)
            return Page();

        try
        {
            await store.CreateAsync(EndpointId, name, GateSetup.Files(Form, GateKeys.Generate(), edge, Client?.ApiVersion), adopted: false,
                StackKind.Compose, cancellationToken, template: $"{GateSetup.Title} (Built-in)");
        }
        catch (StackRejectedException ex)
        {
            ModelState.AddModelError(nameof(Name), ex.Message);
            return Page();
        }

        Flash.Success(TempData, $"Saved {name} with new passwords and keys. Check its files and deploy it, then open {GateSetup.PageUrl(Form, edge)} and enter GATE_SETUP_CODE from .env.");
        return RedirectToPage("/Engine/Stacks/Editor", new { endpointId = EndpointId, stackName = name, review = "true" });
    }

    /// <summary>Puts what's wrong with the form on its fields.</summary>
    /// <returns>The existing edge network, with the addresses in use on it, when one is chosen.</returns>
    private async Task<NetworkSummary?> CheckAsync(CancellationToken cancellationToken)
    {
        var edge = Networks?.FirstOrDefault(n => n.Name == Form.EdgeNetwork);
        if (edge is not null && Client is { } client)
        {
            try
            {
                (edge, _) = await client.InspectNetworkAsync(edge.Id, cancellationToken);
            }
            catch (Exception ex) when (EngineFailures.IsFailure(ex, cancellationToken))
            {
                // Then only the addresses in use aren't checked.
            }
        }
        foreach (var problem in GateSetup.Problems(Form, Networks, edge))
            ModelState.AddModelError($"{nameof(Form)}.{problem.Field}", problem.Message);
        return edge;
    }

    /// <summary>The project runs already, or left volumes behind: a database in them keeps its old password, so new ones would lock Gate out.</summary>
    private async Task<string?> InUseAsync(string name, CancellationToken cancellationToken)
    {
        if (Client is not { } client)
            return null;
        try
        {
            if ((await StackPageModel.LoadProjectAsync(client, name, cancellationToken)).Containers.Count > 0)
                return $"A Compose project named {name} already runs on {Connection.Name}. Adopt it from the stack list, or choose another name.";
            return (await client.ListVolumesAsync(cancellationToken)).Any(v => v.Labels?.GetValueOrDefault(ContainerLabels.ComposeProject) == name)
                ? $"{Connection.Name} still has volumes of an earlier {name}, and its database only accepts the old password. Choose another name, or remove those volumes first."
                : null;
        }
        catch (Exception ex) when (EngineFailures.IsFailure(ex, cancellationToken))
        {
            return null;
        }
    }
}
