using System.Globalization;
using Sockless.Port.Docker;
using Sockless.Port.Docker.Models;

namespace Sockless.Port.Volumes;

/// <summary>Why a snapshot was taken. Only scheduled ones are deleted by the schedule's count.</summary>
public enum SnapshotReason
{
    Manual,
    Schedule,

    /// <summary>Taken by a restore that replaced the volume's contents, so it can be undone.</summary>
    BeforeRestore,
}

/// <summary>A snapshot: a volume on the same engine holding a copy of another one's files.</summary>
/// <param name="Name">The snapshot's own volume.</param>
/// <param name="Of">The volume it's a copy of.</param>
/// <param name="Group">The stack or container it was taken with, with the copies of its other volumes (<see cref="VolumeGroup.Key"/>).</param>
public sealed record VolumeSnapshot(string Name, string Of, DateTimeOffset TakenAt, SnapshotReason Reason, string? Group = null);

/// <summary>
/// Snapshots of volumes. Engines have no snapshot of their own, so a snapshot is a plain
/// <c>local</c> volume named <c>{volume}-snapshot-{yyyyMMdd-HHmmss}</c> and labelled with the
/// volume it copies. The copy runs on the engine's host, in a helper that mounts both volumes
/// (<c>cp -a</c>), so no data goes through the server. Prunes keep snapshots (<see cref="OfLabel"/>
/// is left out of every prune), and snapshots of snapshots aren't taken.
/// </summary>
public sealed class VolumeSnapshots(VolumeBrowser browser, TimeProvider time)
{
    /// <summary>The volume a snapshot copies. Prunes leave out volumes with this label.</summary>
    public const string OfLabel = "sockless-port.snapshot-of";

    /// <summary>When it was taken, as a round-trip UTC time.</summary>
    public const string AtLabel = "sockless-port.snapshot-at";

    /// <summary>A <see cref="SnapshotReason"/>, lower case.</summary>
    public const string ReasonLabel = "sockless-port.snapshot-reason";

    /// <summary>The stack or container it was taken with (<see cref="VolumeGroup.Key"/>), when it was.</summary>
    public const string GroupLabel = "sockless-port.snapshot-group";

    internal const string Infix = "-snapshot-";

    /// <summary>How long a copy may take. The helper's own <c>sleep</c> lasts as long.</summary>
    internal static readonly TimeSpan CopyLimit = VolumeBrowser.CopyLifetime - TimeSpan.FromMinutes(5);

    /// <summary>Is this volume a snapshot (of what)?</summary>
    public static string? SnapshotOf(IReadOnlyDictionary<string, string>? labels) =>
        labels?.GetValueOrDefault(OfLabel) is { Length: > 0 } of ? of : null;

