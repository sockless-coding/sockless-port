using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Sockless.Port.Docker;
using Sockless.Port.Docker.Models;
using Sockless.Port.Engines;
using Sockless.Port.Volumes;

namespace Sockless.Port.Containers;

/// <summary>
/// Reads, edits, adds and deletes a container's own files, its volumes and bind mounts included, as the
/// container sees them. Listing runs <c>find</c> and <c>stat</c> in the running container
/// through a non-TTY exec, as root, so the container needs both (busybox or coreutils).
/// Downloads go through the archive API, which needs neither and works on stopped containers.
/// No helper container: everything happens in the container itself.
/// </summary>
/// <remarks>
/// Unlike in a volume, a link can't lead anywhere the container can't already reach, so a link's
/// target is resolved (<see cref="ResolveLinkAsync"/>) for the page to open it.
/// </remarks>
public sealed class ContainerFiles(TimeProvider time, ILogger<ContainerFiles> logger)
{
    /// <summary>Exec as root, so files the container's own user can't read are listed too (the archive API reads them anyway).</summary>
    internal const string User = "0";

    private readonly ConcurrentDictionary<(int Endpoint, string Container), SemaphoreSlim> _locks = new();

    /// <summary>Lists a directory, or describes a file or link when <paramref name="path"/> isn't one.</summary>
    /// <param name="path">A path from <see cref="VolumePath.Normalize"/>.</param>
    /// <exception cref="ContainerFilesUnavailableException">The container has no <c>find</c> or <c>stat</c>.</exception>
    public async Task<VolumeListing> ListAsync(DockerClient client, string containerId, string path, CancellationToken cancellationToken = default)
    {
        var (listing, result) = await RunAsync(() => FileOperations.ListAsync(client, containerId, "", path, User, cancellationToken));
        if (listing is not null)
            return listing;
        if (IsMissingTool(result))
            throw new ContainerFilesUnavailableException();

        // find printed nothing for the start point: it doesn't exist, or stat is missing (find then
        // says "No such file" too). stat on its own tells the two apart.
        var probe = await RunAsync(() => client.RunExecAsync(containerId, ["stat", "-c", "%n", path], maxOutputBytes: 64 * 1024,
            timeout: TimeSpan.FromSeconds(30), cancellationToken, User));
        if (IsMissingTool(probe))
            throw new ContainerFilesUnavailableException();
        throw new VolumeBrowseException(probe.Stderr.Contains("No such file", StringComparison.Ordinal)
            ? $"{path} doesn't exist in the container."
            : $"Couldn't read {path}: {FileOperations.FirstLine(result.Stderr) ?? "the container printed nothing."}");
    }

    /// <summary>Where a link leads, followed to the end (<c>readlink -f</c>); null when that can't be told.</summary>
    public async Task<string?> ResolveLinkAsync(DockerClient client, string containerId, string path, CancellationToken cancellationToken = default)
    {
        var result = await RunAsync(() => client.RunExecAsync(containerId, ["readlink", "-f", path], maxOutputBytes: 64 * 1024,
            timeout: TimeSpan.FromSeconds(30), cancellationToken, User));
        return result.ExitCode is 0 && VolumePath.Normalize(result.Stdout.TrimEnd('\n')) is { } target && target != path && result.Stdout.StartsWith('/')
            ? target
            : null;
    }

    /// <summary>
    /// Hands a regular file's content and size to <paramref name="write"/> as a stream. Through
    /// the archive API, so it works on a stopped container too. A link is refused on Docker,
    /// which sends the link; Podman sends what it points to, which the container can reach anyway.
    /// </summary>
    public Task DownloadFileAsync(DockerClient client, string containerId, string path, Func<long, Stream, Task> write,
        CancellationToken cancellationToken = default)
    {
        if (path == "/")
            throw new VolumeBrowseException("The container's root is a folder, not a file.");
        return FileOperations.DownloadFileAsync(client, containerId, "", path, write, cancellationToken);
    }

    /// <summary>Hands a directory (or file) to <paramref name="write"/> as an uncompressed tar stream, as <c>docker cp</c> would. Works on a stopped container too.</summary>
    public async Task DownloadArchiveAsync(DockerClient client, string containerId, string path, Func<Stream, Task> write,
        CancellationToken cancellationToken = default)
    {
        await using var archive = await client.GetArchiveAsync(containerId, path, cancellationToken);
        await write(archive);
    }

    /// <summary>Reads a regular file for the editor.</summary>
    /// <param name="entry">The file, from <see cref="ListAsync"/>.</param>
    public async Task<VolumeTextFile> ReadTextAsync(DockerClient client, string containerId, VolumeEntry entry, CancellationToken cancellationToken = default)
    {
        if (entry.Kind != VolumeEntryKind.File)
            throw new VolumeBrowseException($"{entry.Path} isn't a regular file, so it can't be edited.");
        if (entry.Size > VolumeText.MaxBytes)
            return new VolumeTextFile(entry, null, null, VolumeText.TooLarge);

        var bytes = await FileOperations.ReadBytesAsync(client, containerId, "", entry.Path, cancellationToken);
        var (text, notEditable) = VolumeText.Decode(bytes);
        return new VolumeTextFile(entry with { Size = bytes.Length }, text, text is null ? null : VolumeText.Version(bytes), notEditable);
    }

