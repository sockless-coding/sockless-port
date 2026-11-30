using Microsoft.AspNetCore.Mvc;
using Sockless.Port.Access;
using Sockless.Port.Backup;
using Sockless.Port.Engines;
using Sockless.Port.Maintenance;
using Sockless.Port.Volumes;
using Sockless.Port.Web.Infrastructure;

namespace Sockless.Port.Web.Pages.Engine.Volumes;

/// <summary>
/// A volume's snapshots (volumes on the same engine) and backups (archives in the backup folder):
/// take them, restore them (on <see cref="RestoreModel"/>), download and delete them, and, for
/// administrators, schedule them. The copies run as background work (<see cref="VolumeJobs"/>).
/// </summary>
public sealed class BackupsModel(EngineConnections connections, VolumeBrowser browser, VolumeSnapshots snapshots, VolumeBackups backups,
    VolumeSchedules schedules, VolumeJobs jobs, MaintenanceLog log, ScheduledBackups dataBackups, TimeProvider time) : VolumePageModel(connections, browser)
{
    /// <summary>Snapshots and backups hold the volume's files: operators only, like the file browser.</summary>
    protected override EndpointPermission ReadPermission => EndpointPermission.Operate;

    /// <summary>A removed volume's backups and snapshots can still be restored.</summary>
    protected override bool AllowMissing => true;

    public IReadOnlyList<VolumeSnapshot> Snapshots { get; private set; } = [];

    public IReadOnlyList<VolumeBackupFile> BackupFiles { get; private set; } = [];

    /// <summary>Where the backups go; shown to administrators.</summary>
    public string BackupFolder { get; private set; } = "";

    /// <summary>A backup passphrase is stored, so backups are encrypted.</summary>
    public bool Encrypted { get; private set; }

    /// <summary>The volume is itself a snapshot of this one.</summary>
    public string? SnapshotOf => VolumeSnapshots.SnapshotOf(Volume?.Labels);

    public bool Busy => jobs.IsBusy(EndpointId, VolumeName);

    /// <summary>The volume is there (or its endpoint is offline) and isn't a snapshot: it can have a schedule.</summary>
    public bool CanSchedule => !Missing && SnapshotOf is null && Error is null;

    /// <summary>Containers using the volume that are running now.</summary>
    public IReadOnlyList<string> RunningUsers => [.. UsedBy.Where(u => u.Container.State is "running" or "restarting" or "paused")
        .Select(u => u.Container.DisplayName).Distinct()];

    public VolumeSchedule? Schedule { get; private set; }

    public MaintenanceRun? LastSnapshotRun { get; private set; }

    public MaintenanceRun? LastBackupRun { get; private set; }

    public DateTimeOffset? NextSnapshot { get; private set; }

    public DateTimeOffset? NextBackup { get; private set; }

    public DateTimeOffset Now { get; private set; }

    public string? ListError { get; private set; }

    // The schedule form (administrators).
    [BindProperty]
    public int SnapshotIntervalHours { get; set; }

    [BindProperty]
    public int SnapshotKeep { get; set; } = VolumeSchedules.DefaultKeep;

    [BindProperty]
    public int BackupIntervalHours { get; set; }

    [BindProperty]
    public int BackupKeep { get; set; } = VolumeSchedules.DefaultKeep;

    [BindProperty]
    public bool ScheduleStopContainers { get; set; } = true;

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        await LoadListsAsync(cancellationToken);
        await LoadScheduleAsync(fillForm: true, cancellationToken);
    }

    /// <summary>htmx refresh of the lists on engine events and background work.</summary>
    public async Task<IActionResult> OnGetListsAsync(CancellationToken cancellationToken)
    {
        await LoadListsAsync(cancellationToken);
        return Partial("_VolumeCopies", this);
    }

    public IActionResult OnPostSnapshot(bool stopContainers) => Start(() =>
    {
        jobs.StartSnapshot(Connection, VolumeName, stopContainers, UserName);
        return $"Taking a snapshot of {ShortName(VolumeName)}. It's listed below when it's done.";
    });

    public IActionResult OnPostBackup(bool stopContainers) => Start(() =>
    {
        jobs.StartBackup(Connection, VolumeName, stopContainers, UserName);
        return $"Backing up {ShortName(VolumeName)}. It's listed below when it's done.";
    });

    public async Task<IActionResult> OnPostDeleteSnapshotAsync(string snapshot, CancellationToken cancellationToken)
    {
        AuditTrail.Target(HttpContext, snapshot);
        if (jobs.IsBusy(EndpointId, VolumeName))
        {
            Flash.Error(TempData, BusyMessage);
            return Back();
        }
        if (Client is { } client && !(await snapshots.ListAsync(client, VolumeName, cancellationToken)).Any(s => s.Name == snapshot))
        {
            Flash.Error(TempData, $"{snapshot} isn't a snapshot of {ShortName(VolumeName)}.");
            return Back();
        }
        await TryEngineAsync(c => VolumeSnapshots.RemoveAsync(c, snapshot, cancellationToken), $"Removed the snapshot {snapshot}.");
        return Back();
    }

    /// <summary>A backup file. A post, so it's in the audit log and no link can start one.</summary>
    public async Task<IActionResult> OnPostDownloadAsync(string file, CancellationToken cancellationToken)
    {
        AuditTrail.Target(HttpContext, $"{VolumeName}/{file}");
        if (await backups.OpenAsync(EndpointId, VolumeName, file, cancellationToken) is not { } stream)
        {
            Flash.Error(TempData, $"There's no backup called {file} any more.");
            return Back();
        }
        Response.Headers.CacheControl = "no-store";
        return File(stream, "application/octet-stream", $"{VolumeName}-{file}");
    }

    public async Task<IActionResult> OnPostDeleteBackupAsync(string file, CancellationToken cancellationToken)
    {
        AuditTrail.Target(HttpContext, $"{VolumeName}/{file}");
        if (jobs.IsBusy(EndpointId, VolumeName))
            Flash.Error(TempData, BusyMessage);
        else if (await backups.DeleteAsync(EndpointId, VolumeName, file, cancellationToken))
            Flash.Success(TempData, $"Deleted the backup {file}.");
        else
            Flash.Error(TempData, $"There's no backup called {file} any more.");
        return Back();
    }

    /// <summary>Saves the volume's schedule. Administrators only: backups fill the backup folder they chose.</summary>
    public async Task<IActionResult> OnPostScheduleAsync(CancellationToken cancellationToken)
    {
        if (!Access.IsAdmin)
        {
            AuditTrail.Deny(HttpContext, "Only administrators schedule snapshots and backups.");
            return StatusCode(StatusCodes.Status403Forbidden);
        }
        if (!CanSchedule)
        {
            Flash.Error(TempData, Missing ? $"There's no volume called {ShortName(VolumeName)} any more." : $"{ShortName(VolumeName)} is a snapshot; snapshots aren't scheduled.");
            return Back();
        }
        var errors = await schedules.SaveAsync(EndpointId, VolumeName, SnapshotIntervalHours, SnapshotKeep, BackupIntervalHours, BackupKeep,
            ScheduleStopContainers, cancellationToken);
        if (errors.Count > 0)
        {
            foreach (var error in errors)
                ModelState.AddModelError(error.Field, error.Message);
            await LoadListsAsync(cancellationToken);
            await LoadScheduleAsync(fillForm: false, cancellationToken);
            return Page();
        }
        Flash.Success(TempData, SnapshotIntervalHours == 0 && BackupIntervalHours == 0
            ? $"{ShortName(VolumeName)} isn't snapshotted or backed up on a schedule any more."
            : $"Saved the schedule of {ShortName(VolumeName)}.");
        return Back();
    }

    private const string BusyMessage = "A snapshot, backup or restore of this volume is running. Wait for it to finish.";

    private string UserName => Access.UserName;

    private IActionResult Start(Func<string> start)
    {
        if (Volume is null)
        {
            Flash.Error(TempData, Error ?? $"{Connection.Name} is offline. Try again once it's back.");
            return Back();
        }
        if (SnapshotOf is { } of)
        {
            Flash.Error(TempData, $"This volume is a snapshot of {of}. Restore it into a new volume to work with it.");
            return Back();
        }
        try
        {
            Flash.Success(TempData, start());
        }
        catch (VolumeJobRejectedException ex)
        {
            Flash.Error(TempData, ex.Message);
        }
        return Back();
    }

    private RedirectToPageResult Back() => RedirectToPage("/Engine/Volumes/Backups", new { endpointId = EndpointId, volumeName = VolumeName });

    private async Task LoadListsAsync(CancellationToken cancellationToken)
    {
        Now = time.GetUtcNow();
        Encrypted = (await dataBackups.GetAsync(cancellationToken)).Encrypted;
        BackupFolder = await backups.FolderAsync(EndpointId, VolumeName, cancellationToken);
        BackupFiles = await backups.ListAsync(EndpointId, VolumeName, cancellationToken);
        if (Client is { } client && (Volume is not null || Missing))
        {
            try
            {
                Snapshots = await snapshots.ListAsync(client, VolumeName, cancellationToken);
            }
            catch (Exception ex) when (EngineFailures.IsFailure(ex, cancellationToken))
            {
                ListError = EngineFailures.Describe(ex, Connection);
            }
        }
    }

    private async Task LoadScheduleAsync(bool fillForm, CancellationToken cancellationToken)
    {
        Schedule = await schedules.GetAsync(EndpointId, VolumeName, cancellationToken);
        var snapshotRuns = (await log.LatestBySubjectAsync(MaintenanceTask.VolumeSnapshot, cancellationToken)).GetValueOrDefault((EndpointId, VolumeName));
        var backupRuns = (await log.LatestBySubjectAsync(MaintenanceTask.VolumeBackup, cancellationToken)).GetValueOrDefault((EndpointId, VolumeName));
        LastSnapshotRun = snapshotRuns.Latest;
        LastBackupRun = backupRuns.Latest;
        if (Schedule is { } schedule)
        {
            NextSnapshot = VolumeSchedules.Next(schedule.SnapshotIntervalHours, snapshotRuns.Latest, snapshotRuns.LastSucceeded, Now);
            NextBackup = VolumeSchedules.Next(schedule.BackupIntervalHours, backupRuns.Latest, backupRuns.LastSucceeded, Now);
        }
        if (fillForm && Schedule is { } saved)
        {
            SnapshotIntervalHours = saved.SnapshotIntervalHours;
            SnapshotKeep = saved.SnapshotKeep;
            BackupIntervalHours = saved.BackupIntervalHours;
            BackupKeep = saved.BackupKeep;
            ScheduleStopContainers = saved.StopContainers;
        }
    }
}
