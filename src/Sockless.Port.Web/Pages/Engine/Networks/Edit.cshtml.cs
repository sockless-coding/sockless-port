using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Sockless.Port.Access;
using Sockless.Port.Engines;
using Sockless.Port.Networks;
using Sockless.Port.Stacks;
using Sockless.Port.Web.Infrastructure;

namespace Sockless.Port.Web.Pages.Engine.Networks;

/// <summary>Changes a network's addresses and settings by making it again (<see cref="NetworkEdits"/>).</summary>
public sealed class EditModel(EngineConnections connections, NetworkEdits edits) : NetworkPageModel(connections)
{
    protected override EndpointPermission ReadPermission => EndpointPermission.Operate;

    /// <summary>The name and driver aren't taken from the form: containers refer to the network by its name.</summary>
    [BindProperty]
    public NetworkCreateSpec Input { get; set; } = new();

    /// <summary>Also write the addresses into the stack's compose file.</summary>
    [BindProperty]
    public bool UpdateStack { get; set; }

    /// <summary>Why the network can't be edited.</summary>
    public string? Problem { get; private set; }

    /// <summary>The stack that made the network. Only its addresses are edited here; its file has the rest.</summary>
    public string? Stack { get; private set; }

    /// <summary>Why that stack's file can't be changed here.</summary>
    public string? StackProblem { get; private set; }

    public string? Failure { get; private set; }

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        if (Network is null)
            return;
        await LoadEditAsync(cancellationToken);
        Input = NetworkEdits.SpecOf(Network);
        UpdateStack = Stack is not null && StackProblem is null;
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken cancellationToken)
    {
        if (Client is not { } client || Network is null)
        {
            Failure = Error is null ? "The engine is offline, so nothing was changed." : null;
            ModelState.AddModelError("", Failure ?? Error!);
            return Page();
        }
        await LoadEditAsync(cancellationToken);
        if (Problem is not null)
        {
            ModelState.AddModelError("", Problem);
            return Page();
        }

        Input.Name = Network.Name;
        Input.Driver = Network.Driver ?? "";
        ModelState.Remove($"{nameof(Input)}.{nameof(Input.Name)}");
        ModelState.Remove($"{nameof(Input)}.{nameof(Input.Driver)}");
        if (Stack is not null)
            Input.EnableIpv6 = Network.EnableIpv6;
        var (request, errors) = NetworkCreateSpecBuilder.Build(Input, [Input.Driver]);
        foreach (var error in errors)
            ModelState.AddModelError($"{nameof(Input)}.{error.Field}", error.Message);
        if (request is null)
            return Page();

        try
        {
            var outcome = await edits.ApplyAsync(Connection, client, Network.Id, request, UpdateStack && Stack is not null && StackProblem is null,
                User.Identity?.Name, cancellationToken);
            if (outcome.Error is { } problem)
                Flash.Error(TempData, outcome.Message is null || problem.StartsWith(outcome.Message, StringComparison.Ordinal) ? problem : $"{outcome.Message} {problem}");
            else
                Flash.Success(TempData, outcome.Message!);
            return outcome.NetworkId is { } id
                ? RedirectToPage("/Engine/Networks/Detail", new { endpointId = EndpointId, networkId = id })
                : RedirectToPage("/Engine/Networks/Index", new { endpointId = EndpointId });
        }
        catch (NetworkEditException ex) when (ex.Field is { } field)
        {
            ModelState.AddModelError($"{nameof(Input)}.{field}", ex.Message);
        }
        catch (NetworkEditException ex)
        {
            Failure = ex.Message;
        }
        catch (ComposeEditException ex)
        {
            Failure = $"Nothing was changed. {ex.Message} To change only the network, leave the compose file out.";
        }
        catch (Exception ex) when (EngineFailures.IsFailure(ex, cancellationToken))
        {
            Failure = EngineFailures.Describe(ex, Connection);
        }
        if (Failure is not null)
            ModelState.AddModelError("", Failure);
        return Page();
    }

    private async Task LoadEditAsync(CancellationToken cancellationToken)
    {
        if (Client is not { } client || Network is null)
            return;
        try
        {
            Problem = await edits.ProblemAsync(Connection, client, Network, JsonNode.Parse(InspectJson!)!.AsObject(), Attached, cancellationToken);
            if (await edits.LinkAsync(EndpointId, Network, cancellationToken) is { } link)
                (Stack, StackProblem) = link;
        }
        catch (Exception ex) when (EngineFailures.IsFailure(ex, cancellationToken))
        {
            Problem = EngineFailures.Describe(ex, Connection);
        }
    }
}
