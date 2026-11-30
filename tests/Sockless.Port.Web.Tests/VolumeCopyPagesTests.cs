using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Port.Access;
using Sockless.Port.Data;
using Sockless.Port.Volumes;

namespace Sockless.Port.Web.Tests;

/// <summary>A volume's snapshots and backups through the pages. The local endpoint stays offline, so only backups (on the server) can be shown.</summary>
public sealed class VolumeCopyPagesTests : IDisposable
{
    private const string Password = "another long password";
    private const string File = "20261130-120000.tar.gz";

    private readonly PortFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private int Local => _factory.LocalEndpoint.Id;

    private string Page => $"/endpoints/{Local}/volumes/data/backups";

    private static async Task<HttpResponseMessage> PostAsync(HttpClient browser, string formPage, string action, Dictionary<string, string> fields)
    {
        var csrf = await PortFactory.GetAntiforgeryTokenAsync(browser, formPage);
        return await browser.PostAsync(action, PortFactory.Form(csrf, fields), TestContext.Current.CancellationToken);
    }

    private async Task<List<(string Action, string? Target)>> AuditAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PortDbContext>();
        return [.. (await db.AuditEntries.OrderBy(e => e.Id).ToListAsync(TestContext.Current.CancellationToken)).Select(e => (e.Action, e.Target))];
    }

    /// <summary>Puts a backup of <c>data</c> in the folder, as a backup would.</summary>
    private async Task<byte[]> StoreBackupAsync()
    {
        var folder = await _factory.Services.GetRequiredService<VolumeBackups>().FolderAsync(Local, "data", TestContext.Current.CancellationToken);
        Directory.CreateDirectory(folder);
        byte[] content = [0x1f, 0x8b, 1, 2, 3];
        await System.IO.File.WriteAllBytesAsync(Path.Combine(folder, File), content, TestContext.Current.CancellationToken);
        return content;
    }

    [Fact]
    public async Task The_page_lists_backups_while_the_engine_is_offline_and_downloads_and_deletes_them()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = await _factory.CreateSignedInBrowserAsync();
        await _factory.WaitForStateAsync<Sockless.Port.Engines.EndpointOffline>();

        var empty = await admin.GetStringAsync(Page, ct);
        Assert.Contains("The engine is offline", empty);
        Assert.Contains("No backups of data yet", empty);
        Assert.Contains("which is offline", empty);

        var content = await StoreBackupAsync();
        var html = await admin.GetStringAsync(Page, ct);
        Assert.Contains(File, html);
        Assert.Contains($"href=\"/endpoints/{Local}/volumes/data/restore?backup={Uri.EscapeDataString(File)}\"", html);

        var download = await PostAsync(admin, Page, $"{Page}?handler=Download", new() { ["file"] = File });
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(content, await download.Content.ReadAsByteArrayAsync(ct));
        Assert.Equal($"data-{File}", download.Content.Headers.ContentDisposition!.FileNameStar ?? download.Content.Headers.ContentDisposition.FileName);
        // Nothing outside the folder's own names is served.
        var outside = await PostAsync(admin, Page, $"{Page}?handler=Download", new() { ["file"] = "../../keys/key.xml" });
        Assert.Equal(HttpStatusCode.Redirect, outside.StatusCode);

        var deleted = await PostAsync(admin, Page, $"{Page}?handler=DeleteBackup", new() { ["file"] = File });
        Assert.Equal(HttpStatusCode.Redirect, deleted.StatusCode);
        Assert.Contains("Deleted the backup", await admin.GetStringAsync(deleted.Headers.Location!.OriginalString, ct));
        Assert.Empty(await _factory.Services.GetRequiredService<VolumeBackups>().ListAsync(Local, "data", ct));

        var audit = await AuditAsync();
        Assert.Contains(("Volumes: download", $"data/{File}"), audit);
        Assert.Contains(("Volumes: delete backup", $"data/{File}"), audit);
    }

    [Fact]
    public async Task Taking_a_copy_while_offline_says_so_and_restoring_needs_an_online_endpoint()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = await _factory.CreateSignedInBrowserAsync();
        await _factory.WaitForStateAsync<Sockless.Port.Engines.EndpointOffline>();

        foreach (var handler in new[] { "Snapshot", "Backup" })
        {
            var post = await PostAsync(admin, Page, $"{Page}?handler={handler}", new() { ["stopContainers"] = "true" });
            Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);
            Assert.Contains("is offline", await admin.GetStringAsync(post.Headers.Location!.OriginalString, ct));
        }

        // No source: back to the list.
        var nothing = await admin.GetAsync($"/endpoints/{Local}/volumes/data/restore", ct);
        Assert.Equal(HttpStatusCode.Redirect, nothing.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/endpoints/{Local}/volumes/data/restore?backup={File}", ct)).StatusCode);

        await StoreBackupAsync();
        var restorePage = $"/endpoints/{Local}/volumes/data/restore?backup={File}";
        var form = await admin.GetStringAsync(restorePage, ct);
        Assert.Contains("Into a new volume", form);
        Assert.Contains("No endpoint you operate is online.", form);
        // The volume can't be read, so replacing it isn't offered.
        Assert.Contains("It can't be read now.", WebUtility.HtmlDecode(form));

        var replace = await PostAsync(admin, restorePage, restorePage, new() { ["Target"] = "replace" });
        Assert.Equal(HttpStatusCode.OK, replace.StatusCode);
        Assert.Contains("can't be read on", WebUtility.HtmlDecode(await replace.Content.ReadAsStringAsync(ct)));
        var into = await PostAsync(admin, restorePage, restorePage, new() { ["Target"] = "new", ["NewName"] = "data-copy", ["TargetEndpointId"] = Local.ToString() });
        Assert.Equal(HttpStatusCode.OK, into.StatusCode);
        Assert.Contains("Choose an endpoint from the list.", await into.Content.ReadAsStringAsync(ct));
        Assert.Contains(await AuditAsync(), a => a == ("Volumes: restore", $"the backup {File} into data-copy"));
    }

    [Fact]
    public async Task Only_administrators_schedule_and_the_maintenance_page_lists_schedules()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = await _factory.CreateSignedInBrowserAsync();

        Assert.Contains("No volume is snapshotted or backed up on a schedule.", await admin.GetStringAsync("/maintenance", ct));
        var invalid = await PostAsync(admin, Page, $"{Page}?handler=Schedule", new()
        {
            ["SnapshotIntervalHours"] = "24", ["SnapshotKeep"] = "0", ["BackupIntervalHours"] = "168", ["BackupKeep"] = "4", ["ScheduleStopContainers"] = "true",
        });
        Assert.Equal(HttpStatusCode.OK, invalid.StatusCode);
        Assert.Contains("Keep 1 to 365 snapshots.", await invalid.Content.ReadAsStringAsync(ct));

        var saved = await PostAsync(admin, Page, $"{Page}?handler=Schedule", new()
        {
            ["SnapshotIntervalHours"] = "24", ["SnapshotKeep"] = "3", ["BackupIntervalHours"] = "168", ["BackupKeep"] = "4", ["ScheduleStopContainers"] = "false",
        });
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        var schedule = await _factory.Services.GetRequiredService<VolumeSchedules>().GetAsync(Local, "data", ct);
        Assert.Equal((24, 3, 168, 4, false), (schedule!.SnapshotIntervalHours, schedule.SnapshotKeep, schedule.BackupIntervalHours, schedule.BackupKeep,
            schedule.StopContainers));
        var maintenance = await admin.GetStringAsync("/maintenance", ct);
        Assert.Contains($"href=\"{Page}\"", maintenance);
        Assert.Contains("Every day, keeping 3", maintenance);
        Assert.Contains("Every week, keeping 4", maintenance);

        // An operator takes copies and restores, but doesn't schedule; a viewer doesn't see the page.
        await PortFactory.CreateUserAsync(admin, "ann", Password, EndpointRole.Operator);
        await PortFactory.CreateUserAsync(admin, "bob", Password, EndpointRole.Viewer);
        var operatorBrowser = await _factory.SignInAsync("ann", Password);
        Assert.Equal(HttpStatusCode.OK, (await operatorBrowser.GetAsync(Page, ct)).StatusCode);
        var refused = await PostAsync(operatorBrowser, Page, $"{Page}?handler=Schedule", new() { ["SnapshotIntervalHours"] = "0", ["BackupIntervalHours"] = "0" });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.NotNull(await _factory.Services.GetRequiredService<VolumeSchedules>().GetAsync(Local, "data", ct));
        var viewer = await _factory.SignInAsync("bob", Password);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(Page, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync($"/endpoints/{Local}/volumes/data/restore?backup={File}", ct)).StatusCode);

        // Turning both off removes it.
        var off = await PostAsync(admin, Page, $"{Page}?handler=Schedule", new()
        {
            ["SnapshotIntervalHours"] = "0", ["SnapshotKeep"] = "3", ["BackupIntervalHours"] = "0", ["BackupKeep"] = "4",
        });
        Assert.Equal(HttpStatusCode.Redirect, off.StatusCode);
        Assert.Null(await _factory.Services.GetRequiredService<VolumeSchedules>().GetAsync(Local, "data", ct));
    }
}
