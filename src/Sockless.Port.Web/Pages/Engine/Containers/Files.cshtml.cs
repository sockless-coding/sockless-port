using Microsoft.AspNetCore.Mvc;
using Sockless.Port.Access;
using Sockless.Port.Containers;
using Sockless.Port.Docker.Models;
using Sockless.Port.Engines;
using Sockless.Port.Volumes;
using Sockless.Port.Web.Infrastructure;

namespace Sockless.Port.Web.Pages.Engine.Containers;

/// <summary>
/// A container's files as it sees them, its volumes and bind mounts included, read through
/// <see cref="ContainerFiles"/> (an exec of <c>find</c> and <c>stat</c> while it runs). A text
/// file opens in the editor, and saving it (a POST) writes through the archive API. Downloading
/// a path works on a stopped container and on images without those tools too.
/// </summary>
[RequestSizeLimit(FileUploads.MaxBytes)]
[RequestFormLimits(MultipartBodyLengthLimit = FileUploads.MaxBytes)]
public sealed class FilesModel(EngineConnections connections, ContainerFiles files) : ContainerPageModel(connections)
{
    /// <summary>A container's files can hold anything (keys, databases): operators only, as for its console.</summary>
    protected override EndpointPermission ReadPermission => EndpointPermission.Operate;

    /// <summary>The path from the query, normalized; null when it isn't a path.</summary>
    public string? CurrentPath { get => Editor.Path; private set => Editor.Path = value; }

    public VolumeListing? Listing { get; private set; }

    /// <summary>Why the listing is missing.</summary>
    public string? BrowseError { get; private set; }

    /// <summary>The image has no <c>find</c> or <c>stat</c>: only downloads work.</summary>
    public bool Unavailable { get; private set; }

    /// <summary>Where the link shown leads, when it's one.</summary>
    public string? LinkTarget { get; private set; }

    /// <summary>The text file shown, or the draft after a failed save.</summary>
    public FileEditor Editor { get; } = new();

    /// <summary>The mount the current path is in; null when it's in the container's own filesystem.</summary>
    public MountPoint? CurrentMount => ContainerFiles.MountAt(Container?.Mounts, CurrentPath ?? "/");

    /// <summary>Whether a file at <paramref name="path"/> can be saved.</summary>
    public bool Writable(string path) => Container is { } container && ContainerFiles.IsWritable(container, path);

    public async Task<IActionResult> OnGetAsync(string? path, CancellationToken cancellationToken)
    {
        CurrentPath = VolumePath.Normalize(path);
        if (Client is not { } client || Container is null)
            return Page();
        if (CurrentPath is null)
        {
            BrowseError = "That isn't a path in the container.";
            return Page();
        }
        if (!IsRunning)
            return Page();
        try
        {
            Listing = await files.ListAsync(client, Container.Id, CurrentPath, cancellationToken);
            if (Listing.Self.Kind == VolumeEntryKind.Link)
                LinkTarget = await files.ResolveLinkAsync(client, Container.Id, CurrentPath, cancellationToken);
            else if (Listing.Self.Kind == VolumeEntryKind.File)
                Editor.TextFile = await files.ReadTextAsync(client, Container.Id, Listing.Self, cancellationToken);
        }
        catch (ContainerFilesUnavailableException ex)
        {
            Unavailable = true;
            BrowseError = ex.Message;
        }
        catch (VolumeBrowseException ex)
        {
            BrowseError = ex.Message;
        }
        catch (Exception ex) when (EngineFailures.IsFailure(ex, cancellationToken))
        {
            BrowseError = EngineFailures.Describe(ex, Connection);
        }
        return Page();
    }

    /// <summary>Checks the editor's text as JSON or YAML without saving it: the result for htmx, else the page with the draft.</summary>
    [NoAudit]
    public async Task<IActionResult> OnPostValidateAsync(string? path, string? content, string? version, CancellationToken cancellationToken)
    {
        var target = VolumePath.Normalize(path);
        if (target is null or "/")
            return NotFound();
        Editor.Check(target, content ?? "", version);
        if (Request.Headers.ContainsKey("HX-Request"))
            return Partial("_FileCheck", Editor);
        await ShowListingAsync(target, cancellationToken);
        return Page();
    }