    /// <summary>
    /// Replaces a regular file's content with <paramref name="text"/>, keeping its owner, mode,
    /// byte order mark and line endings, through the archive API. Outside the container's
    /// read-write mounts that's its writable layer, which a recreate throws away.
    /// </summary>
    /// <param name="version">The <see cref="VolumeTextFile.Version"/> the text was edited from; null overwrites whatever is there.</param>
    /// <returns>The version of the saved file.</returns>
    /// <exception cref="VolumeFileChangedException">The file isn't at <paramref name="version"/> any more.</exception>
    public async Task<string> SaveTextAsync(EngineConnection connection, DockerClient client, string containerId, string path, string text, string? version,
        CancellationToken cancellationToken = default)
    {
        var saved = await WriteAsync(connection, containerId, () => FileOperations.WriteTextAsync(client, containerId, "", path, text, version, "the container", User,
            time.GetUtcNow(), cancellationToken), cancellationToken);
        logger.LogInformation("Saved {Path} in container {Container} on endpoint {Endpoint}", path, containerId, connection.Id);
        return saved;
    }

    /// <summary>
    /// Puts files into a folder of the container, through the archive API. New files get the
    /// folder's owner; replaced ones keep their owner and mode.
    /// </summary>
    /// <param name="overwrite">Replace files that are there already, instead of refusing the upload.</param>
    public async Task UploadAsync(EngineConnection connection, DockerClient client, string containerId, string folder, IReadOnlyList<FileUpload> files, bool overwrite,
        CancellationToken cancellationToken = default)
    {
        await WriteAsync(connection, containerId, async () =>
        {
            await FileOperations.UploadAsync(client, containerId, "", folder, files, overwrite, "the container", User, time.GetUtcNow(),
                VolumeBrowser.UploadLifetime, cancellationToken);
            return true;
        }, cancellationToken);
        logger.LogInformation("Uploaded {Count} files to {Folder} in container {Container} on endpoint {Endpoint}", files.Count, folder, containerId, connection.Id);
    }

    /// <summary>Deletes a file, or a link itself, with <c>rm</c> in the container. Folders are refused.</summary>
    public async Task DeleteAsync(EngineConnection connection, DockerClient client, string containerId, string path, CancellationToken cancellationToken = default)
    {
        await WriteAsync(connection, containerId, async () =>
        {
            await FileOperations.DeleteAsync(client, containerId, "", path, "the container", User, cancellationToken);
            return true;
        }, cancellationToken);
        logger.LogInformation("Deleted {Path} in container {Container} on endpoint {Endpoint}", path, containerId, connection.Id);
    }

    /// <summary>One change at a time per container: two can't interleave their check and write.</summary>
    private async Task<T> WriteAsync<T>(EngineConnection connection, string containerId, Func<Task<T>> write, CancellationToken cancellationToken)
    {
        var gate = _locks.GetOrAdd((connection.Id, containerId), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await RunAsync(write);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The mount <paramref name="path"/> is in (the deepest one), or null when it's in the container's own filesystem.</summary>
    public static MountPoint? MountAt(IReadOnlyList<MountPoint>? mounts, string path) =>
        (mounts ?? [])
            .Where(m => m.Destination is { Length: > 0 } d && (path == d || d == "/" || path.StartsWith(d.TrimEnd('/') + "/", StringComparison.Ordinal)))
            .MaxBy(m => m.Destination!.TrimEnd('/').Length);

    /// <summary>Whether a save to <paramref name="path"/> can work: not in a read-only mount, nor in a read-only root filesystem outside a mount.</summary>
    public static bool IsWritable(ContainerInspect container, string path) =>
        MountAt(container.Mounts, path) is { } mount ? mount.ReadWrite : container.HostConfig?.ReadonlyRootfs != true;

    /// <summary>
    /// A command that isn't in the image: Docker ends the exec with 126 or 127 and says so in its
    /// output; some engines refuse to start it instead.
    /// </summary>
    private static bool IsMissingTool(ExecResult result) =>
        result.ExitCode is 126 or 127 || MentionsMissingExecutable(result.Stderr) || MentionsMissingExecutable(result.Stdout);

    /// <summary>Docker (runc): "executable file not found in $PATH"; Podman (crun): "executable file `find` not found in $PATH".</summary>
    private static bool MentionsMissingExecutable(string text) =>
        text.Contains("executable file", StringComparison.OrdinalIgnoreCase) && text.Contains("not found", StringComparison.OrdinalIgnoreCase)
        || text.Contains("command that was not found", StringComparison.OrdinalIgnoreCase);

    private static async Task<T> RunAsync<T>(Func<Task<T>> run)
    {
        try
        {
            return await run();
        }
        catch (DockerApiException ex) when (MentionsMissingExecutable(ex.Message))
        {
            throw new ContainerFilesUnavailableException();
        }
        catch (DockerApiException ex) when (ex.IsConflict)
        {
            throw new VolumeBrowseException("The container isn't running, so its files can't be listed. Start it, or download a path as a tar archive.");
        }
    }
}

/// <summary>The container has no <c>find</c> or <c>stat</c> (a distroless or scratch image), so its files can't be listed.</summary>
public sealed class ContainerFilesUnavailableException()
    : VolumeBrowseException("This container's image has no find and stat, so its files can't be listed or edited here. " +
                            "You can still download a path as a tar archive, and browse its volumes from their own pages.");
