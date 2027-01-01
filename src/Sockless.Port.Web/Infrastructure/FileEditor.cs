using System.Text.Json;
using Sockless.Port.Volumes;

namespace Sockless.Port.Web.Infrastructure;

/// <summary>
/// The text file editor of the volume and container file browsers: what it shows (the file, or
/// after a failed save the user's draft with the reason) and the save's checks. Rendered by
/// <c>_FileEditor</c> and <c>_FileCheck</c>.
/// </summary>
public sealed class FileEditor
{
    /// <summary>The path shown, normalized; null when it leaves the root.</summary>
    public string? Path { get; set; } = "/";

    /// <summary>The file shown, read for the editor.</summary>
    public VolumeTextFile? TextFile { get; set; }

    /// <summary>After a failed save: what the user wrote, shown again so nothing is lost.</summary>
    public string? Draft { get; private set; }

    /// <summary>After a failed save: the version the draft was edited from.</summary>
    public string? DraftVersion { get; private set; }

    public string? SaveError { get; private set; }

    /// <summary>The save failed because the file changed meanwhile: offer to overwrite it.</summary>
    public bool Conflict { get; private set; }

    /// <summary>The save failed because the text isn't valid JSON or YAML: offer to save it anyway.</summary>
    public bool Invalid { get; private set; }

    /// <summary>The syntax check of the text (after Validate or a refused save); null when it wasn't checked.</summary>
    public IReadOnlyList<SyntaxProblem>? Problems { get; private set; }

    /// <summary>Problems with a line, for the editor's gutter (<c>[{ line, message }]</c>).</summary>
    public string Diagnostics => JsonSerializer.Serialize(
        (Problems ?? []).Where(p => p.Line is not null).Select(p => new Diagnostic(p.Line!.Value, p.Message)),
        DiagnosticJson.Default.IEnumerableDiagnostic);

    /// <summary>The text the editor shows, and the version a save names.</summary>
    public (string Text, string? Version)? Content => Draft is not null ? (Draft, DraftVersion) : TextFile is { Text: { } text } ? (text, TextFile.Version) : null;

    /// <summary>CodeMirror's highlighting for the file, by its extension.</summary>
    public static string Language(string path) => VolumeSyntax.Language(path) switch
    {
        "JSON" => "json",
        "YAML" => "yaml",
        _ => "text",
    };

    /// <summary>Validate: checks the text as JSON or YAML, and keeps it as the draft.</summary>
    public void Check(string path, string content, string? version)
    {
        Path = path;
        Problems = VolumeSyntax.Check(path, content);
        ShowDraft(path, content, version);
    }

    /// <summary>
    /// Checks the text (unless <paramref name="skipCheck"/>) and hands it to <paramref name="save"/>.
    /// On failure the draft is kept with the reason, and the method returns false.
    /// </summary>
    /// <param name="save">Writes the text, naming the version it was edited from (null with <paramref name="overwrite"/>); null when the engine is offline.</param>
    /// <param name="describe">The message for an engine failure; null for exceptions that aren't one, which are thrown on.</param>
    public async Task<bool> SaveAsync(string path, string content, string? version, bool overwrite, bool skipCheck,
        Func<string?, Task>? save, Func<Exception, string?> describe)
    {
        string error;
        if (save is null)
        {
            error = "The engine is offline, so nothing was saved.";
        }
        else if (!skipCheck && VolumeSyntax.Check(path, content) is { Count: > 0 } problems)
        {
            Problems = problems;
            Invalid = true;
            error = $"It isn't valid {VolumeSyntax.Language(path)}, so it wasn't saved. Fix it, or save it with the errors if the program reading it expects that.";
        }
        else
        {
            try
            {
                await save(overwrite ? null : version);
                return true;
            }
            catch (VolumeFileChangedException ex)
            {
                Conflict = true;
                error = ex.Message;
            }
            catch (VolumeBrowseException ex)
            {
                error = ex.Message;
            }
            catch (Exception ex) when (describe(ex) is { } message)
            {
                error = message;
            }
        }
        SaveError = error;
        ShowDraft(path, content, version);
        return false;
    }

    private void ShowDraft(string path, string content, string? version)
    {
        Path = path;
        Draft = content;
        DraftVersion = version;
    }
}