    /// <summary>The snapshot a volume is, or null when it isn't one.</summary>
    public static VolumeSnapshot? Read(VolumeSummary volume)
    {
        if (SnapshotOf(volume.Labels) is not { } of)
            return null;
        var at = volume.Labels!.GetValueOrDefault(AtLabel) is { } text
                 && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed) ? parsed
            : DateTimeOffset.TryParse(volume.CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var created) ? created
            : DateTimeOffset.MinValue;
        var reason = volume.Labels!.GetValueOrDefault(ReasonLabel) switch
        {
            "schedule" => SnapshotReason.Schedule,
            "before-restore" => SnapshotReason.BeforeRestore,
            _ => SnapshotReason.Manual,
        };
        return new VolumeSnapshot(volume.Name, of, at, reason, volume.Labels!.GetValueOrDefault(GroupLabel) is { Length: > 0 } group ? group : null);
    }

    /// <summary>The <see cref="ReasonLabel"/> value of a reason.</summary>
    public static string ReasonText(SnapshotReason reason) => reason switch
    {
        SnapshotReason.Schedule => "schedule",
        SnapshotReason.BeforeRestore => "before-restore",
        _ => "manual",
    };

    /// <summary>The name a snapshot of <paramref name="volume"/> taken at <paramref name="at"/> gets.</summary>
    public static string NameFor(string volume, DateTimeOffset at) =>
        $"{volume}{Infix}{at.UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}";

    /// <summary>The snapshots of <paramref name="volume"/>, newest first.</summary>
    public static IReadOnlyList<VolumeSnapshot> Of(IEnumerable<VolumeSummary> volumes, string volume) =>
        [.. volumes.Select(Read).OfType<VolumeSnapshot>().Where(s => s.Of == volume).OrderByDescending(s => s.TakenAt).ThenByDescending(s => s.Name, StringComparer.Ordinal)];

    public async Task<IReadOnlyList<VolumeSnapshot>> ListAsync(DockerClient client, string volume, CancellationToken cancellationToken = default) =>
        Of(await client.ListVolumesAsync(cancellationToken), volume);

    /// <summary>
    /// Creates the snapshot volume and copies <paramref name="volume"/> into it. A copy that fails
    /// removes the snapshot again. The caller stops what writes to the volume first, if it wants.
    /// </summary>
    /// <param name="group">The stack or container whose volumes are copied together (<see cref="VolumeGroup.Key"/>).</param>
    /// <param name="at">The time the snapshot is named and labelled with: the same for every volume of a group.</param>
    /// <returns>The snapshot's name.</returns>
    /// <exception cref="VolumeBrowseException">The helper image is missing, or the copy failed.</exception>
    public async Task<string> TakeAsync(DockerClient client, string volume, SnapshotReason reason, CancellationToken cancellationToken,
        string? group = null, DateTimeOffset? at = null)
    {
        var now = at ?? time.GetUtcNow();
        var existing = (await client.ListVolumesAsync(cancellationToken)).Select(v => v.Name).ToHashSet(StringComparer.Ordinal);
        var name = NameFor(volume, now);
        for (var i = 2; existing.Contains(name); i++)
            name = $"{NameFor(volume, now)}-{i}";

        var labels = new Dictionary<string, string>
        {
            [OfLabel] = volume,
            [AtLabel] = now.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            [ReasonLabel] = ReasonText(reason),
        };
        if (group is not null)
            labels[GroupLabel] = group;
        await client.CreateVolumeAsync(new VolumeCreateRequest { Name = name, Driver = "local", Labels = labels }, cancellationToken);
        try
        {
            await CopyAsync(client, volume, name, empty: false, cancellationToken);
        }
        catch
        {
            await TryRemoveAsync(client, name);
            throw;
        }
        return name;
    }

    /// <summary>
    /// Copies <paramref name="from"/> into <paramref name="to"/> on the engine's host. With
    /// <paramref name="empty"/>, <paramref name="to"/> is emptied first, so it ends up as
    /// <paramref name="from"/> is; otherwise files are added over what's there.
    /// </summary>
    /// <exception cref="VolumeBrowseException">The helper image is missing, or a command failed.</exception>
    public async Task CopyAsync(DockerClient client, string from, string to, bool empty, CancellationToken cancellationToken)
    {
        var helper = await browser.StartPairHelperAsync(client, from, to, cancellationToken);
        try
        {
            if (empty)
                await RunAsync(client, helper, EmptyCommand(VolumeBrowser.ToPath), $"Emptying {to}", cancellationToken);
            await RunAsync(client, helper, ["cp", "-a", $"{VolumeBrowser.FromPath}/.", $"{VolumeBrowser.ToPath}/"], $"Copying {from} into {to}", cancellationToken);
        }
        finally
        {
            await browser.RemoveCopyHelperAsync(client, helper);
        }
    }

    /// <summary>Removes everything in <paramref name="path"/>, keeping the folder itself (it's the mount point).</summary>
    internal static IReadOnlyList<string> EmptyCommand(string path) => ["find", path, "-mindepth", "1", "-maxdepth", "1", "-exec", "rm", "-rf", "--", "{}", "+"];

    internal static async Task RunAsync(DockerClient client, string helper, IReadOnlyList<string> command, string what, CancellationToken cancellationToken)
    {
        var result = await client.RunExecAsync(helper, command, maxOutputBytes: 64 * 1024, timeout: CopyLimit, cancellationToken: cancellationToken, user: "0");
        if (result.ExitCode == 0)
            return;
        var output = string.Join(" ", new[] { result.Stderr, result.Stdout }.Select(s => s.Trim()).Where(s => s.Length > 0));
        if (output.Length > 500)
            output = output[..500] + "…";
        throw new VolumeBrowseException(result.ExitCode is { } code
            ? $"{what} failed (exit code {code}){(output.Length > 0 ? $": {output}" : ".")}"
            : $"{what} didn't report whether it finished.");
    }

    /// <summary>Removes a snapshot volume; refuses volumes that aren't snapshots.</summary>
    /// <exception cref="InvalidOperationException">It isn't a snapshot.</exception>
    public static async Task RemoveAsync(DockerClient client, string snapshot, CancellationToken cancellationToken)
    {
        var (volume, _) = await client.InspectVolumeAsync(snapshot, cancellationToken);
        if (Read(volume) is null)
            throw new InvalidOperationException($"{snapshot} isn't a snapshot.");
        await client.RemoveVolumeAsync(snapshot, cancellationToken: cancellationToken);
    }

    /// <summary>The scheduled snapshots beyond the newest <paramref name="keep"/>; manual ones and those taken before restores are kept.</summary>
    public static IReadOnlyList<VolumeSnapshot> BeyondKeep(IReadOnlyList<VolumeSnapshot> snapshots, int keep) =>
        [.. snapshots.Where(s => s.Reason == SnapshotReason.Schedule).OrderByDescending(s => s.TakenAt).Skip(Math.Max(1, keep))];

    private static async Task TryRemoveAsync(DockerClient client, string volume)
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
}
