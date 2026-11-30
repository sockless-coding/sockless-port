using Microsoft.AspNetCore.Mvc;
using Sockless.Port.Access;
using Sockless.Port.Engines;
using Sockless.Port.Volumes;
using Sockless.Port.Web.Infrastructure;

namespace Sockless.Port.Web.Pages.Engine.Containers;

/// <summary>A container's volumes, snapshotted and backed up together, and the sets taken (<see cref="VolumeSetActions"/>).</summary>
public sealed class BackupsModel(EngineConnections connections, VolumeSetActions actions) : ContainerPageModel(connections)
{
    /// <summary>Copies hold the volumes' files: operators only, like the files.</summary>
    protected override EndpointPermission ReadPermission => EndpointPermission.Operate;

    public VolumeSetsView? View { get; private set; }

    /// <summary>Copies are marked with the container's name, which a recreated container keeps.</summary>
    public VolumeGroup Group => new(VolumeGroupKind.Container, DisplayName);

    private IReadOnlyList<string> Volumes => Container is { } container ? VolumeSets.OfContainer(container) : [];

    public async Task OnGetAsync(CancellationToken cancellationToken) => View = await LoadViewAsync(cancellationToken);

    public async Task<IActionResult> OnGetSetsAsync(CancellationToken cancellationToken) =>
        Partial("_VolumeSets", await LoadViewAsync(cancellationToken));

    public IActionResult OnPostTake(string? kind, bool stopContainers)
    {
        actions.Take(this, Group, Volumes, kind, stopContainers, Container is null ? Error ?? "The engine is offline, so nothing was changed." : null);
        return Back();
    }

    public async Task<IActionResult> OnPostRestoreAsync(string? kind, string? stamp, bool snapshotFirst, bool stopContainers, CancellationToken cancellationToken)
    {
        await actions.RestoreAsync(this, Group, kind, stamp, snapshotFirst, stopContainers, cancellationToken);
        return Back();
    }

    public async Task<IActionResult> OnPostDeleteAsync(string? kind, string? stamp, CancellationToken cancellationToken)
    {
        await actions.DeleteAsync(this, Group, kind, stamp, cancellationToken);
        return Back();
    }

    private RedirectToPageResult Back() => RedirectToPage("/Engine/Containers/Backups", new { endpointId = EndpointId, containerId = ContainerId });

    private Task<VolumeSetsView> LoadViewAsync(CancellationToken cancellationToken) =>
        actions.ViewAsync(this, Group, Volumes, VolumeSetActions.BindMounts(Container?.Mounts ?? []), unsupported: null,
            "/Engine/Containers/Backups", new { endpointId = EndpointId, containerId = ContainerId }, cancellationToken);
}