/// <summary>What <c>_FileEditor</c> needs besides the <see cref="FileEditor"/>: where to post, and what to say about saving.</summary>
/// <param name="SaveUrl">The page's Save handler; the form posts <c>path</c>, <c>content</c>, <c>version</c>, <c>overwrite</c> and <c>skipCheck</c>.</param>
/// <param name="ValidateUrl">The page's Validate handler, answering htmx with <c>_FileCheck</c>.</param>
/// <param name="ReopenUrl">The file's page, to see the newer version after a conflict.</param>
/// <param name="Hint">Says where the change lands and when programs see it.</param>
/// <param name="ReadOnly">Why it can't be saved (a read-only mount); null when it can.</param>
public sealed record FileEditorView(FileEditor Editor, string SaveUrl, string ValidateUrl, string ReopenUrl, string Hint, string? ReadOnly = null);

/// <summary>What <c>_FilePath</c> and <c>_FileListing</c> show: a folder's entries, or a file's details, with links built by the page.</summary>
/// <param name="RootName">The breadcrumb's first segment (the volume's or container's name).</param>
/// <param name="Path">The path shown, normalized.</param>
/// <param name="Browse">The page showing a path.</param>
/// <param name="Download">Downloads a regular file.</param>
/// <param name="Archive">Downloads a path as a tar archive.</param>
/// <param name="Writable">Whether a file can be saved (else the editor only shows it).</param>
/// <param name="Badge">A word or two beside an entry (e.g. that a volume is mounted there); null for none.</param>
/// <param name="FollowsLinks">Links lead somewhere that can be opened (a container), rather than being shown only (a volume).</param>
/// <param name="LinkTarget">Where the link shown leads, when it does.</param>
/// <param name="NotEditable">Why the file shown can't be opened in the editor, when it can't.</param>
/// <param name="UploadUrl">The page's Upload handler; the form posts <c>path</c> (the folder), <c>uploads</c> and <c>overwrite</c>.</param>
/// <param name="DeleteUrl">The page's Delete handler; the form posts <c>path</c>.</param>
/// <param name="ChangeHint">Where uploaded files land, when that needs saying.</param>
public sealed record FileListingView(
    string RootName,
    string Path,
    VolumeListing? Listing,
    Func<string, string> Browse,
    Func<string, string> Download,
    Func<string, string> Archive,
    Func<VolumeEntry, bool> Writable,
    Func<VolumeEntry, string?>? Badge = null,
    bool FollowsLinks = false,
    string? LinkTarget = null,
    string? NotEditable = null,
    string? UploadUrl = null,
    string? DeleteUrl = null,
    string? ChangeHint = null);

/// <summary>The files of an upload form, shared by the volume and container file browsers.</summary>
public static class FileUploads
{
    /// <summary>Largest upload accepted, all files together: 2 GB.</summary>
    public const long MaxBytes = 2L * 1024 * 1024 * 1024;

    public const int MaxFiles = 100;

    /// <summary>The files to write, named as they'll be in the folder.</summary>
    /// <exception cref="VolumeBrowseException">There are none, too many, or one has an unusable name.</exception>
    public static IReadOnlyList<FileUpload> From(IReadOnlyList<IFormFile> uploads) => uploads.Count switch
    {
        0 => throw new VolumeBrowseException("Choose at least one file to upload."),
        > MaxFiles => throw new VolumeBrowseException($"Upload at most {MaxFiles} files at a time."),
        _ => [.. uploads.Select(u => new FileUpload(
            VolumePath.FileName(u.FileName) ?? throw new VolumeBrowseException($"'{u.FileName}' can't be used as a file name."), u.OpenReadStream))],
    };

    /// <summary>The upload for messages and the audit log: the file, or how many.</summary>
    public static string Describe(IReadOnlyList<IFormFile> uploads) =>
        uploads is [var one] ? VolumePath.FileName(one.FileName) ?? "1 file" : $"{uploads.Count} files";

    /// <summary>What the audit log names: each file's path, the first few of many.</summary>
    public static string AuditTarget(string folder, IReadOnlyList<IFormFile> uploads) =>
        uploads.Count == 0 ? folder : string.Join(", ", uploads.Take(10).Select(u => VolumePath.Combine(folder, VolumePath.FileName(u.FileName) ?? "?")))
            + (uploads.Count > 10 ? $" and {uploads.Count - 10} more" : "");
}
