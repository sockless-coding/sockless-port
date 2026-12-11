using Sockless.Port.Engines;
using Sockless.Port.Volumes;

namespace Sockless.Port.Web.Infrastructure;

/// <summary>What a stack's or a container's <em>Snapshots and backups</em> tab shows (<c>_VolumeSets</c>).</summary>
/// <param name="Volumes">The group's volumes now.</param>
/// <param name="RunningUsers">Running containers that use any of them.</param>
/// <param name="BindMounts">Host folders mounted into its containers, which aren't copied.</param>
/// <param name="Unsupported">Why nothing can be taken here, when it can't.</param>
/// <param name="Page">The page its forms post to, with <paramref name="RouteValues"/>.</param>
public sealed record VolumeSetsView(int EndpointId, VolumeGroup Group, IReadOnlyList<string> Volumes, IReadOnlyList<VolumeSet> Sets, IReadOnlyList<string> BusyVolumes,
    IReadOnlyList<string> RunningUsers, IReadOnlyList<string> BindMounts, string? Unsupported, string? Error, bool Online, bool Encrypted, DateTimeOffset Now,
    string Page, object RouteValues)
{
    public bool Busy => BusyVolumes.Count > 0;

    /// <summary>Where the host folders can be turned into volumes (a managed Compose stack's), when they can.</summary>
    public string? BindMountsUrl { get; init; }
}

/// <summary>
/// The tab's loading and its posts, shared by the stack's and the container's pages: take a set,
/// restore one over its volumes, delete one. The copies run as background work (<see cref="VolumeJobs"/>).
/// </summary>
public sealed class VolumeSetActions(VolumeSets sets, VolumeJobs jobs, Backup.ScheduledBackups dataBackups, TimeProvider time)
{
    public const string Snapshots = "snapshots";
    public const string Backups = "backups";

    public async Task<VolumeSetsView> ViewAsync(EndpointPageModel page, VolumeGroup group, IReadOnlyList<string> volumes, IReadOnlyList<string> bindMounts,
        string? unsupported, string pageName, object routeValues, CancellationToken cancellationToken)
    {
        IReadOnlyList<VolumeSet> list = [];
        IReadOnlyList<string> running = [];
        string? error = null;
        try
        {
            list = await sets.ListAsync(page.Client, page.EndpointId, group, cancellationToken);
            if (page.Client is { } client && volumes.Count > 0)
            {
                var usage = VolumeUsage.ByVolume(await client.ListContainersAsync(all: true, cancellationToken));
                running = [.. volumes.SelectMany(v => usage[v]).Select(u => u.Container)
                    .Where(c => c.State is "running" or "restarting" or "paused").Select(c => c.DisplayName).Distinct()];
            }
        }
        catch (Exception ex) when (EngineFailures.IsFailure(ex, cancellationToken))
        {
            error = EngineFailures.Describe(ex, page.Connection);
        }
        var busy = volumes.Concat(list.SelectMany(s => s.Items.Select(i => i.Volume))).Distinct(StringComparer.Ordinal)
            .Where(v => jobs.IsBusy(page.EndpointId, v)).ToList();
        return new VolumeSetsView(page.EndpointId, group, volumes, list, busy, running, bindMounts, unsupported, error, page.Client is not null,
            (await dataBackups.GetAsync(cancellationToken)).Encrypted, time.GetUtcNow(), pageName, routeValues);
    }

    /// <param name="kind"><see cref="Snapshots"/> or <see cref="Backups"/>.</param>
    /// <param name="refusal">Why the page refuses (offline, busy), audited as the outcome.</param>
    public void Take(EndpointPageModel page, VolumeGroup group, IReadOnlyList<string> volumes, string? kind, bool stopContainers, string? refusal = null)
    {
        AuditTrail.Action(page.HttpContext, $"{Area(group)}: {(kind == Snapshots ? "snapshot volumes" : "back up volumes")}");
        AuditTrail.Target(page.HttpContext, volumes.Count == 0 ? group.Name : $"{group.Name} ({string.Join(", ", volumes)})");
        if (refusal is not null)
        {
            Flash.Error(page.TempData, refusal);
            return;
        }
        if (kind is not (Snapshots or Backups))
        {
            Flash.Error(page.TempData, "Choose snapshots or a backup.");
            return;
        }
        try
        {
            jobs.StartGroupCopy(page.Connection, group, volumes, kind == Snapshots, stopContainers, page.Access.UserName);
            Flash.Success(page.TempData, $"{(kind == Snapshots ? "Taking snapshots of" : "Backing up")} the volumes of {group.Description}. They're listed below when it's done.");
        }
        catch (VolumeJobRejectedException ex)
        {
            Flash.Error(page.TempData, ex.Message);
        }
    }