    /// <summary>
    /// Writes the editor's text to the file. When the save fails, the page shows the text again
    /// with the reason instead of redirecting, so the edits survive. JSON and YAML are checked
    /// first, unless <paramref name="skipCheck"/>; when the file changed since it was opened,
    /// <paramref name="overwrite"/> replaces it anyway.
    /// </summary>
    public async Task<IActionResult> OnPostSaveAsync(string? path, string? content, string? version, bool overwrite, bool skipCheck,
        CancellationToken cancellationToken)
    {
        var target = VolumePath.Normalize(path);
        if (target is null or "/")
            return NotFound();
        AuditTrail.Action(HttpContext, overwrite ? "Containers: overwrite file" : skipCheck ? "Containers: save file unchecked" : "Containers: save file");
        AuditTrail.Target(HttpContext, $"{DisplayName}:{target}");
        content ??= "";

        var client = Container is null ? null : Client;
        Func<string?, Task>? save = client is null ? null : async saveVersion =>
        {
            if (!Writable(target))
                throw new VolumeBrowseException($"{target} is in a read-only {(CurrentMountOf(target) is null ? "filesystem" : "mount")}, so it can't be saved.");
            if (!IsRunning)
                throw new VolumeBrowseException("The container isn't running, so nothing was saved. Start it and try again.");
            await files.SaveTextAsync(Connection, client, Container!.Id, target, content, saveVersion, cancellationToken);
        };
        if (await Editor.SaveAsync(target, content, version, overwrite, skipCheck, save,
                ex => EngineFailures.IsFailure(ex, cancellationToken) ? $"Couldn't save {target}: {EngineFailures.Describe(ex, Connection)}" : null))
        {
            Flash.Success(TempData, $"Saved {target}.");
            return ToPath(target);
        }
        // Marks the audit entry as failed.
        ModelState.AddModelError(nameof(content), Editor.SaveError!);
        await ShowListingAsync(target, cancellationToken);
        return Page();
    }

    /// <summary>Puts the chosen files into the folder <paramref name="path"/>; files that exist are replaced only with <paramref name="overwrite"/>.</summary>
    public async Task<IActionResult> OnPostUploadAsync(string? path, List<IFormFile> uploads, bool overwrite, CancellationToken cancellationToken)
    {
        var folder = VolumePath.Normalize(path);
        if (folder is null)
            return NotFound();
        AuditTrail.Action(HttpContext, overwrite ? "Containers: upload files, replacing" : "Containers: upload files");
        AuditTrail.Target(HttpContext, $"{DisplayName}:{FileUploads.AuditTarget(folder, uploads)}");
        await TryFileChangeAsync(async client =>
        {
            RequireChangeable(folder, "uploaded");
            await files.UploadAsync(Connection, client, Container!.Id, folder, FileUploads.From(uploads), overwrite, cancellationToken);
        }, $"Uploaded {FileUploads.Describe(uploads)} to {folder}.");
        return ToPath(folder);
    }

    /// <summary>Deletes a file (or a link itself), never a folder.</summary>
    public async Task<IActionResult> OnPostDeleteAsync(string? path, CancellationToken cancellationToken)
    {
        var target = VolumePath.Normalize(path);
        if (target is null or "/")
            return NotFound();
        AuditTrail.Action(HttpContext, "Containers: delete file");
        AuditTrail.Target(HttpContext, $"{DisplayName}:{target}");
        var deleted = await TryFileChangeAsync(async client =>
        {
            RequireChangeable(target, "deleted");
            await files.DeleteAsync(Connection, client, Container!.Id, target, cancellationToken);
        }, $"Deleted {target}.");
        return ToPath(deleted ? VolumePath.Parent(target)! : target);
    }

