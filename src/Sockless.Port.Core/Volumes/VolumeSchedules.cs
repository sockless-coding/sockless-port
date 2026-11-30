using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Port.Data;
using Sockless.Port.Maintenance;

namespace Sockless.Port.Volumes;

/// <summary>When a volume is snapshotted and backed up, and how many of each the schedule keeps.</summary>
public sealed class VolumeSchedule
{
    public int Id { get; set; }

    public int EndpointId { get; set; }

    public required string VolumeName { get; set; }

    /// <summary>24 (daily) or 168 (weekly); 0 is off.</summary>
    public int SnapshotIntervalHours { get; set; }

    /// <summary>Scheduled snapshots kept; older ones are removed. Manual ones are never removed by the schedule.</summary>
    public int SnapshotKeep { get; set; } = VolumeSchedules.DefaultKeep;

    /// <summary>24 (daily) or 168 (weekly); 0 is off.</summary>
    public int BackupIntervalHours { get; set; }

    /// <summary>Scheduled backups kept; older ones are deleted. Manual ones are never deleted by the schedule.</summary>
    public int BackupKeep { get; set; } = VolumeSchedules.DefaultKeep;

    /// <summary>Stop the running containers that use the volume while it's copied, and start them again after.</summary>
    public bool StopContainers { get; set; } = true;

    public DateTimeOffset UpdatedAt { get; set; }

    public bool IsOff => SnapshotIntervalHours <= 0 && BackupIntervalHours <= 0;
}

public sealed record VolumeScheduleError(string Field, string Message);

/// <summary>
/// The volumes' snapshot and backup schedules: one row per volume at most (removed with its
/// endpoint, or when both parts are turned off). <see cref="MaintenanceSchedule"/> runs them.
/// </summary>
public sealed class VolumeSchedules(IServiceScopeFactory scopes, TimeProvider time)
{
    public const int DefaultKeep = 7;
    public const int MaxKeep = 365;

    public static readonly IReadOnlyList<int> IntervalChoices = [0, 24, 7 * 24];

    /// <summary>How soon a failed scheduled run is tried again.</summary>
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromHours(1);

    public async Task<IReadOnlyList<VolumeSchedule>> AllAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PortDbContext>();
        return await db.VolumeSchedules.AsNoTracking().OrderBy(s => s.EndpointId).ThenBy(s => s.VolumeName).ToListAsync(cancellationToken);
    }

    public async Task<VolumeSchedule?> GetAsync(int endpointId, string volume, CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PortDbContext>();
        return await db.VolumeSchedules.AsNoTracking().SingleOrDefaultAsync(s => s.EndpointId == endpointId && s.VolumeName == volume, cancellationToken);
    }

    public static IReadOnlyList<VolumeScheduleError> Problems(int snapshotIntervalHours, int snapshotKeep, int backupIntervalHours, int backupKeep)
    {
        List<VolumeScheduleError> errors = [];
        if (!IntervalChoices.Contains(snapshotIntervalHours))
            errors.Add(new("SnapshotIntervalHours", "Choose how often from the list."));
        if (snapshotKeep is < 1 or > MaxKeep)
            errors.Add(new("SnapshotKeep", $"Keep 1 to {MaxKeep} snapshots."));
        if (!IntervalChoices.Contains(backupIntervalHours))
            errors.Add(new("BackupIntervalHours", "Choose how often from the list."));
        if (backupKeep is < 1 or > MaxKeep)
            errors.Add(new("BackupKeep", $"Keep 1 to {MaxKeep} backups."));
        return errors;
    }

    /// <summary>Saves the volume's schedule; turning both parts off removes it.</summary>
    /// <returns>What's wrong; nothing was saved then.</returns>
    public async Task<IReadOnlyList<VolumeScheduleError>> SaveAsync(int endpointId, string volume, int snapshotIntervalHours, int snapshotKeep,
        int backupIntervalHours, int backupKeep, bool stopContainers, CancellationToken cancellationToken = default)
    {
        if (Problems(snapshotIntervalHours, snapshotKeep, backupIntervalHours, backupKeep) is { Count: > 0 } problems)
            return problems;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PortDbContext>();
        if (!await db.Endpoints.AnyAsync(e => e.Id == endpointId, cancellationToken))
            return [new("", "That endpoint was removed.")];
        var schedule = await db.VolumeSchedules.SingleOrDefaultAsync(s => s.EndpointId == endpointId && s.VolumeName == volume, cancellationToken);
        if (snapshotIntervalHours <= 0 && backupIntervalHours <= 0)
        {
            if (schedule is not null)
            {
                db.VolumeSchedules.Remove(schedule);
                await db.SaveChangesAsync(cancellationToken);
            }
            return [];
        }
        if (schedule is null)
        {
            schedule = new VolumeSchedule { EndpointId = endpointId, VolumeName = volume };
            db.VolumeSchedules.Add(schedule);
        }
        schedule.SnapshotIntervalHours = snapshotIntervalHours;
        schedule.SnapshotKeep = snapshotKeep;
        schedule.BackupIntervalHours = backupIntervalHours;
        schedule.BackupKeep = backupKeep;
        schedule.StopContainers = stopContainers;
        schedule.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        return [];
    }

    /// <summary>Removes the volume's schedule (the volume was removed).</summary>
    public async Task RemoveAsync(int endpointId, string volume, CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PortDbContext>();
        await db.VolumeSchedules.Where(s => s.EndpointId == endpointId && s.VolumeName == volume).ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>
    /// When a part of a schedule is due: its interval after the last run that worked (now when
    /// none did), but not sooner than an hour after a failure; null when it's off.
    /// </summary>
    public static DateTimeOffset? Next(int intervalHours, MaintenanceRun? latest, MaintenanceRun? lastSucceeded, DateTimeOffset now)
    {
        if (intervalHours <= 0)
            return null;
        var due = lastSucceeded is null ? now : lastSucceeded.StartedAt + TimeSpan.FromHours(intervalHours);
        if (latest is { Outcome: MaintenanceOutcome.Failed } failed && failed.StartedAt + RetryAfterFailure > due)
            due = failed.StartedAt + RetryAfterFailure;
        return due;
    }
}
