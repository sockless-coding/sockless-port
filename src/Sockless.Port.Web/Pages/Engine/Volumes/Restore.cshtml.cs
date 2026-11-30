using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Sockless.Port.Access;
using Sockless.Port.Engines;
using Sockless.Port.Volumes;
using Sockless.Port.Web.Infrastructure;

namespace Sockless.Port.Web.Pages.Engine.Volumes;

/// <summary>
/// Restores a snapshot or a backup of a volume: over the volume's own contents (optionally
/// taking a snapshot first, so it can be undone), or into a new volume, which for a backup can
/// be on another endpoint the user operates. Runs in the background (<see cref="VolumeJobs"/>).
/// </summary>
public sealed class RestoreModel(EngineConnections connections, VolumeBrowser browser, VolumeSnapshots snapshots, VolumeBackups backups, VolumeJobs jobs,
    TimeProvider time) : VolumePageModel(connections, browser)
{
    public const string Replace = "replace";
    public const string New = "new";

    /// <summary>Snapshots and backups hold the volume's files: operators only, like the file browser.</summary>
    protected override EndpointPermission ReadPermission => EndpointPermission.Operate;

    /// <summary>A removed volume's backups and snapshots can still be restored, into a new volume.</summary>
    protected override bool AllowMissing => true;

    /// <summary>The volume is there to restore over: online, not removed, and not a snapshot itself.</summary>
    public bool CanReplace => Volume is not null && VolumeSnapshots.SnapshotOf(Volume.Labels) is null;

    [BindProperty(SupportsGet = true)]
    public string? Snapshot { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Backup { get; set; }

    /// <summary><see cref="Replace"/> or <see cref="New"/>.</summary>
    [BindProperty]
    public string Target { get; set; } = Replace;

    [BindProperty]
    public string? NewName { get; set; }

    [BindProperty]
    public int? TargetEndpointId { get; set; }

    [BindProperty]
    public bool SnapshotFirst { get; set; } = true;

    [BindProperty]
    public bool StopContainers { get; set; } = true;

    public VolumeSnapshot? SourceSnapshot { get; private set; }

    public VolumeBackupFile? SourceBackup { get; private set; }

    /// <summary>What's restored, for people: "the snapshot web-snapshot-20261130-120000".</summary>
    public string SourceText => SourceSnapshot is { } s ? $"the snapshot {s.Name}" : SourceBackup is { } b ? $"the backup {b.Name}" : "nothing";

    /// <summary>Where a new volume may go: this endpoint for a snapshot; for a backup, every online endpoint the user operates.</summary>
    public IReadOnlyList<EngineConnection> Endpoints { get; private set; } = [];

    /// <summary>Why the source can't be restored, when it can't.</summary>
    public string? SourceError { get; private set; }

    public DateTimeOffset Now { get; private set; }

    public IReadOnlyList<string> RunningUsers => [.. UsedBy.Where(u => u.Container.State is "running" or "restarting" or "paused")
        .Select(u => u.Container.DisplayName).Distinct()];

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (await LoadSourceAsync(cancellationToken) is { } result)
            return result;
        // A removed volume comes back under its own name.
        NewName ??= Missing ? VolumeName : $"{VolumeName}-restored-{Now.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}";
        TargetEndpointId ??= Endpoints.FirstOrDefault()?.Id ?? EndpointId;
        if (!CanReplace)
            Target = New;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken cancellationToken)
    {
        if (await LoadSourceAsync(cancellationToken) is { } result)
            return result;
        AuditTrail.Target(HttpContext, Target == New ? $"{SourceText} into {NewName}" : $"{SourceText} into {VolumeName}");
        if (SourceError is not null)
        {
            ModelState.AddModelError("", SourceError);
            return Page();
        }
        if (Target != New && !CanReplace)
        {
            ModelState.AddModelError(nameof(Target), Missing
                ? $"{ShortName(VolumeName)} was removed, so there's nothing to replace. Restore into a new volume (it can have the same name)."
                : $"{ShortName(VolumeName)} can't be read on {Connection.Name} now. Restore into a new volume, or try again once it's back.");
            return Page();
        }

        VolumeRestoreTarget target;
        if (Target == New)
        {
            var endpointId = SourceSnapshot is not null ? EndpointId : TargetEndpointId ?? EndpointId;
            if (Endpoints.FirstOrDefault(e => e.Id == endpointId) is not { } endpoint)
            {
                if (endpointId != EndpointId && Connections.Get(endpointId) is not null && !Access.Can(endpointId, EndpointPermission.Operate))
                    AuditTrail.Deny(HttpContext, "Restoring onto that endpoint needs the operator role there.");
                ModelState.AddModelError(nameof(TargetEndpointId), "Choose an endpoint from the list.");
                return Page();
            }
            NewName = NewName?.Trim();
            if (string.IsNullOrEmpty(NewName) || !VolumeCreateSpecBuilder.VolumeName().IsMatch(NewName))
            {
                ModelState.AddModelError(nameof(NewName), "Use letters, digits, '_', '.' or '-', at least two characters, starting with a letter or digit.");
                return Page();
            }
            target = new IntoNewVolume(endpoint, NewName);
        }
        else
        {
            target = new ReplaceContents(SnapshotFirst);
        }

        try
        {
            jobs.StartRestore(Connection, VolumeName, SourceSnapshot is { } s ? new RestoreFromSnapshot(s.Name) : new RestoreFromBackup(SourceBackup!.Name), target,
                StopContainers, Access.UserName);
        }
        catch (VolumeJobRejectedException ex)
        {
            ModelState.AddModelError("", ex.Message);
            return Page();
        }
        Flash.Success(TempData, target is IntoNewVolume(var into, var newName)
            ? $"Restoring {SourceText} into the new volume {newName}{(into.Id != EndpointId ? $" on {into.Name}" : "")}. The list of background tasks shows how it goes."
            : $"Restoring {SourceText} into {ShortName(VolumeName)}. The list of background tasks shows how it goes.");
        return RedirectToPage("/Engine/Volumes/Backups", new { endpointId = EndpointId, volumeName = VolumeName });
    }

    /// <returns>A result when the request names no source, or both.</returns>
    private async Task<IActionResult?> LoadSourceAsync(CancellationToken cancellationToken)
    {
        Now = time.GetUtcNow();
        if (string.IsNullOrEmpty(Snapshot) == string.IsNullOrEmpty(Backup))
            return RedirectToPage("/Engine/Volumes/Backups", new { endpointId = EndpointId, volumeName = VolumeName });

        if (Backup is { Length: > 0 } file)
        {
            SourceBackup = (await backups.ListAsync(EndpointId, VolumeName, cancellationToken)).FirstOrDefault(f => f.Name == file);
            if (SourceBackup is null)
                return NotFound();
            Endpoints = [.. Connections.All.Where(c => c.Client is not null && Access.Can(c.Id, EndpointPermission.Operate)).OrderBy(c => c.Id != EndpointId)
                .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)];
        }
        else if (Client is { } client && (Volume is not null || Missing))
        {
            try
            {
                SourceSnapshot = (await snapshots.ListAsync(client, VolumeName, cancellationToken)).FirstOrDefault(s => s.Name == Snapshot);
                if (SourceSnapshot is null)
                    return NotFound();
                Endpoints = [Connection];
            }
            catch (Exception ex) when (EngineFailures.IsFailure(ex, cancellationToken))
            {
                SourceError = EngineFailures.Describe(ex, Connection);
            }
        }
        else
        {
            SourceError = Error ?? $"{Connection.Name} is offline, so its snapshots can't be read. Try again once it's back.";
        }
        if (VolumeSnapshots.SnapshotOf(Volume?.Labels) is { } of)
            SourceError = $"This volume is a snapshot of {of}; restore from {of}'s page.";
        return null;
    }
}