    public async Task RestoreAsync(EndpointPageModel page, VolumeGroup group, string? kind, string? stamp, bool snapshotFirst, bool stopContainers,
        CancellationToken cancellationToken, string? refusal = null)
    {
        AuditTrail.Action(page.HttpContext, $"{Area(group)}: restore volumes");
        AuditTrail.Target(page.HttpContext, $"{group.Name}: {kind} of {stamp}");
        if (refusal is not null)
        {
            Flash.Error(page.TempData, refusal);
            return;
        }
        if (await FindAsync(page, group, kind, stamp, cancellationToken) is not { } set)
            return;
        try
        {
            jobs.StartGroupRestore(page.Connection, group, set, snapshotFirst, stopContainers, page.Access.UserName);
            Flash.Success(page.TempData, $"Restoring the volumes of {group.Description}. The list of background tasks shows how it goes.");
        }
        catch (VolumeJobRejectedException ex)
        {
            Flash.Error(page.TempData, ex.Message);
        }
    }

    public async Task DeleteAsync(EndpointPageModel page, VolumeGroup group, string? kind, string? stamp, CancellationToken cancellationToken)
    {
        AuditTrail.Action(page.HttpContext, $"{Area(group)}: delete volume copies");
        AuditTrail.Target(page.HttpContext, $"{group.Name}: {kind} of {stamp}");
        if (await FindAsync(page, group, kind, stamp, cancellationToken) is not { } set)
            return;
        var result = await jobs.DeleteSetAsync(page.Connection, set, cancellationToken);
        if (result.Error is { } error)
            Flash.Error(page.TempData, error);
        else
            Flash.Success(page.TempData, result.Summary);
    }

    private async Task<VolumeSet?> FindAsync(EndpointPageModel page, VolumeGroup group, string? kind, string? stamp, CancellationToken cancellationToken)
    {
        var setKind = kind switch { Snapshots => VolumeSetKind.Snapshots, Backups => VolumeSetKind.Backups, _ => (VolumeSetKind?)null };
        if (setKind is VolumeSetKind.Snapshots && page.Client is null)
        {
            Flash.Error(page.TempData, $"{page.Connection.Name} is offline, so its snapshots can't be read. Try again once it's back.");
            return null;
        }
        IReadOnlyList<VolumeSet> list;
        try
        {
            list = await sets.ListAsync(setKind == VolumeSetKind.Snapshots ? page.Client : null, page.EndpointId, group, cancellationToken);
        }
        catch (Exception ex) when (EngineFailures.IsFailure(ex, cancellationToken))
        {
            Flash.Error(page.TempData, EngineFailures.Describe(ex, page.Connection));
            return null;
        }
        if (list.FirstOrDefault(s => s.Kind == setKind && s.Stamp == stamp) is { } set)
            return set;
        Flash.Error(page.TempData, "Those copies aren't there any more.");
        return null;
    }

    /// <summary>The audit log's area: the page's folder.</summary>
    private static string Area(VolumeGroup group) => group.Kind == VolumeGroupKind.Stack ? "Stacks" : "Containers";

    /// <summary>Host folders mounted into containers: they aren't volumes, so they aren't copied.</summary>
    public static IReadOnlyList<string> BindMounts(IEnumerable<Docker.Models.MountPoint> mounts) =>
        [.. mounts.Where(m => m.Type == "bind" && !string.IsNullOrEmpty(m.Source)).Select(m => m.Source!).Distinct(StringComparer.Ordinal)];
}
