using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Sockless.Port.Backup;
using Sockless.Port.Docker;
using Sockless.Port.Moves;

namespace Sockless.Port.Volumes;

/// <summary>A backup of a volume in the backup folder.</summary>
/// <param name="Scheduled">Written by the volume's schedule, so the schedule's count deletes it in time.</param>
/// <param name="Group">The stack or container it was taken with, with the backups of its other volumes (<see cref="VolumeGroup.Key"/>).</param>
public sealed record VolumeBackupFile(string Name, long Size, DateTimeOffset TakenAt, bool Encrypted, bool Scheduled, string? Group = null);

/// <summary>
/// Backups of volumes: the volume's files as a <c>.tar.gz</c> (encrypted with the backup
/// passphrase when one is stored, as <c>.tar.gz.enc</c>), in
/// <c>{backup folder}/volumes/{endpoint id}/{volume}/{yyyyMMdd-HHmmss}[-scheduled][@{group}].tar.gz[.enc]</c>,
/// where the group names the stack or container whose volumes were backed up together.
/// They're read through a read-only helper and streamed through the server, so they can be
/// restored on any endpoint. Only files named that way are listed, restored or deleted.
/// </summary>
public sealed partial class VolumeBackups(ScheduledBackups backups, VolumeBrowser browser, TimeProvider time)
{
    public const string Subfolder = "volumes";
    private const string PartialSuffix = ".partial";
    private const string ScheduledSuffix = "-scheduled";

    /// <summary>The archive's top folder: the helper mounts the volume at <c>/volume</c> and the engine names entries after it.</summary>
    private const string Root = "volume";

    /// <summary>Where the backups of a volume go.</summary>
    public async Task<string> FolderAsync(int endpointId, string volume, CancellationToken cancellationToken = default) =>
        Path.Combine(backups.ResolveFolder((await backups.GetAsync(cancellationToken)).Folder), Subfolder,
            endpointId.ToString(CultureInfo.InvariantCulture), CheckedVolume(volume));

