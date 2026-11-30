using Microsoft.AspNetCore.Mvc;
using Sockless.Port.Access;
using Sockless.Port.Docker.Models;
using Sockless.Port.Engines;
using Sockless.Port.Stacks;
using Sockless.Port.Web.Infrastructure;

namespace Sockless.Port.Web.Pages.Engine.Stacks;

/// <summary>
/// A new stack from containers that aren't in one: choose them, read what the checks found,
/// check the compose file made from them, then convert (a job of the new stack that stops the
/// containers and lets Compose's take their place). Operators only.
/// </summary>
public sealed class FromContainersModel(EngineConnections connections, StackStore store, StackValidator validator, ContainerConversions conversions)
    : EndpointPageModel(connections)
{
    protected override EndpointPermission ReadPermission => EndpointPermission.Operate;

    /// <summary>The containers chosen, by ID.</summary>
    [BindProperty(SupportsGet = true)]
    public string[] Ids { get; set; } = [];

    /// <summary>The new stack's name.</summary>
    [BindProperty(SupportsGet = true)]
    public string? Name { get; set; }

    /// <summary>The compose file, as edited after the checks made it.</summary>
    [BindProperty]
    public StackInput Input { get; set; } = new();

    /// <summary>Keep the original containers, stopped and renamed, instead of removing them once the stack runs.</summary>
    [BindProperty]
    public bool KeepOriginals { get; set; }

    /// <summary>The containers that could be chosen.</summary>
    public IReadOnlyList<ContainerSummary> Candidates { get; private set; } = [];

    /// <summary>What the checks found for the chosen containers; null before any is chosen.</summary>
    public ConversionPlan? Plan { get; private set; }

    public StackValidationView? Validation { get; private set; }

    public string? Error { get; private set; }

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        await LoadAsync(cancellationToken, fillFile: true);
    }

    /// <summary>Checks the file with docker compose config: the result alone for htmx, the whole form otherwise.</summary>
    [NoAudit]
    public async Task<IActionResult> OnPostValidateAsync(CancellationToken cancellationToken)
    {
        Validation = await StackForms.ValidateAsync(validator, store, Connection, StackForms.NameForCheck(Name?.Trim()), Input.Content, StackKind.Compose, cancellationToken);
        if (Request.Headers.ContainsKey("HX-Request"))
            return Partial("_StackValidation", Validation);
        await LoadAsync(cancellationToken, fillFile: false);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken cancellationToken)
    {
        var name = Name?.Trim() ?? "";
        Name = name;
        AuditTrail.Action(HttpContext, "Stacks: convert containers");
        AuditTrail.Target(HttpContext, name);
        if (Client is null)
        {
            Flash.Error(TempData, "The engine is offline, so nothing was changed.");
            return RedirectToPage(new { endpointId = EndpointId, ids = Ids, name });
        }

        var content = Input.Content;
        if (string.IsNullOrWhiteSpace(content.Compose))
        {
            ModelState.AddModelError("Input.Compose", "The compose file is empty. Choose the containers again to make it.");
        }
        else
        {
            Validation = await StackForms.ValidateAsync(validator, store, Connection, StackForms.NameForCheck(name), content, StackKind.Compose, cancellationToken);
            if (Validation.Check is { Valid: false })
                ModelState.AddModelError("Input.Compose", "Compose rejected the file. Fix the problems listed above it.");
            else if (Validation.Check is null)
                ModelState.AddModelError("Input.Compose", "The file can't be checked or deployed without Compose.");
        }
        if (!ModelState.IsValid)
        {
            await LoadAsync(cancellationToken, fillFile: false);
            return Page();
        }

        try
        {
            var (_, plan) = await conversions.StartAsync(Connection, name, Ids, content, KeepOriginals, cancellationToken);
            AuditTrail.Target(HttpContext, $"{string.Join(", ", plan.Containers.Select(c => c.Name))} into {name}");
        }
        catch (StackJobRejectedException ex)
        {
            Error = ex.Message;
        }
        catch (Exception ex) when (EngineFailures.IsFailure(ex, cancellationToken))
        {
            Error = EngineFailures.Describe(ex, Connection);
        }
        if (Error is not null)
        {
            // As a flash, so the audit entry records the refusal; the layout shows it on this page.
            Flash.Error(TempData, Error);
            Error = null;
            await LoadAsync(cancellationToken, fillFile: false);
            return Page();
        }

        Flash.Success(TempData, $"Converting the containers into {name}. Follow it here.");
        return RedirectToPage("/Engine/Stacks/Detail", new { endpointId = EndpointId, stackName = name });
    }

    /// <param name="fillFile">Put the file made from the containers in the editor (not when showing the one that was posted).</param>
    private async Task LoadAsync(CancellationToken cancellationToken, bool fillFile)
    {
        if (Client is not { } client)
            return;
        try
        {
            Candidates = await ContainerConversions.CandidatesAsync(Connection, client, cancellationToken);
            Ids = [.. Ids.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal)];
            if (Ids.Length == 0)
                return;
            if (string.IsNullOrWhiteSpace(Name))
            {
                var chosen = Ids.Select(id => Candidates.FirstOrDefault(c => c.Id == id || c.DisplayName == id)?.DisplayName ?? id).ToList();
                Name = ContainerConversions.SuggestName(chosen);
            }
            Name = Name.Trim();
            Plan = await conversions.CheckAsync(Connection, Name, Ids, cancellationToken);
            // The chosen containers by full ID, so the checkboxes stay ticked when names or short IDs came in.
            if (Plan.Containers.Count > 0)
                Ids = [.. Plan.Containers.Select(c => c.Id)];
            if (fillFile)
                Input = new StackInput { Name = Name, Compose = Plan.Content?.Compose ?? "", Env = "" };
        }
        catch (Exception ex) when (EngineFailures.IsFailure(ex, cancellationToken))
        {
            Error = $"Couldn't read the containers: {EngineFailures.Describe(ex, Connection)}";
        }
    }
}
