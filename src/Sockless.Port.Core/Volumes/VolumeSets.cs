using System.Globalization;
using Sockless.Port.Containers;
using Sockless.Port.Docker;
using Sockless.Port.Docker.Models;

namespace Sockless.Port.Volumes;

public enum VolumeGroupKind
{
    Stack,
    Container,
}

/// <summary>A stack or a container, whose volumes are snapshotted or backed up together.</summary>
public sealed record VolumeGroup(VolumeGroupKind Kind, string Name)
{
    /// <summary>How its copies are marked: <c>stack-web</c>, <c>container-db</c> (a snapshot's label, part of a backup's file name).</summary>
    public string Key => $"{(Kind == VolumeGroupKind.Stack ? "stack" : "container")}-{Name}";

    /// <summary>"the stack web".</summary>
    public string Description => $"the {(Kind == VolumeGroupKind.Stack ? "stack" : "container")} {Name}";
}

public enum VolumeSetKind
{
    Snapshots,
    Backups,
}

/// <param name="Copy">The snapshot volume, or the backup's file name.</param>
/// <param name="Size">A backup's size on disk.</param>
public sealed record VolumeSetItem(string Volume, string Copy, long? Size = null);

/// <summary>The snapshots or the backups of a group's volumes taken together.</summary>
/// <param name="Stamp">When, as <c>yyyyMMdd-HHmmss</c> (UTC): with <see cref="Kind"/>, what names the set in a form.</param>
/// <param name="BeforeRestore">Snapshots a restore of the group took of what it replaced.</param>
public sealed record VolumeSet(VolumeSetKind Kind, string Stamp, DateTimeOffset TakenAt, bool BeforeRestore, bool Encrypted, IReadOnlyList<VolumeSetItem> Items)
{
    public long? Size => Kind == VolumeSetKind.Backups ? Items.Sum(i => i.Size ?? 0) : null;
}

/// <summary>
/// A stack's or a container's volumes, and the sets of copies taken of them together. Copies are
/// still ordinary snapshots and backups of each volume, marked with the group's
/// <see cref="VolumeGroup.Key"/> and one time, so they're also listed and restorable per volume.
/// </summary>
public sealed class VolumeSets(VolumeBackups backups)
{
    public static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

    /// <summary>The volumes a container mounts (anonymous ones too), in its order.</summary>
    public static IReadOnlyList<string> OfContainer(ContainerInspect container) =>
        [.. (container.Mounts ?? []).Where(m => m.Type == "volume" && !string.IsNullOrEmpty(m.Name)).Select(m => m.Name!).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// A Compose stack's volumes: those its containers mount, and those Compose made for it that no
    /// container mounts now (it's down). Snapshots aren't part of it.
    /// </summary>
    public static IReadOnlyList<string> OfStack(string project, IEnumerable<ContainerSummary> containers, IEnumerable<VolumeSummary> volumes)
    {
        var all = volumes.ToList();
        var snapshots = all.Where(v => VolumeSnapshots.SnapshotOf(v.Labels) is not null).Select(v => v.Name).ToHashSet(StringComparer.Ordinal);
        return [.. containers.Where(c => !ContainerLabels.IsHelper(c.Labels))
            .SelectMany(c => (c.Mounts ?? []).Where(m => m.Type == "volume" && !string.IsNullOrEmpty(m.Name)).Select(m => m.Name!))
            .Concat(all.Where(v => v.Labels?.GetValueOrDefault(ContainerLabels.ComposeProject) == project).Select(v => v.Name))
            .Where(v => !snapshots.Contains(v))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>The group's snapshot sets, newest first.</summary>
    public static IReadOnlyList<VolumeSet> SnapshotSets(IEnumerable<VolumeSummary> volumes, string key) =>
        [.. volumes.Select(VolumeSnapshots.Read).OfType<VolumeSnapshot>()
            .Where(s => s.Group == key)
            .GroupBy(s => Stamp(s.TakenAt))
            .Select(g => new VolumeSet(VolumeSetKind.Snapshots, g.Key, g.Min(s => s.TakenAt), g.Any(s => s.Reason == SnapshotReason.BeforeRestore), false,
                [.. g.OrderBy(s => s.Of, StringComparer.Ordinal).Select(s => new VolumeSetItem(s.Of, s.Name))]))
            .OrderByDescending(s => s.Stamp, StringComparer.Ordinal)];

    /// <summary>The group's backup sets, newest first.</summary>
    public static IReadOnlyList<VolumeSet> BackupSets(IEnumerable<(string Volume, VolumeBackupFile File)> files) =>
        [.. files
            .GroupBy(f => Stamp(f.File.TakenAt))
            .Select(g => new VolumeSet(VolumeSetKind.Backups, g.Key, g.Min(f => f.File.TakenAt), false, g.Any(f => f.File.Encrypted),
                [.. g.OrderBy(f => f.Volume, StringComparer.Ordinal).Select(f => new VolumeSetItem(f.Volume, f.File.Name, f.File.Size))]))
            .OrderByDescending(s => s.Stamp, StringComparer.Ordinal)];

    /// <summary>
    /// The group's sets: backups from the folder, snapshots from the engine (none when
    /// <paramref name="client"/> is null: the endpoint is offline).
    /// </summary>
    public async Task<IReadOnlyList<VolumeSet>> ListAsync(DockerClient? client, int endpointId, VolumeGroup group, CancellationToken cancellationToken = default)
    {
        var sets = BackupSets(await backups.ForGroupAsync(endpointId, group.Key, cancellationToken)).ToList();
        if (client is not null)
            sets.AddRange(SnapshotSets(await client.ListVolumesAsync(cancellationToken), group.Key));
        return [.. sets.OrderByDescending(s => s.Stamp, StringComparer.Ordinal).ThenBy(s => s.Kind)];
    }
}
