using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Sockless.Port.Audit;
using Sockless.Port.Backup;
using Sockless.Port.Containers;
using Sockless.Port.Docker;
using Sockless.Port.Docker.Models;
using Sockless.Port.Engines;
using Sockless.Port.Maintenance;
using Sockless.Port.Work;

namespace Sockless.Port.Volumes;

/// <summary>What a restore reads from.</summary>
public closed record VolumeRestoreSource;

/// <summary>A snapshot of the volume, on the volume's endpoint.</summary>
public sealed record RestoreFromSnapshot(string Snapshot) : VolumeRestoreSource;

/// <summary>A backup of the volume in the backup folder (a file name from <see cref="VolumeBackups.ListAsync"/>).</summary>
public sealed record RestoreFromBackup(string File) : VolumeRestoreSource;

/// <summary>Where a restore writes.</summary>
public closed record VolumeRestoreTarget;

/// <summary>Over the volume's own contents, which are deleted first.</summary>
/// <param name="SnapshotFirst">Take a snapshot of the volume before, so the restore can be undone.</param>
public sealed record ReplaceContents(bool SnapshotFirst) : VolumeRestoreTarget;

/// <summary>Into a new volume, on the same endpoint or (from a backup) another one.</summary>
public sealed record IntoNewVolume(EngineConnection Endpoint, string Name) : VolumeRestoreTarget;

/// <summary>A job couldn't start: the volume is busy, or the endpoint is offline.</summary>
public sealed class VolumeJobRejectedException(string message) : Exception(message);

/// <param name="Error">Null when it worked.</param>
/// <param name="ScheduleRemoved">The volume is gone, so the schedule that ran this was removed.</param>
public sealed record VolumeJobResult(string Summary, string? Error, bool ScheduleRemoved = false)
{
    public bool Succeeded => Error is null;
}