    /// <summary>The volumes of an endpoint that have backups in the folder (removed ones too).</summary>
    public async Task<IReadOnlyList<string>> VolumesWithBackupsAsync(int endpointId, CancellationToken cancellationToken = default)
    {
        var folder = Path.Combine(backups.ResolveFolder((await backups.GetAsync(cancellationToken)).Folder), Subfolder,
            endpointId.ToString(CultureInfo.InvariantCulture));
        try
        {
            if (!Directory.Exists(folder))
                return [];
            return [.. new DirectoryInfo(folder).EnumerateDirectories()
                .Where(d => d.LinkTarget is null && VolumeCreateSpecBuilder.VolumeName().IsMatch(d.Name) && List(d.FullName).Count > 0)
                .Select(d => d.Name)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>The backups taken with a stack or container (<see cref="VolumeGroup.Key"/>), of every volume, removed ones too.</summary>
    public async Task<IReadOnlyList<(string Volume, VolumeBackupFile File)>> ForGroupAsync(int endpointId, string group, CancellationToken cancellationToken = default)
    {
        var folder = Path.Combine(backups.ResolveFolder((await backups.GetAsync(cancellationToken)).Folder), Subfolder,
            endpointId.ToString(CultureInfo.InvariantCulture));
        try
        {
            if (!Directory.Exists(folder))
                return [];
            return [.. new DirectoryInfo(folder).EnumerateDirectories()
                .Where(d => d.LinkTarget is null && VolumeCreateSpecBuilder.VolumeName().IsMatch(d.Name))
                .SelectMany(d => List(d.FullName).Where(f => f.Group == group).Select(f => (d.Name, f)))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>The volume's backups, newest first.</summary>
    public async Task<IReadOnlyList<VolumeBackupFile>> ListAsync(int endpointId, string volume, CancellationToken cancellationToken = default)
    {
        var folder = await FolderAsync(endpointId, volume, cancellationToken);
        try
        {
            return List(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static List<VolumeBackupFile> List(string folder)
    {
        if (!Directory.Exists(folder))
            return [];
        List<VolumeBackupFile> files = [];
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles())
        {
            if (file.LinkTarget is not null || BackupName().Match(file.Name) is not { Success: true } match)
                continue;
            var at = DateTimeOffset.ParseExact(match.Groups["time"].Value, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
            files.Add(new VolumeBackupFile(file.Name, file.Length, at, match.Groups["enc"].Success, match.Groups["scheduled"].Success,
                match.Groups["group"].Success ? match.Groups["group"].Value : null));
        }
        return [.. files.OrderByDescending(f => f.Name, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Writes a backup of <paramref name="volume"/> on the engine, then deletes this volume's
    /// scheduled backups beyond <paramref name="keep"/> (when given).
    /// </summary>
    /// <param name="progress">Bytes of the volume read so far.</param>
    /// <param name="group">The stack or container whose volumes are backed up together (<see cref="VolumeGroup.Key"/>).</param>
    /// <param name="at">The time the file is named after: the same for every volume of a group.</param>
    /// <returns>The file, and the names of the old ones deleted.</returns>
    /// <exception cref="VolumeBrowseException">The helper image is missing.</exception>
    /// <exception cref="CryptographicException">The stored passphrase can't be read.</exception>
    public async Task<(VolumeBackupFile File, IReadOnlyList<string> Deleted)> WriteAsync(DockerClient client, int endpointId, string volume, bool scheduled,
        int? keep, Action<long>? progress, CancellationToken cancellationToken, string? group = null, DateTimeOffset? at = null)
    {
        var passphrase = await backups.PassphraseAsync(cancellationToken);
        var folder = await FolderAsync(endpointId, volume, cancellationToken);
        var takenAt = at ?? time.GetUtcNow();
        var name = FileName(takenAt, scheduled, passphrase is not null, group);
        var path = Path.Combine(folder, name);
        var partial = path + PartialSuffix;
        Directory.CreateDirectory(folder);
        // One job per volume at a time, so a partial file here is a crash's.
        foreach (var stale in Directory.EnumerateFiles(folder, "*" + PartialSuffix))
            File.Delete(stale);
        if (File.Exists(path))
            throw new IOException($"{name} already exists; try again in a second.");

        var reader = await browser.StartCopyHelperAsync(client, volume, readOnly: true, cancellationToken);
        try
        {
            long size;
            await using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                // tar in the helper, not the archive API: Podman's gives every file the container user's owner.
                await using (var archive = await client.StreamExecAsync(reader, ReadCommand, user: "0", cancellationToken))
                {
                    await using (var counting = new CountingStream(archive, read => progress?.Invoke(read)))
                    await using (var encrypted = passphrase is null ? null : BackupCipher.Encrypt(file, passphrase, leaveOpen: true))
                    await using (var gzip = new GZipStream(encrypted ?? file, CompressionLevel.Fastest, leaveOpen: true))
                    {
                        await counting.CopyToAsync(gzip, 81920, cancellationToken);
                    }
                    if (await archive.ExitCodeAsync(cancellationToken) is not 0 and var code)
                        throw new VolumeBrowseException($"Reading {volume} failed{(code is { } c ? $" (exit code {c})" : "")}: {Trimmed(archive.Stderr)}");
                }
                await file.FlushAsync(cancellationToken);
                size = file.Length;
            }
            File.Move(partial, path);

            List<string> deleted = [];
            if (keep is { } count)
            {
                foreach (var old in BeyondKeep(List(folder), count))
                {
                    File.Delete(Path.Combine(folder, old.Name));
                    deleted.Add(old.Name);
                }
            }
            return (new VolumeBackupFile(name, size, takenAt, passphrase is not null, scheduled, group), deleted);
        }
        catch
        {
            TryDelete(partial);
            throw;
        }
        finally
        {
            await browser.RemoveCopyHelperAsync(client, reader);
        }
    }

    /// <summary>
    /// Writes the helper's <c>/volume</c> as a tar to standard output, with numeric owners, modes,
    /// links and hard links, entries named <c>volume/…</c> as the archive API names them.
    /// </summary>
    internal static readonly IReadOnlyList<string> ReadCommand = ["tar", "-C", "/", "-cf", "-", Root];

    private static string Trimmed(string text)
    {
        text = text.Trim();
        return text.Length == 0 ? "it gave no reason." : text.Length > 500 ? text[..500] + "…" : text;
    }

    internal static string FileName(DateTimeOffset at, bool scheduled, bool encrypted, string? group = null) =>
        $"{at.UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}{(scheduled ? ScheduledSuffix : "")}{(group is null ? "" : $"@{group}")}" +
        $".tar.gz{(encrypted ? BackupCipher.Extension : "")}";

    /// <summary>The scheduled backups beyond the newest <paramref name="keep"/>; ones taken by hand are kept.</summary>
    public static IReadOnlyList<VolumeBackupFile> BeyondKeep(IReadOnlyList<VolumeBackupFile> files, int keep) =>
        [.. files.Where(f => f.Scheduled).OrderByDescending(f => f.Name, StringComparer.Ordinal).Skip(Math.Max(1, keep))];

    /// <summary>Opens a backup for reading (a download); null when there's no such backup.</summary>
    public async Task<Stream?> OpenAsync(int endpointId, string volume, string name, CancellationToken cancellationToken = default)
    {
        if (!BackupName().IsMatch(name))
            return null;
        try
        {
            return new FileStream(Path.Combine(await FolderAsync(endpointId, volume, cancellationToken), name), FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
                useAsync: true);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <returns>False when there's no such backup.</returns>
    public async Task<bool> DeleteAsync(int endpointId, string volume, string name, CancellationToken cancellationToken = default)
    {
        if (!BackupName().IsMatch(name))
            return false;
        var path = Path.Combine(await FolderAsync(endpointId, volume, cancellationToken), name);
        if (!File.Exists(path))
            return false;
        File.Delete(path);
        return true;
    }

    /// <summary>
    /// Restores a backup into <paramref name="target"/> on <paramref name="client"/>'s engine. The
    /// whole file is read first, so a damaged or cut-short backup (or a wrong passphrase) is
    /// refused before anything changes. With <paramref name="empty"/>, the volume is emptied
    /// before unpacking, so it ends up as it was backed up.
    /// </summary>
    /// <param name="checkFirst">Read the whole file first; false when <see cref="CheckAsync"/> just did (a group's restore checks every file before any change).</param>
    /// <exception cref="BackupRejectedException">There's no such backup, or it can't be read.</exception>
    /// <exception cref="VolumeBrowseException">The helper image is missing, or emptying failed.</exception>
    public async Task RestoreAsync(DockerClient client, string target, int endpointId, string volume, string name, bool empty, Action<long>? progress,
        CancellationToken cancellationToken, bool checkFirst = true)
    {
        var passphrase = checkFirst ? await CheckAsync(endpointId, volume, name, cancellationToken) : await PassphraseForAsync(name, cancellationToken);
        await using var file = await OpenAsync(endpointId, volume, name, cancellationToken) ?? throw new BackupRejectedException($"There's no backup called {name} any more.");
        var writer = await browser.StartCopyHelperAsync(client, target, readOnly: false, cancellationToken);
        try
        {
            if (empty)
                await VolumeSnapshots.RunAsync(client, writer, VolumeSnapshots.EmptyCommand(VolumeBrowser.MountPath), $"Emptying {target}", cancellationToken);
            await using var plain = await BackupCipher.OpenReadAsync(file, passphrase, cancellationToken);
            await using var gzip = new GZipStream(plain, CompressionMode.Decompress);
            await using var counting = new CountingStream(gzip, read => progress?.Invoke(read));
            // The entries are "volume/…": unpacked at the root, they land in the helper's mount.
            await client.PutArchiveAsync(writer, "/", counting, cancellationToken, Timeout.InfiniteTimeSpan);
        }
        finally
        {
            await browser.RemoveCopyHelperAsync(client, writer);
        }
    }

    /// <summary>Reads a backup to its end (see <see cref="VerifyAsync"/>), with the stored passphrase when it's encrypted.</summary>
    /// <returns>The passphrase to read it with.</returns>
    /// <exception cref="BackupRejectedException">There's no such backup, or it can't be read.</exception>
    public async Task<string?> CheckAsync(int endpointId, string volume, string name, CancellationToken cancellationToken)
    {
        var passphrase = await PassphraseForAsync(name, cancellationToken);
        await using var check = await OpenAsync(endpointId, volume, name, cancellationToken) ?? throw new BackupRejectedException($"There's no backup called {name} any more.");
        await VerifyAsync(check, passphrase, cancellationToken);
        return passphrase;
    }

    private async Task<string?> PassphraseForAsync(string name, CancellationToken cancellationToken)
    {
        if (!name.EndsWith(BackupCipher.Extension, StringComparison.Ordinal))
            return null;
        string? passphrase = null;
        try
        {
            passphrase = await backups.PassphraseAsync(cancellationToken);
        }
        catch (CryptographicException)
        {
        }
        return passphrase ?? throw new BackupRejectedException($"{name} is encrypted, and the backup passphrase isn't stored (or can't be read). Enter it again in Settings.");
    }

    /// <summary>
    /// Reads a backup to its end: the passphrase, every record and the gzip checksum must be
    /// right, and every entry must be inside the volume's folder (hard links too).
    /// </summary>
    /// <exception cref="BackupRejectedException">It can't be read, or an entry is outside the volume.</exception>
    internal static async Task VerifyAsync(Stream file, string? passphrase, CancellationToken cancellationToken)
    {
        try
        {
            await using var plain = await BackupCipher.OpenReadAsync(file, passphrase, cancellationToken);
            await using var gzip = new GZipStream(plain, CompressionMode.Decompress);
            await using var reader = new TarReader(gzip, leaveOpen: true);
            var entries = 0;
            while (await reader.GetNextEntryAsync(copyData: false, cancellationToken) is { } entry)
            {
                if (!IsInside(entry.Name) || entry.EntryType is TarEntryType.HardLink && !IsInside(entry.LinkName))
                    throw new BackupRejectedException($"This isn't a volume backup: it has {entry.Name}, which is outside the volume.");
                entries++;
            }
            if (entries == 0)
                throw new BackupRejectedException("This backup is empty.");
            // The gzip checksum is at the very end, after the tar's end blocks.
            await gzip.CopyToAsync(Stream.Null, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or FormatException)
        {
            throw new BackupRejectedException($"This backup is damaged or cut short: {ex.Message}");
        }
    }

    private static bool IsInside(string name)
    {
        var parts = name.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts is [Root, ..] && !parts.Any(p => p is ".." or ".") && !name.StartsWith('/');
    }

    /// <summary>Volume names the engine accepts are safe folder names; anything else is refused before it reaches a path.</summary>
    private static string CheckedVolume(string volume) =>
        VolumeCreateSpecBuilder.VolumeName().IsMatch(volume) ? volume : throw new ArgumentException($"{volume} isn't a volume name.", nameof(volume));

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    [GeneratedRegex(@"^(?<time>\d{8}-\d{6})(?<scheduled>-scheduled)?(?:@(?<group>(?:stack|container)-[a-zA-Z0-9][a-zA-Z0-9_.-]*))?\.tar\.gz(?<enc>\.enc)?$")]
    private static partial Regex BackupName();
}
