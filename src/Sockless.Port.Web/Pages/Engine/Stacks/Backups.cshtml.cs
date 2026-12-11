using Microsoft.AspNetCore.Mvc;
using Sockless.Port.Access;
using Sockless.Port.Engines;
using Sockless.Port.Stacks;
using Sockless.Port.Volumes;
using Sockless.Port.Web.Infrastructure;

namespace Sockless.Port.Web.Pages.Engine.Stacks;

/// <summary>
/// A Compose stack's volumes (those its containers mount, and those Compose made for it),
/// snapshotted and backed up together, and the sets taken (<see cref="VolumeSetActions"/>).
/// </summary>
public sealed class BackupsModel(EngineConnections connections, StackStore store, StackJobs jobs, VolumeSetActions actions)
    : StackPageModel(connections, store, jobs)
{
    /// <summary>Copies hold the volumes' files: operators only, like the stack's files.</summary>
    protected override EndpointPermission ReadPermission => EndpointPermission.Operate;

    public VolumeSetsView? View { get; private set; }

    public VolumeGroup Group => new(VolumeGroupKind.Stack, StackName);

    /// <summary>Why nothing can be taken: a swarm stack's volumes are on every node its tasks run on.</summary>
    public string? Unsupported => IsSwarm
        ? "A swarm stack's volumes are on the nodes its tasks run on, so they aren't copied from here. Snapshot or back up each volume from its own page on the node's endpoint."
        : null;

    public async Task OnGetAsync(CancellationToken cancellationToken) => View = await LoadViewAsync(cancellationToken);

    public async Task<IActionResult> OnGetSetsAsync(CancellationToken cancellationToken) =>
        Partial("_VolumeSets", await LoadViewAsync(cancellationToken));

    public async Task<IActionResult> OnPostTakeAsync(string? kind, bool stopContainers, CancellationToken cancellationToken)
    {
        var refusal = Refused();
        actions.Take(this, Group, refusal is null ? await VolumesAsync(cancellationToken) : [], kind, stopContainers, refusal);
        return Back();
    }

    public async Task<IActionResult> OnPostRestoreAsync(string? kind, string? stamp, bool snapshotFirst, bool stopContainers, CancellationToken cancellationToken)
    {
        await actions.RestoreAsync(this, Group, kind, stamp, snapshotFirst, stopContainers, cancellationToken, Refused());
        return Back();
    }

    public async Task<IActionResult> OnPostDeleteAsync(string? kind, string? stamp, CancellationToken cancellationToken)
    {
        await actions.DeleteAsync(this, Group, kind, stamp, cancellationToken);
        return Back();
    }

    private string? Refused() =>
        Unsupported ?? (Client is null ? "The engine is offline, so nothing was changed."
            : IsBusy ? "The stack is busy with a job. Wait for it to finish, so it doesn't start containers while their volumes are copied." : null);

    private RedirectToPageResult Back() => RedirectToPage("/Engine/Stacks/Backups", new { endpointId = EndpointId, stackName = StackName });

    private async Task<IReadOnlyList<string>> VolumesAsync(CancellationToken cancellationToken) =>
        Client is { } client && !IsSwarm ? VolumeSets.OfStack(StackName, Project.Containers, await client.ListVolumesAsync(cancellationToken)) : [];

    private async Task<VolumeSetsView> LoadViewAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<string> volumes = [];
        try
        {
            volumes = await VolumesAsync(cancellationToken);
        }
        catch (Exception ex) when (EngineFailures.IsFailure(ex, cancellationToken))
        {
            // The view says the engine failed when it lists the sets.
        }
        var view = await actions.ViewAsync(this, Group, volumes, VolumeSetActions.BindMounts(Project.Containers.SelectMany(c => c.Mounts ?? [])), Unsupported,
            "/Engine/Stacks/Backups", new { endpointId = EndpointId, stackName = StackName }, cancellationToken);
        return IsManaged && !IsGit && !IsSwarm
            ? view with { BindMountsUrl = Url.Page("/Engine/Stacks/BindMounts", new { endpointId = EndpointId, stackName = StackName }) }
            : view;
    }
}
