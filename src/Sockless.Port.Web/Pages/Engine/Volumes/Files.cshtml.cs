using Microsoft.AspNetCore.Mvc;
using Sockless.Port.Access;
using Sockless.Port.Engines;
using Sockless.Port.Volumes;
using Sockless.Port.Web.Infrastructure;

namespace Sockless.Port.Web.Pages.Engine.Volumes;

/// <summary>
/// A volume's files, read through <see cref="VolumeBrowser"/>. Opening the browser starts a
/// helper container, so it's a POST; reading and downloading only use the open one. A text file
/// opens in an editor, and saving it (a POST) writes through a helper of its own.
/// </summary>
[RequestSizeLimit(FileUploads.MaxBytes)]
[RequestFormLimits(MultipartBodyLengthLimit = FileUploads.MaxBytes)]
public sealed class FilesModel(EngineConnections connections, VolumeBrowser browser) : VolumePageModel(connections, browser)
{
    /// <summary>A volume's files can hold anything (keys, databases): operators only.</summary>
    protected override EndpointPermission ReadPermission => EndpointPermission.Operate;

    /// <summary>The path from the query, normalized; null when it leaves the volume.</summary>
    public string? CurrentPath { get => Editor.Path; private set => Editor.Path = value; }

    public VolumeListing? Listing { get; private set; }

    /// <summary>Why the listing is missing (other than the browser being closed).</summary>
    public string? BrowseError { get; private set; }

    /// <summary>No helper is open: show the button that opens one.</summary>
    public bool Closed { get; private set; }

    public string HelperImage => Browser.HelperImage;

    /// <summary>The text file shown, or the draft after a failed save.</summary>
    public FileEditor Editor { get; } = new();

