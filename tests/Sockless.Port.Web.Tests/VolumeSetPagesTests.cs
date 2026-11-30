using System.Net;
using Microsoft.EntityFrameworkCore;
using Sockless.Port.Data;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Port.Access;
using Sockless.Port.Volumes;

namespace Sockless.Port.Web.Tests;

/// <summary>A stack's and a container's volumes copied together, through their pages. The local endpoint stays offline, so only backups are listed.</summary>
public sealed class VolumeSetPagesTests : IDisposable
{
    private const string Password = "another long password";
    private readonly PortFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private int Local => _factory.LocalEndpoint.Id;

    private static async Task<HttpResponseMessage> PostAsync(HttpClient browser, string formPage, string action, Dictionary<string, string> fields)
    {
        var csrf = await PortFactory.GetAntiforgeryTokenAsync(browser, formPage);
        return await browser.PostAsync(action, PortFactory.Form(csrf, fields), TestContext.Current.CancellationToken);
    }

    /// <summary>A backup of <paramref name="volume"/> taken with <paramref name="group"/>, as a set's would be.</summary>
    private async Task StoreAsync(string volume, string group, string stamp = "20261130-120000")
    {
        var folder = await _factory.Services.GetRequiredService<VolumeBackups>().FolderAsync(Local, volume, TestContext.Current.CancellationToken);
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"{stamp}@{group}.tar.gz"), [0x1f, 0x8b, 1], TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_containers_tab_lists_its_sets_while_offline_and_deletes_them()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = await _factory.CreateSignedInBrowserAsync();
        await _factory.WaitForStateAsync<Sockless.Port.Engines.EndpointOffline>();
        var page = $"/endpoints/{Local}/containers/web/backups";

        var empty = await admin.GetStringAsync(page, ct);
        Assert.Contains("The engine is offline", empty);
        Assert.Contains("None yet.", empty);

        await StoreAsync("web_data", "container-web");
        await StoreAsync("web_logs", "container-web");
        await StoreAsync("other", "container-db");
        var html = await admin.GetStringAsync(page, ct);
        Assert.Contains($"href=\"/endpoints/{Local}/volumes/web_data/backups\"", html);
        Assert.Contains($"href=\"/endpoints/{Local}/volumes/web_logs/backups\"", html);
        Assert.DoesNotContain("/volumes/other/backups", html);
        // Restoring needs the engine; deleting backups doesn't.
        Assert.DoesNotContain("Restore all", html);

        var take = await PostAsync(admin, page, $"{page}?handler=Take", new() { ["kind"] = "backups", ["stopContainers"] = "true" });
        Assert.Equal(HttpStatusCode.Redirect, take.StatusCode);
        Assert.Contains("The engine is offline", await admin.GetStringAsync(take.Headers.Location!.OriginalString, ct));

        var deleted = await PostAsync(admin, page, $"{page}?handler=Delete", new() { ["kind"] = "backups", ["stamp"] = "20261130-120000" });
        Assert.Equal(HttpStatusCode.Redirect, deleted.StatusCode);
        Assert.Contains("Deleted the backups of web_data, web_logs.", await admin.GetStringAsync(deleted.Headers.Location!.OriginalString, ct));
        var backups = _factory.Services.GetRequiredService<VolumeBackups>();
        Assert.Empty(await backups.ListAsync(Local, "web_data", ct));
        Assert.Single(await backups.ListAsync(Local, "other", ct));

        await using var scope = _factory.Services.CreateAsyncScope();
        var audit = await scope.ServiceProvider.GetRequiredService<PortDbContext>().AuditEntries.Select(e => new { e.Action, e.Target }).ToListAsync(ct);
        Assert.Contains(audit, a => a.Action == "Containers: back up volumes");
        Assert.Contains(audit, a => a.Action == "Containers: delete volume copies" && a.Target == "web: backups of 20261130-120000");
    }

    [Fact]
    public async Task A_stacks_tab_lists_its_sets_and_is_for_operators()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = await _factory.CreateSignedInBrowserAsync();
        await _factory.WaitForStateAsync<Sockless.Port.Engines.EndpointOffline>();
        var created = await PostAsync(admin, $"/endpoints/{Local}/stacks/create", $"/endpoints/{Local}/stacks/create", new()
        {
            ["Input.Name"] = "shop",
            ["Input.Compose"] = "services:\n  web:\n    image: nginx:1.27\n    volumes:\n      - data:/srv\nvolumes:\n  data: {}\n",
            ["deploy"] = "false",
        });
        Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
        await StoreAsync("shop_data", "stack-shop");
        var page = $"/endpoints/{Local}/stacks/shop/backups";

        var html = await admin.GetStringAsync(page, ct);
        Assert.Contains("Snapshots and backups", html);
        Assert.Contains($"href=\"/endpoints/{Local}/volumes/shop_data/backups\"", html);
        Assert.Contains($"href=\"{page}\"", await admin.GetStringAsync($"/endpoints/{Local}/stacks/shop", ct));

        await PortFactory.CreateUserAsync(admin, "bob", Password, EndpointRole.Viewer);
        var viewer = await _factory.SignInAsync("bob", Password);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(page, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync($"/endpoints/{Local}/containers/web/backups", ct)).StatusCode);
        Assert.DoesNotContain($"href=\"{page}\"", await viewer.GetStringAsync($"/endpoints/{Local}/stacks/shop", ct));
    }
}