/// <summary>
/// Runs snapshots, backups and restores of volumes: one at a time per volume (the volumes a
/// restore writes count too), as background work. Running containers that use the volume can
/// be stopped while it's copied and are started again after, whatever happens; Sockless Port's
/// own container and swarm tasks (which swarm would replace) are left running. Pages start jobs
/// and return; the schedule awaits them, and records them in the maintenance history and the
/// audit log. Failures raise a task-failed alert.
/// </summary>
public sealed partial class VolumeJobs(VolumeSnapshots snapshots, VolumeBackups backups, VolumeSchedules schedules, MaintenanceLog log, AuditLog audit,
    TimeProvider time, ILogger<VolumeJobs> logger, WorkTracker? work = null, Notifications.Alerts? alerts = null) : IDisposable
{
    /// <summary>Progress lines go out at most this often (in bytes copied).</summary>
    private const long ProgressEvery = 64L * 1024 * 1024;

    private readonly ConcurrentDictionary<(int Endpoint, string Volume), bool> _busy = new();
    private readonly CancellationTokenSource _stopping = new();

    public bool IsBusy(int endpointId, string volume) => _busy.ContainsKey((endpointId, volume));

    /// <summary>Takes a snapshot in the background.</summary>
    /// <exception cref="VolumeJobRejectedException">The volume is busy, or the endpoint offline.</exception>
    public void StartSnapshot(EngineConnection connection, string volume, bool stopContainers, string by)
    {
        Claim(connection, volume);
        var title = $"Taking a snapshot of {Short(volume)}";
        var item = work?.Start(WorkKind.VolumeData, title, connection.Id, connection.Name, volume, by);
        _ = InBackgroundAsync(item, title, connection, volume, [(connection.Id, volume)], (log, token) =>
            SnapshotAsync(log, connection, volume, stopContainers, SnapshotReason.Manual, null, token));
    }

    /// <summary>Writes a backup in the background.</summary>
    /// <exception cref="VolumeJobRejectedException">The volume is busy, or the endpoint offline.</exception>
    public void StartBackup(EngineConnection connection, string volume, bool stopContainers, string by)
    {
        Claim(connection, volume);
        var title = $"Backing up {Short(volume)}";
        var item = work?.Start(WorkKind.VolumeData, title, connection.Id, connection.Name, volume, by);
        _ = InBackgroundAsync(item, title, connection, volume, [(connection.Id, volume)], (log, token) =>
            BackupAsync(log, connection, volume, stopContainers, null, token));
    }

    /// <summary>Restores a snapshot or a backup of <paramref name="volume"/> in the background.</summary>
    /// <exception cref="VolumeJobRejectedException">A volume is busy, an endpoint offline, or the target isn't allowed.</exception>
    public void StartRestore(EngineConnection connection, string volume, VolumeRestoreSource source, VolumeRestoreTarget target, bool stopContainers, string by)
    {
        var (targetConnection, targetVolume) = target switch
        {
            ReplaceContents => (connection, volume),
            IntoNewVolume(var endpoint, var name) => (endpoint, name),
        };
        if (source is RestoreFromSnapshot && targetConnection.Id != connection.Id)
            throw new VolumeJobRejectedException("A snapshot is on its volume's endpoint, so it restores there. Restore a backup to use another endpoint.");
        if (target is IntoNewVolume { Name: var newName } && !VolumeCreateSpecBuilder.VolumeName().IsMatch(newName))
            throw new VolumeJobRejectedException("Name the new volume with letters, digits, '_', '.' or '-' (at least two characters, starting with a letter or digit).");
        // A backup is on the server: it can go to another endpoint while its own is offline.
        Claim(connection, volume, requireOnline: source is RestoreFromSnapshot || target is ReplaceContents);
        if (targetConnection.Id != connection.Id || targetVolume != volume)
        {
            try
            {
                Claim(targetConnection, targetVolume);
            }
            catch
            {
                _busy.TryRemove((connection.Id, volume), out _);
                throw;
            }
        }
        var title = $"Restoring {Short(targetVolume)}";
        var item = work?.Start(WorkKind.VolumeData, title, targetConnection.Id, targetConnection.Name, targetVolume, by);
        _ = InBackgroundAsync(item, title, connection, volume, [(connection.Id, volume), (targetConnection.Id, targetVolume)], (log, token) =>
            RestoreAsync(log, connection, volume, source, target, stopContainers, token));
    }

    /// <summary>Runs a part of a volume's schedule now, and records it. Skipped (null) while the volume is busy.</summary>
    public async Task<VolumeJobResult?> RunScheduledAsync(EngineConnection connection, VolumeSchedule schedule, MaintenanceTask task, DateTimeOffset started,
        CancellationToken cancellationToken)
    {
        var volume = schedule.VolumeName;
        if (!_busy.TryAdd((connection.Id, volume), true))
            return null;
        var snapshot = task == MaintenanceTask.VolumeSnapshot;
        using var item = work?.Start(WorkKind.VolumeData, $"{(snapshot ? "Taking a snapshot of" : "Backing up")} {Short(volume)}", connection.Id, connection.Name,
            volume, MaintenanceTrigger.Schedule.By);
        try
        {
            var lines = Logger(item, volume, connection);
            var result = await GuardAsync(async () =>
            {
                try
                {
                    return snapshot
                        ? await SnapshotAsync(lines, connection, volume, schedule.StopContainers, SnapshotReason.Schedule, schedule.SnapshotKeep, cancellationToken)
                        : await BackupAsync(lines, connection, volume, schedule.StopContainers, schedule.BackupKeep, cancellationToken);
                }
                catch (DockerApiException ex) when (ex.IsNotFound && !cancellationToken.IsCancellationRequested)
                {
                    // The volume is gone: its schedule goes too, rather than failing every day.
                    await schedules.RemoveAsync(connection.Id, volume, CancellationToken.None);
                    return new("", $"The volume {volume} isn't on {connection.Name} any more, so its schedule was removed.", ScheduleRemoved: true);
                }
            }, connection, cancellationToken);

            if (result.Error is { } error)
                item?.Fail(error);
            else
                item?.Succeed(result.Summary);
            await log.RecordAsync(new MaintenanceRun
            {
                Task = task,
                EndpointId = connection.Id,
                EndpointName = connection.Name,
                Subject = volume,
                StartedAt = started,
                FinishedAt = time.GetUtcNow(),
                Outcome = result.Succeeded ? MaintenanceOutcome.Succeeded : MaintenanceOutcome.Failed,
                By = MaintenanceTrigger.Schedule.By,
                Summary = result.Error ?? result.Summary,
            });
            await audit.WriteAsync(new AuditRecord(null, MaintenanceTrigger.Schedule.By, snapshot ? "Volumes: snapshot" : "Volumes: backup", volume, connection.Id,
                connection.Name, result.Succeeded ? AuditOutcome.Succeeded : AuditOutcome.Failed, result.Error ?? result.Summary));
            if (result.Error is { } failure && alerts is not null)
                await alerts.TaskFailedAsync(connection, $"The scheduled {(snapshot ? "snapshot" : "backup")} of {Short(volume)} on {connection.Name} failed", failure,
                    PageLink(connection.Id, volume), CancellationToken.None);
            return result;
        }
        finally
        {
            _busy.TryRemove((connection.Id, volume), out _);
        }
    }

    /// <summary>
    /// Snapshots or backs up a stack's or a container's volumes together in the background:
    /// the containers using any of them are stopped once (when asked), and every copy is marked
    /// with the group and one time, so they restore as a set.
    /// </summary>
    /// <exception cref="VolumeJobRejectedException">A volume is busy, the endpoint offline, or there's nothing to copy.</exception>
    public void StartGroupCopy(EngineConnection connection, VolumeGroup group, IReadOnlyList<string> volumes, bool snapshot, bool stopContainers, string by)
    {
        if (volumes.Count == 0)
            throw new VolumeJobRejectedException($"{Capitalized(group.Description)} has no volumes to copy.");
        ClaimAll(connection, volumes, requireOnline: true);
        var title = $"{(snapshot ? "Taking snapshots of" : "Backing up")} {group.Description}";
        var item = work?.Start(WorkKind.VolumeData, title, connection.Id, connection.Name, GroupSubject(group), by);
        _ = InBackgroundAsync(item, title, connection, volumes[0], [.. volumes.Select(v => (connection.Id, v))], (log, token) =>
            GroupCopyAsync(log, connection, group, volumes, snapshot, stopContainers, token), GroupLink(connection.Id, group));
    }

    /// <summary>
    /// Restores a set over its volumes' contents in the background: every backup is read first,
    /// then (when asked) the volumes are snapshotted as a set of their own, so it can be undone;
    /// volumes that were removed are created again.
    /// </summary>
    /// <exception cref="VolumeJobRejectedException">A volume is busy, or the endpoint offline.</exception>
    public void StartGroupRestore(EngineConnection connection, VolumeGroup group, VolumeSet set, bool snapshotFirst, bool stopContainers, string by)
    {
        var volumes = set.Items.Select(i => i.Volume).ToList();
        ClaimAll(connection, volumes, requireOnline: true);
        var title = $"Restoring {group.Description}";
        var item = work?.Start(WorkKind.VolumeData, title, connection.Id, connection.Name, GroupSubject(group), by);
        _ = InBackgroundAsync(item, title, connection, volumes[0], [.. volumes.Select(v => (connection.Id, v))], (log, token) =>
            GroupRestoreAsync(log, connection, group, set, snapshotFirst, stopContainers, token), GroupLink(connection.Id, group));
    }

    /// <summary>Removes a set's snapshots or deletes its backups, while none of its volumes is busy.</summary>
    public async Task<VolumeJobResult> DeleteSetAsync(EngineConnection connection, VolumeSet set, CancellationToken cancellationToken)
    {
        var volumes = set.Items.Select(i => i.Volume).ToList();
        try
        {
            ClaimAll(connection, volumes, requireOnline: set.Kind == VolumeSetKind.Snapshots);
        }
        catch (VolumeJobRejectedException ex)
        {
            return new("", ex.Message);
        }
        try
        {
            List<string> failures = [];
            foreach (var item in set.Items)
            {
                try
                {
                    if (set.Kind == VolumeSetKind.Snapshots)
                        await VolumeSnapshots.RemoveAsync(Online(connection), item.Copy, cancellationToken);
                    else
                        await backups.DeleteAsync(connection.Id, item.Volume, item.Copy, cancellationToken);
                }
                catch (DockerApiException ex) when (ex.IsNotFound)
                {
                }
                catch (Exception ex) when (IsFailure(ex, cancellationToken) || ex is InvalidOperationException)
                {
                    failures.Add($"{item.Copy}: {Describe(ex, connection)}");
                }
            }
            var what = set.Kind == VolumeSetKind.Snapshots ? "snapshots" : "backups";
            return failures.Count == 0
                ? new($"Deleted the {what} of {PruneRunner.Names([.. volumes.Select(Short)])}.", null)
                : new("", $"Couldn't delete all the {what}: {string.Join(" ", failures.Select(EngineErrors.Sentence))}");
        }
        finally
        {
            foreach (var volume in volumes)
                _busy.TryRemove((connection.Id, volume), out _);
        }
    }

    internal async Task<VolumeJobResult> GroupCopyAsync(Action<string> log, EngineConnection connection, VolumeGroup group, IReadOnlyList<string> volumes,
        bool snapshot, bool stopContainers, CancellationToken cancellationToken)
    {
        var client = Online(connection);
        var at = time.GetUtcNow();
        var notes = new JobNotes();
        List<string> done = [];
        List<string> failures = [];
        long size = 0;
        await using (var users = await UsersStoppedAsync(log, client, volumes, stopContainers, notes, cancellationToken))
        {
            foreach (var volume in volumes)
            {
                try
                {
                    if (snapshot)
                    {
                        log($"Copying {Short(volume)} into a snapshot…");
                        await snapshots.TakeAsync(client, volume, SnapshotReason.Manual, cancellationToken, group.Key, at);
                    }
                    else
                    {
                        log($"Reading {Short(volume)}…");
                        var (file, _) = await backups.WriteAsync(client, connection.Id, volume, scheduled: false, keep: null, null, cancellationToken, group.Key, at);
                        size += file.Size;
                    }
                    done.Add(Short(volume));
                }
                catch (Exception ex) when (IsFailure(ex, cancellationToken))
                {
                    failures.Add($"{Short(volume)}: {Describe(ex, connection)}");
                }
            }
        }
        var text = done.Count == 0 ? "" : snapshot
            ? $"Took snapshots of {PruneRunner.Names(done)}."
            : $"Backed up {PruneRunner.Names(done)} ({PruneRunner.Bytes(size)}).";
        if (failures.Count == 0)
            return Ended(text, notes);
        var error = $"Couldn't {(snapshot ? "snapshot" : "back up")} {string.Join(" ", failures.Select(EngineErrors.Sentence))} {text}".Trim();
        return new(error, error);
    }

    internal async Task<VolumeJobResult> GroupRestoreAsync(Action<string> log, EngineConnection connection, VolumeGroup group, VolumeSet set, bool snapshotFirst,
        bool stopContainers, CancellationToken cancellationToken)
    {
        var client = Online(connection);
        var fromSnapshots = set.Kind == VolumeSetKind.Snapshots;
        var present = (await client.ListVolumesAsync(cancellationToken)).Select(v => v.Name).ToHashSet(StringComparer.Ordinal);

        // Everything is checked before anything changes.
        foreach (var item in set.Items)
        {
            if (fromSnapshots && !present.Contains(item.Copy))
                return new("", $"The snapshot {item.Copy} isn't there any more, so nothing was restored.");
            if (!fromSnapshots)
            {
                log($"Reading {item.Copy} of {Short(item.Volume)} to check it…");
                await backups.CheckAsync(connection.Id, item.Volume, item.Copy, cancellationToken);
            }
        }

        var notes = new JobNotes();
        var volumes = set.Items.Select(i => i.Volume).ToList();
        var existing = volumes.Where(present.Contains).ToList();
        var missing = volumes.Where(v => !present.Contains(v)).ToList();
        string? before = null;
        List<string> restored = [];
        await using (var users = await UsersStoppedAsync(log, client, existing, stopContainers, notes, cancellationToken))
        {
            if (snapshotFirst && existing.Count > 0)
            {
                var at = time.GetUtcNow();
                foreach (var volume in existing)
                {
                    log($"Taking a snapshot of {Short(volume)} first…");
                    await snapshots.TakeAsync(client, volume, SnapshotReason.BeforeRestore, cancellationToken, group.Key, at);
                }
                before = VolumeSets.Stamp(at);
            }
            foreach (var volume in missing)
            {
                log($"Creating the volume {Short(volume)}, which was removed…");
                await client.CreateVolumeAsync(new VolumeCreateRequest { Name = volume, Driver = "local" }, cancellationToken);
            }
            try
            {
                foreach (var item in set.Items)
                {
                    log($"Restoring {Short(item.Volume)}…");
                    if (fromSnapshots)
                        await snapshots.CopyAsync(client, item.Copy, item.Volume, empty: true, cancellationToken);
                    else
                        await backups.RestoreAsync(client, item.Volume, connection.Id, item.Volume, item.Copy, empty: true, Progress(log, item.Volume),
                            cancellationToken, checkFirst: false);
                    restored.Add(Short(item.Volume));
                }
            }
            catch (Exception ex) when (IsFailure(ex, cancellationToken))
            {
                var error = $"Restoring stopped: {Describe(ex, connection)}" +
                            (restored.Count > 0 ? $" {PruneRunner.Names(restored)} {(restored.Count == 1 ? "was" : "were")} restored already." : "") +
                            (before is not null ? " What the volumes held before is in the snapshots taken just before." : "");
                return new(error, error);
            }
        }
        var text = $"Restored {PruneRunner.Names(restored)} from the {(fromSnapshots ? "snapshots" : "backups")} of {set.Stamp}.";
        if (missing.Count > 0)
            notes.Lines.Add($"{PruneRunner.Names([.. missing.Select(Short)])} had been removed and {(missing.Count == 1 ? "was" : "were")} created again.");
        if (before is not null)
            notes.Lines.Add("What they held before is in a set of snapshots taken just before.");
        return Ended(text, notes);
    }

    /// <summary>Claims every volume, or none.</summary>
    private void ClaimAll(EngineConnection connection, IReadOnlyList<string> volumes, bool requireOnline)
    {
        List<string> claimed = [];
        try
        {
            foreach (var volume in volumes.Distinct(StringComparer.Ordinal))
            {
                Claim(connection, volume, requireOnline);
                claimed.Add(volume);
            }
        }
        catch
        {
            foreach (var volume in claimed)
                _busy.TryRemove((connection.Id, volume), out _);
            throw;
        }
    }

    /// <summary>The subject of a group's background work: <c>stack:web</c>, <c>container:db</c> (a colon is in no volume's name).</summary>
    public static string GroupSubject(VolumeGroup group) => $"{(group.Kind == VolumeGroupKind.Stack ? "stack" : "container")}:{group.Name}";

    internal static string GroupLink(int endpointId, VolumeGroup group) => group.Kind == VolumeGroupKind.Stack
        ? $"/endpoints/{endpointId}/stacks/{Uri.EscapeDataString(group.Name)}/backups"
        : $"/endpoints/{endpointId}/containers/{Uri.EscapeDataString(group.Name)}/backups";

    private static string Capitalized(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];


    private void Claim(EngineConnection connection, string volume, bool requireOnline = true)
    {
        if (requireOnline && connection.Client is null)
            throw new VolumeJobRejectedException($"{connection.Name} is offline. Try again once it's back.");
        if (!_busy.TryAdd((connection.Id, volume), true))
            throw new VolumeJobRejectedException($"{Short(volume)} on {connection.Name} is busy with a snapshot, backup or restore. Wait for it to finish.");
    }

    private async Task InBackgroundAsync(WorkItem? item, string title, EngineConnection connection, string volume, IReadOnlyList<(int, string)> claimed,
        Func<Action<string>, CancellationToken, Task<VolumeJobResult>> run, string? link = null)
    {
        await Task.Yield();
        var token = _stopping.Token;
        using (item)
        {
            try
            {
                var result = await GuardAsync(() => run(Logger(item, volume, connection), token), connection, token);
                if (result.Error is { } error)
                {
                    item?.Fail(error);
                    LogFailed(logger, volume, connection.Name, error);
                    if (alerts is not null)
                        await alerts.TaskFailedAsync(connection, $"{title} on {connection.Name} failed", error, link ?? PageLink(connection.Id, volume),
                            CancellationToken.None);
                }
                else
                {
                    item?.Succeed(result.Summary);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                item?.Canceled();
            }
            catch (Exception ex)
            {
                LogUnexpected(logger, ex, volume, connection.Name);
                item?.Fail("Something went wrong on the server. The log has the details.");
            }
            finally
            {
                foreach (var key in claimed)
                    _busy.TryRemove(key, out _);
            }
        }
    }

    /// <summary>Runs a job, turning what can go wrong on the engine, in the folder or with the backup into a failed result.</summary>
    internal static async Task<VolumeJobResult> GuardAsync(Func<Task<VolumeJobResult>> run, EngineConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            return await run();
        }
        catch (Exception ex) when (IsFailure(ex, cancellationToken))
        {
            return new("", Describe(ex, connection));
        }
    }

    private Action<string> Logger(WorkItem? item, string volume, EngineConnection connection) => line =>
    {
        item?.Describe(line.Length > 200 ? line[..200] + "…" : line);
        LogLine(logger, volume, connection.Name, line);
    };

    internal async Task<VolumeJobResult> SnapshotAsync(Action<string> log, EngineConnection connection, string volume, bool stopContainers, SnapshotReason reason,
        int? keep, CancellationToken cancellationToken)
    {
        var client = Online(connection);
        var (summary, _) = await client.InspectVolumeAsync(volume, cancellationToken);
        if (VolumeSnapshots.SnapshotOf(summary.Labels) is { } of)
            return new("", $"{volume} is a snapshot of {of}. Snapshots aren't snapshotted; restore it into a new volume to work with its files.");

        string name;
        var notes = new JobNotes();
        await using (var users = await UsersStoppedAsync(log, client, [volume], stopContainers, notes, cancellationToken))
        {
            log($"Copying {Short(volume)} into a snapshot…");
            name = await snapshots.TakeAsync(client, volume, reason, cancellationToken);
        }
        var text = $"Took the snapshot {name}.";
        if (keep is { } count)
        {
            var removed = new List<string>();
            foreach (var old in VolumeSnapshots.BeyondKeep(await snapshots.ListAsync(client, volume, cancellationToken), count))
            {
                try
                {
                    await client.RemoveVolumeAsync(old.Name, cancellationToken: cancellationToken);
                    removed.Add(old.Name);
                }
                catch (DockerApiException ex) when (!ex.IsNotFound)
                {
                    notes.Lines.Add($"Couldn't remove the old snapshot {old.Name}: {EngineErrors.Sentence(ex.Message)}");
                }
            }
            if (removed.Count > 0)
                text += $" Removed the oldest: {PruneRunner.Names(removed)}.";
        }
        return Ended(text, notes);
    }

    internal async Task<VolumeJobResult> BackupAsync(Action<string> log, EngineConnection connection, string volume, bool stopContainers, int? keep,
        CancellationToken cancellationToken)
    {
        var client = Online(connection);
        await client.InspectVolumeAsync(volume, cancellationToken);
        var notes = new JobNotes();
        VolumeBackupFile file;
        IReadOnlyList<string> deleted;
        await using (var users = await UsersStoppedAsync(log, client, [volume], stopContainers, notes, cancellationToken))
        {
            log($"Reading {Short(volume)}…");
            var next = ProgressEvery;
            (file, deleted) = await backups.WriteAsync(client, connection.Id, volume, scheduled: keep is not null, keep, read =>
            {
                if (read < next)
                    return;
                next = read + ProgressEvery;
                log($"{PruneRunner.Bytes(read)} of {Short(volume)} read…");
            }, cancellationToken);
        }
        var text = $"Wrote {file.Name} ({PruneRunner.Bytes(file.Size)}{(file.Encrypted ? ", encrypted" : "")}).";
        if (deleted.Count > 0)
            text += $" Deleted the oldest: {PruneRunner.Names(deleted)}.";
        return Ended(text, notes);
    }

    internal async Task<VolumeJobResult> RestoreAsync(Action<string> log, EngineConnection connection, string volume, VolumeRestoreSource source,
        VolumeRestoreTarget target, bool stopContainers, CancellationToken cancellationToken)
    {
        var notes = new JobNotes();
        var (from, what) = source switch
        {
            RestoreFromSnapshot(var snapshot) => (snapshot, $"the snapshot {snapshot}"),
            RestoreFromBackup(var file) => (file, $"the backup {file}"),
        };

        if (source is RestoreFromSnapshot { Snapshot: var snapshotName }
            && (await snapshots.ListAsync(Online(connection), volume, cancellationToken)).All(s => s.Name != snapshotName))
            return new("", $"{snapshotName} isn't a snapshot of {volume} any more.");

        return target switch
        {
            ReplaceContents(var snapshotFirst) => await ReplaceAsync(log, connection, Online(connection), volume, source, from, what, snapshotFirst, stopContainers, notes,
                cancellationToken),
            IntoNewVolume(var endpoint, var name) => await IntoNewAsync(log, connection, volume, source, from, what, endpoint, name, notes, cancellationToken),
        };
    }

    private async Task<VolumeJobResult> ReplaceAsync(Action<string> log, EngineConnection connection, DockerClient client, string volume,
        VolumeRestoreSource source, string from, string what, bool snapshotFirst, bool stopContainers, JobNotes notes, CancellationToken cancellationToken)
    {
        await client.InspectVolumeAsync(volume, cancellationToken);
        string? before = null;
        await using (var users = await UsersStoppedAsync(log, client, [volume], stopContainers, notes, cancellationToken))
        {
            if (snapshotFirst)
            {
                log($"Taking a snapshot of {Short(volume)} first…");
                before = await snapshots.TakeAsync(client, volume, SnapshotReason.BeforeRestore, cancellationToken);
            }
            log($"Restoring {what} into {Short(volume)}…");
            if (source is RestoreFromSnapshot)
                await snapshots.CopyAsync(client, from, volume, empty: true, cancellationToken);
            else
                await backups.RestoreAsync(client, volume, connection.Id, volume, from, empty: true, Progress(log, volume), cancellationToken);
        }
        return Ended($"Restored {what} into {volume}.{(before is not null ? $" Its contents before are in the snapshot {before}." : "")}", notes);
    }

    private async Task<VolumeJobResult> IntoNewAsync(Action<string> log, EngineConnection connection, string volume, VolumeRestoreSource source, string from,
        string what, EngineConnection endpoint, string name, JobNotes notes, CancellationToken cancellationToken)
    {
        var targetClient = Online(endpoint);
        if ((await targetClient.ListVolumesAsync(cancellationToken)).Any(v => v.Name == name))
            return new("", $"There's already a volume called {name} on {endpoint.Name}. Choose another name, or replace that volume's contents from its own page.");
        log($"Creating the volume {name} on {endpoint.Name}…");
        await targetClient.CreateVolumeAsync(new VolumeCreateRequest { Name = name, Driver = "local" }, cancellationToken);
        try
        {
            log($"Restoring {what} into {name}…");
            if (source is RestoreFromSnapshot)
                await snapshots.CopyAsync(targetClient, from, name, empty: false, cancellationToken);
            else
                await backups.RestoreAsync(targetClient, name, connection.Id, volume, from, empty: false, Progress(log, name), cancellationToken);
        }
        catch
        {
            // Nothing uses the new volume yet: don't leave half a copy behind.
            await TryRemoveVolumeAsync(targetClient, name);
            throw;
        }
        return Ended($"Restored {what} into the new volume {name}{(endpoint.Id != connection.Id ? $" on {endpoint.Name}" : "")}.", notes);
    }

    private static Action<long> Progress(Action<string> log, string volume)
    {
        var next = ProgressEvery;
        return written =>
        {
            if (written < next)
                return;
            next = written + ProgressEvery;
            log($"{PruneRunner.Bytes(written)} written to {Short(volume)}…");
        };
    }

    /// <summary>
    /// Stops the running containers that use any of <paramref name="volumes"/> (when asked) and
    /// returns what starts them again on dispose. Sockless Port's own container and swarm tasks
    /// keep running, and <paramref name="notes"/> says so.
    /// </summary>
    private async Task<StoppedUsers> UsersStoppedAsync(Action<string> log, DockerClient client, IReadOnlyCollection<string> volumes, bool stop, JobNotes notes,
        CancellationToken cancellationToken)
    {
        var usage = VolumeUsage.ByVolume(await client.ListContainersAsync(all: true, cancellationToken));
        var running = volumes.SelectMany(v => usage[v])
            .Select(u => u.Container).DistinctBy(c => c.Id).Where(c => c.State is "running" or "restarting" or "paused").ToList();
        var stopped = new StoppedUsers(client, log, notes);
        if (running.Count == 0)
            return stopped;
        if (!stop)
        {
            notes.Lines.Add($"{Names(running)} kept running, so files that changed during the copy may not match each other.");
            return stopped;
        }
        try
        {
            foreach (var container in running)
            {
                if (SelfContainer.Is(container.Id))
                {
                    notes.Lines.Add($"{container.DisplayName} is Sockless Port itself, so it kept running.");
                    continue;
                }
                if (container.Labels?.ContainsKey(ContainerLabels.SwarmTask) == true)
                {
                    notes.Lines.Add($"{container.DisplayName} is a swarm task, which swarm would replace if it stopped, so it kept running.");
                    continue;
                }
                log($"Stopping {container.DisplayName}…");
                await client.StopContainerAsync(container.Id, cancellationToken: cancellationToken);
                stopped.Add(container);
            }
        }
        catch
        {
            await stopped.DisposeAsync();
            throw;
        }
        return stopped;
    }

    /// <summary>Starts the containers a job stopped again, even when the job failed.</summary>
    private sealed class StoppedUsers(DockerClient client, Action<string> log, JobNotes notes) : IAsyncDisposable
    {
        private readonly List<ContainerSummary> _stopped = [];

        public void Add(ContainerSummary container) => _stopped.Add(container);

        public async ValueTask DisposeAsync()
        {
            foreach (var container in _stopped)
            {
                log($"Starting {container.DisplayName} again…");
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                    await client.StartContainerAsync(container.Id, timeout.Token);
                }
                catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or OperationCanceledException)
                {
                    notes.Lines.Add($"Starting {container.DisplayName} again failed: {EngineErrors.Sentence(ex.Message)}");
                    notes.RestartFailed = true;
                }
            }
            if (_stopped.Count > 0 && !notes.RestartFailed)
                notes.Lines.Add($"{Names(_stopped)} {(_stopped.Count == 1 ? "was" : "were")} stopped while copying, and started again.");
            _stopped.Clear();
        }
    }

    /// <summary>What a job has to say besides its result: containers kept running, stopped and started, old copies it couldn't remove.</summary>
    private sealed class JobNotes
    {
        public List<string> Lines { get; } = [];

        /// <summary>A container the job stopped didn't start again.</summary>
        public bool RestartFailed { get; set; }
    }

    /// <summary>A job that worked, but couldn't start a container again, still failed: someone has to look.</summary>
    private static VolumeJobResult Ended(string text, JobNotes notes)
    {
        // Not EngineErrors.Sentence: notes start with volume and container names, which keep their case.
        var summary = notes.Lines.Count == 0 ? text : $"{text} {string.Join(" ", notes.Lines.Select(l => l.EndsWith('.') ? l : l + "."))}";
        return new(summary, notes.RestartFailed ? summary : null);
    }

    private static DockerClient Online(EngineConnection connection) => connection.Client ?? throw new IOException($"{connection.Name} went offline.");

    private static string Names(IReadOnlyCollection<ContainerSummary> containers) => PruneRunner.Names([.. containers.Select(c => c.DisplayName)]);

    /// <summary>Anonymous volumes are known by their first 12 characters.</summary>
    internal static string Short(string volume) => volume.Length == 64 ? volume[..12] : volume;

    internal static string PageLink(int endpointId, string volume) => $"/endpoints/{endpointId}/volumes/{Uri.EscapeDataString(volume)}/backups";

    private static bool IsFailure(Exception ex, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested
        && (PruneRunner.IsEngineFailure(ex, cancellationToken) || ex is VolumeBrowseException or BackupRejectedException or UnauthorizedAccessException
            or CryptographicException);

    private static string Describe(Exception ex, EngineConnection connection) => ex switch
    {
        VolumeBrowseException or BackupRejectedException => ex.Message,
        CryptographicException => "The backup passphrase can't be read (the encryption keys changed). Enter it again in Settings.",
        UnauthorizedAccessException or IOException when ex is not HttpRequestException => $"The backup folder can't be used: {ex.Message}",
        _ => EngineErrors.ForCall(ex, connection.Address),
    };

    private static async Task TryRemoveVolumeAsync(DockerClient client, string volume)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await client.RemoveVolumeAsync(volume, force: true, cancellationToken: timeout.Token);
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        _stopping.Cancel();
        _stopping.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Volume {Volume} on {Endpoint}: {Line}")]
    private static partial void LogLine(ILogger logger, string volume, string endpoint, string line);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A job on volume {Volume} on {Endpoint} failed: {Error}")]
    private static partial void LogFailed(ILogger logger, string volume, string endpoint, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "A job on volume {Volume} on {Endpoint} failed unexpectedly")]
    private static partial void LogUnexpected(ILogger logger, Exception ex, string volume, string endpoint);
}
