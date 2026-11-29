using System.Formats.Tar;
using Sockless.Port.Docker;
using Sockless.Port.Docker.Models;

namespace Sockless.Port.Volumes;

/// <summary>
/// What the volume browser and the container file browser do alike, in a container that has
/// <c>find</c> and <c>stat</c>: list a directory, read a file through the archive API, and
/// replace a text file keeping its owner, mode, byte order mark and line endings.
/// </summary>
/// <remarks>
/// <c>root</c> is where the files are in that container: <see cref="VolumeBrowser.MountPath"/>
/// in a volume helper, <c>""</c> in a container's own filesystem. Paths are from
/// <see cref="VolumePath.Normalize"/>, so relative to that root.
/// </remarks>
internal static class FileOperations
{
    /// <summary>Where <paramref name="path"/> is in the container.</summary>
    public static string Full(string root, string path) => root.Length == 0 ? path : root + (path == "/" ? "" : path);

    /// <summary>
    /// Lists a directory, or describes a file or link when <paramref name="path"/> isn't one.
    /// Links aren't followed (no <c>-L</c>), so in a volume a link can't lead outside it.
    /// </summary>
    /// <param name="notFound">The message when <paramref name="path"/> doesn't exist.</param>
    public static async Task<(VolumeListing? Listing, ExecResult Result)> ListAsync(DockerClient client, string containerId, string root, string path,
        string? user, CancellationToken cancellationToken)
    {
        // -maxdepth 1 without -mindepth: find prints the start point first, which says whether it's a directory.
        string[] command = ["find", Full(root, path), "-maxdepth", "1", "-exec", "stat", "-c", StatOutput.Format, "{}", "+"];
        var result = await client.RunExecAsync(containerId, command, maxOutputBytes: 1024 * 1024, timeout: TimeSpan.FromSeconds(30), cancellationToken, user);

        var entries = StatOutput.Parse(result.Stdout, root).ToList();
        var self = entries.FirstOrDefault(e => e.Path == path);
        if (self is null)
            return (null, result);
        entries.Remove(self);

        var listed = entries
            .OrderBy(e => e.Kind != VolumeEntryKind.Directory)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Name, StringComparer.Ordinal)
            .ToList();
        var truncated = result.Truncated || listed.Count > VolumeBrowser.MaxEntries;
        return (new VolumeListing(path, self, self.Kind == VolumeEntryKind.Directory ? listed.Take(VolumeBrowser.MaxEntries).ToList() : [], truncated,
            result.ExitCode is not 0 && !result.Truncated ? FirstLine(result.Stderr) : null), result);
    }

    /// <summary>A regular file's bytes, up to one more than <see cref="VolumeText.MaxBytes"/> (enough to tell it's too large).</summary>
    public static async Task<byte[]> ReadBytesAsync(DockerClient client, string containerId, string root, string path, CancellationToken cancellationToken)
    {
        await using var archive = await client.GetArchiveAsync(containerId, Full(root, path), cancellationToken);
        await using var tar = new TarReader(archive);
        var entry = await tar.GetNextEntryAsync(copyData: false, cancellationToken);
        if (entry is not { EntryType: TarEntryType.RegularFile or TarEntryType.V7RegularFile })
            throw new VolumeBrowseException($"{path} changed while it was being read. Try again.");
        // An empty file's entry has no data stream.
        if (entry.DataStream is not { } data || entry.Length == 0)
            return [];
        var buffer = new byte[Math.Min(entry.Length, VolumeText.MaxBytes + 1)];
        var read = await data.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken);
        return read == buffer.Length ? buffer : buffer[..read];
    }

    /// <summary>Hands the first entry of the archive of <paramref name="path"/> to <paramref name="write"/>, when it's a regular file.</summary>
    public static async Task DownloadFileAsync(DockerClient client, string containerId, string root, string path,
        Func<long, Stream, Task> write, CancellationToken cancellationToken)
    {
        await using var archive = await client.GetArchiveAsync(containerId, Full(root, path), cancellationToken);
        await using var tar = new TarReader(archive);
        var entry = await tar.GetNextEntryAsync(copyData: false, cancellationToken);
        if (entry is not { EntryType: TarEntryType.RegularFile or TarEntryType.V7RegularFile })
            throw new VolumeBrowseException(entry is null
                ? $"{path} changed while it was being read. Try again."
                : $"{path} isn't a regular file, so it can't be downloaded as one.");
        await write(entry.Length, entry.DataStream ?? Stream.Null);
    }

    /// <summary>
    /// Replaces a regular file's content with <paramref name="text"/>, keeping its owner, mode,
    /// byte order mark and line endings. Refuses links and anything else that isn't a regular file.
    /// </summary>
    /// <param name="version">The version the text was edited from; null overwrites whatever is there.</param>
    /// <param name="where">Names the volume or container in messages.</param>
    /// <returns>The version of the saved file.</returns>
    /// <exception cref="VolumeFileChangedException">The file isn't at <paramref name="version"/> any more.</exception>
    public static async Task<string> WriteTextAsync(DockerClient client, string containerId, string root, string path, string text, string? version,
        string where, string? user, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (path == "/")
            throw new VolumeBrowseException($"The root of {where} is a folder, not a file.");

        var target = Full(root, path);
        // No -L: a link is described, never followed (in a volume it could point outside it).
        var stat = await client.RunExecAsync(containerId, ["stat", "-c", "%F|%u|%g|%a", target], maxOutputBytes: 64 * 1024,
            timeout: TimeSpan.FromSeconds(30), cancellationToken, user);
        var fields = stat.Stdout.Trim().Split('|');
        if (stat.ExitCode is not 0 || fields.Length != 4)
        {
            throw new VolumeBrowseException(stat.Stderr.Contains("No such file", StringComparison.Ordinal)
                ? $"{path} doesn't exist in {where} any more."
                : $"Couldn't read {path}: {FirstLine(stat.Stderr) ?? (stat.ExitCode is null
                    ? "the engine didn't say how the command ended. Try again."
                    : "the command printed nothing.")}");
        }
        if (fields[0] is not ("regular file" or "regular empty file")
            || !int.TryParse(fields[1], System.Globalization.CultureInfo.InvariantCulture, out var uid)
            || !int.TryParse(fields[2], System.Globalization.CultureInfo.InvariantCulture, out var gid)
            || fields[3] is not { Length: > 0 and <= 4 } octal || !octal.All(c => c is >= '0' and <= '7'))
            throw new VolumeBrowseException($"{path} isn't a regular file any more, so it wasn't saved.");
        var mode = (UnixFileMode)Convert.ToInt32(fields[3], 8);

        var current = await ReadBytesAsync(client, containerId, root, path, cancellationToken);
        if (version is not null && VolumeText.Version(current) != version)
            throw new VolumeFileChangedException(path);
        var bytes = VolumeText.Encode(text, current);
        if (bytes.Length > VolumeText.MaxBytes)
            throw new VolumeBrowseException($"The edited file is larger than {VolumeText.MaxBytes / 1024 / 1024} MiB, so it wasn't saved.");

        using var tar = new MemoryStream();
        await using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, VolumePath.Name(path))
            {
                Mode = mode,
                Uid = uid,
                Gid = gid,
                ModificationTime = now,
                DataStream = new MemoryStream(bytes),
            }, cancellationToken);
        }
        tar.Position = 0;
        await client.PutArchiveAsync(containerId, Full(root, VolumePath.Parent(path)!), tar, cancellationToken);
        return VolumeText.Version(bytes);
    }

    public static string? FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
}
