using Microsoft.AspNetCore.Mvc;
using Sockless.Port.Access;
using Sockless.Port.Engines;
using Sockless.Port.Stacks;
using Sockless.Port.Web.Infrastructure;

namespace Sockless.Port.Web.Pages.Engine.Stacks;

/// <summary>
/// The host folders a Compose stack's containers bind-mount, turned into volumes of the stack: choose
/// them and name the volumes, then a job of the stack copies each folder into its volume, changes the
/// compose file and deploys (<see cref="BindConversions"/>). Operators only.
/// </summary>
public sealed class BindMountsModel(EngineConnections connections, StackStore store, StackJobs jobs, BindConversions conversions)
    : StackPageModel(connections, store, jobs)
{
    /// <summary>Only for changing things, like the stack's files.</summary>
    protected override EndpointPermission ReadPermission => EndpointPermission.Operate;

    /// <summary>A host folder in the form: whether it's chosen, and the volume's name.</summary>
    public sealed class Row
    {
        public string HostPath { get; set; } = "";
        public bool Selected { get; set; }
        public string Volume { get; set; } = "";
    }

    [BindProperty]
    public List<Row> Rows { get; set; } = [];

    public BindConversionPlan? Plan { get; private set; }

    public string? CheckError { get; private set; }

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        await CheckAsync(cancellationToken);
        Rows = [.. (Plan?.Folders ?? []).Select(f => new Row { HostPath = f.HostPath, Selected = f.CanConvert, Volume = f.Volume })];
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken cancellationToken)
    {
        AuditTrail.Action(HttpContext, "Stacks: bind mounts to volumes");
        var choices = Rows.Where(r => r.Selected && !string.IsNullOrWhiteSpace(r.HostPath)).Select(r => new BindChoice(r.HostPath, r.Volume ?? "")).ToList();
        AuditTrail.Target(HttpContext, $"{StackName}: {string.Join(", ", choices.Select(c => $"{c.HostPath} into {c.Volume}"))}");
        try
        {
            var (_, chosen) = await conversions.StartAsync(Connection, StackName, choices, cancellationToken);
            Flash.Success(TempData, $"Copying {(chosen.Count == 1 ? "the folder" : $"{chosen.Count} folders")} into volumes of {StackName}. Follow it here.");
            return RedirectToPage("/Engine/Stacks/Detail", new { endpointId = EndpointId, stackName = StackName });
        }
        catch (StackJobRejectedException ex)
        {
            Flash.Error(TempData, ex.Message);
        }
        catch (Exception ex) when (EngineFailures.IsFailure(ex, cancellationToken))
        {
            Flash.Error(TempData, EngineFailures.Describe(ex, Connection));
        }
        // As a flash, so the audit entry records the refusal; the layout shows it on this page. The choices stay as posted.
        await CheckAsync(cancellationToken);
        return Page();
    }

    private async Task CheckAsync(CancellationToken cancellationToken)
    {
        try
        {
            Plan = await conversions.CheckAsync(Connection, StackName, cancellationToken);
        }
        catch (Exception ex) when (EngineFailures.IsFailure(ex, cancellationToken))
        {
            CheckError = $"Couldn't read the stack's containers: {EngineFailures.Describe(ex, Connection)}";
        }
    }
}