    public async Task<IActionResult> OnGetAsync(string? path, CancellationToken cancellationToken)
    {
        CurrentPath = VolumePath.Normalize(path);
        if (Client is not { } client || Volume is null)
            return Page();
        if (CurrentPath is null)
        {
            BrowseError = "That path leaves the volume.";
            return Page();
        }
        if (!BrowserOpen)
        {
            Closed = true;
            return Page();
        }
        try
        {
            Listing = await Browser.ListAsync(Connection, client, VolumeName, CurrentPath, cancellationToken);
            if (Listing.Self.Kind == VolumeEntryKind.File)
                Editor.TextFile = await Browser.ReadTextAsync(Connection, client, VolumeName, Listing.Self, cancellationToken);
        }
        catch (VolumeBrowserClosedException)
        {
            Closed = true;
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

    /// <summary>Starts the helper (pulling its image if needed) and shows the path.</summary>
    public async Task<IActionResult> OnPostOpenAsync(string? path, CancellationToken cancellationToken)
    {
        var target = VolumePath.Normalize(path) ?? "/";
        if (Client is not { } client)
        {
            Flash.Error(TempData, "The engine is offline, so the file browser can't start.");
            return ToPath(target);
        }
        try
        {
            await Browser.OpenAsync(Connection, client, VolumeName, cancellationToken);
        }
        catch (VolumeBrowseException ex)
        {
            Flash.Error(TempData, ex.Message);
        }
        catch (Exception ex) when (EngineFailures.IsFailure(ex, cancellationToken))
        {
            Flash.Error(TempData, $"The file browser couldn't start: {EngineFailures.Describe(ex, Connection)}");
        }
        return ToPath(target);
    }

    public async Task<IActionResult> OnPostCloseAsync(CancellationToken cancellationToken)
    {
        await TryEngineAsync(client => Browser.ReleaseAsync(Connection, client, VolumeName, cancellationToken), "Closed the file browser and removed its helper container.");
        return RedirectToPage("/Engine/Volumes/Detail", new { endpointId = EndpointId, volumeName = VolumeName });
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
        AuditTrail.Action(HttpContext, overwrite ? "Volumes: overwrite file" : skipCheck ? "Volumes: save file unchecked" : "Volumes: save file");
        AuditTrail.Target(HttpContext, $"{VolumeName}:{target}");
        content ??= "";

        var client = Volume is null ? null : Client;
        if (await Editor.SaveAsync(target, content, version, overwrite, skipCheck,
                client is null ? null : saveVersion => Browser.SaveTextAsync(Connection, client, VolumeName, target, content, saveVersion, cancellationToken),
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
        AuditTrail.Action(HttpContext, overwrite ? "Volumes: upload files, replacing" : "Volumes: upload files");
        AuditTrail.Target(HttpContext, $"{VolumeName}:{FileUploads.AuditTarget(folder, uploads)}");
        await TryFileChangeAsync(async client =>
        {
            await Browser.UploadAsync(Connection, client, VolumeName, folder, FileUploads.From(uploads), overwrite, cancellationToken);
        }, $"Uploaded {FileUploads.Describe(uploads)} to {folder}.");
        return ToPath(folder);
    }

    /// <summary>Deletes a file (or a link itself), never a folder.</summary>
    public async Task<IActionResult> OnPostDeleteAsync(string? path, CancellationToken cancellationToken)
    {
        var target = VolumePath.Normalize(path);
        if (target is null or "/")
            return NotFound();
        AuditTrail.Action(HttpContext, "Volumes: delete file");
        AuditTrail.Target(HttpContext, $"{VolumeName}:{target}");
        var deleted = await TryFileChangeAsync(async client =>
        {
            await Browser.DeleteAsync(Connection, client, VolumeName, target, cancellationToken);
        }, $"Deleted {target}.");
        return ToPath(deleted ? VolumePath.Parent(target)! : target);
    }

    /// <summary>After a refused save or a Validate: the file's details, when the browser is still open.</summary>
    private async Task ShowListingAsync(string target, CancellationToken cancellationToken)
    {
        if (Client is not { } client || Volume is null || !BrowserOpen)
            return;
        try
        {
            Listing = await Browser.ListAsync(Connection, client, VolumeName, target, cancellationToken);
        }
        catch (Exception ex) when (ex is VolumeBrowseException || EngineFailures.IsFailure(ex, cancellationToken))
        {
        }
    }

    /// <summary>One regular file, as it is.</summary>
    public async Task<IActionResult> OnGetDownloadAsync(string? path, CancellationToken cancellationToken)
    {
        var target = VolumePath.Normalize(path);
        if (target is null or "/" || Client is not { } client)
            return NotFound();
        try
        {
            await Browser.DownloadFileAsync(Connection, client, VolumeName, target, async (entry, data) =>
            {
                Response.ContentType = "application/octet-stream";
                Response.ContentLength = entry.Size;
                Response.Headers.ContentDisposition = Downloads.Attachment(entry.Name);
                await data.CopyToAsync(Response.Body, cancellationToken);
            }, cancellationToken);
            return new EmptyResult();
        }
        catch (Exception ex) when (!Response.HasStarted && (ex is VolumeBrowseException || EngineFailures.IsFailure(ex, cancellationToken)))
        {
            Flash.Error(TempData, ex is VolumeBrowseException ? ex.Message : EngineFailures.Describe(ex, Connection));
            return ToPath(VolumePath.Parent(target) ?? "/");
        }
    }

    /// <summary>A directory (or anything) as a tar archive, as <c>docker cp</c> makes it.</summary>
    public async Task<IActionResult> OnGetArchiveAsync(string? path, CancellationToken cancellationToken)
    {
        var target = VolumePath.Normalize(path);
        if (target is null || Client is not { } client)
            return NotFound();
        var name = target == "/" ? ShortName(VolumeName) : VolumePath.Name(target);
        try
        {
            await Browser.DownloadArchiveAsync(Connection, client, VolumeName, target, async archive =>
            {
                Response.ContentType = "application/x-tar";
                Response.Headers.ContentDisposition = Downloads.Attachment(name + ".tar");
                await archive.CopyToAsync(Response.Body, cancellationToken);
            }, cancellationToken);
            return new EmptyResult();
        }
        catch (Exception ex) when (!Response.HasStarted && (ex is VolumeBrowseException || EngineFailures.IsFailure(ex, cancellationToken)))
        {
            Flash.Error(TempData, ex is VolumeBrowseException ? ex.Message : EngineFailures.Describe(ex, Connection));
            return ToPath(target);
        }
    }

    private RedirectToPageResult ToPath(string path) =>
        RedirectToPage("/Engine/Volumes/Files", new { endpointId = EndpointId, volumeName = VolumeName, path = path == "/" ? null : path });
}