    /// <summary>After a refused save or a Validate: the file's details, when the container still runs.</summary>
    private async Task ShowListingAsync(string target, CancellationToken cancellationToken)
    {
        if (Client is not { } client || Container is null || !IsRunning)
            return;
        try
        {
            Listing = await files.ListAsync(client, Container.Id, target, cancellationToken);
        }
        catch (Exception ex) when (ex is VolumeBrowseException || EngineFailures.IsFailure(ex, cancellationToken))
        {
        }
    }

    /// <summary>One regular file, as it is. Works on a stopped container.</summary>
    public async Task<IActionResult> OnGetDownloadAsync(string? path, CancellationToken cancellationToken)
    {
        var target = VolumePath.Normalize(path);
        if (target is null or "/" || Client is not { } client || Container is null)
            return NotFound();
        try
        {
            await files.DownloadFileAsync(client, Container.Id, target, async (size, data) =>
            {
                Response.ContentType = "application/octet-stream";
                Response.ContentLength = size;
                Response.Headers.ContentDisposition = Downloads.Attachment(VolumePath.Name(target));
                await data.CopyToAsync(Response.Body, cancellationToken);
            }, cancellationToken);
            return new EmptyResult();
        }
        catch (Exception ex) when (!Response.HasStarted && (ex is VolumeBrowseException || EngineFailures.IsFailure(ex, cancellationToken)))
        {
            Flash.Error(TempData, DownloadError(ex, target));
            return ToPath(IsRunning ? VolumePath.Parent(target) ?? "/" : "/");
        }
    }

    /// <summary>A directory (or anything) as a tar archive, as <c>docker cp</c> makes it. Works on a stopped container.</summary>
    public async Task<IActionResult> OnGetArchiveAsync(string? path, CancellationToken cancellationToken)
    {
        var target = VolumePath.Normalize(path);
        if (target is null || Client is not { } client || Container is null)
            return NotFound();
        var name = target == "/" ? DisplayName : VolumePath.Name(target);
        try
        {
            await files.DownloadArchiveAsync(client, Container.Id, target, async archive =>
            {
                Response.ContentType = "application/x-tar";
                Response.Headers.ContentDisposition = Downloads.Attachment(name + ".tar");
                await archive.CopyToAsync(Response.Body, cancellationToken);
            }, cancellationToken);
            return new EmptyResult();
        }
        catch (Exception ex) when (!Response.HasStarted && (ex is VolumeBrowseException || EngineFailures.IsFailure(ex, cancellationToken)))
        {
            Flash.Error(TempData, DownloadError(ex, target));
            return ToPath(IsRunning ? VolumePath.Parent(target) ?? "/" : "/");
        }
    }

    private string DownloadError(Exception ex, string target) => ex switch
    {
        VolumeBrowseException => ex.Message,
        // The archive API answers 404 for a path that isn't there (the container exists: LoadAsync found it).
        Docker.DockerApiException { IsNotFound: true } => $"{target} doesn't exist in the container.",
        _ => EngineFailures.Describe(ex, Connection),
    };

    /// <summary>Refuses a change the engine couldn't make, before it's asked.</summary>
    private void RequireChangeable(string path, string done)
    {
        if (Container is null)
            throw new VolumeBrowseException($"The container couldn't be read, so nothing was {done}. Try again.");
        if (!Writable(path))
            throw new VolumeBrowseException($"{path} is in a read-only {(CurrentMountOf(path) is null ? "filesystem" : "mount")}, so nothing was {done}.");
        if (!IsRunning)
            throw new VolumeBrowseException($"The container isn't running, so nothing was {done}. Start it and try again.");
    }

    private MountPoint? CurrentMountOf(string path) => ContainerFiles.MountAt(Container?.Mounts, path);

    private RedirectToPageResult ToPath(string path) =>
        RedirectToPage("/Engine/Containers/Files", new { endpointId = EndpointId, containerId = ContainerId, path = path == "/" ? null : path });
}
