using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Port.Access;
using Sockless.Port.Data;
using Sockless.Port.Engines;

namespace Sockless.Port.Web.Tests;

/// <summary>Turning a stack's bind mounts into volumes, against a local engine where nothing listens.</summary>
public sealed class StackBindMountPagesTests : IDisposable
{
    private const string Password = "another long password";
    private readonly PortFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private int Local => _factory.LocalEndpoint.Id;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Page => $"/endpoints/{Local}/stacks/shop/bind-mounts";

    private async Task<HttpClient> ArrangeAsync()
    {
        var admin = await _factory.CreateSignedInBrowserAsync();
        await _factory.WaitForStateAsync<EndpointOffline>();
        var token = await PortFactory.GetAntiforgeryTokenAsync(admin, $"/endpoints/{Local}/stacks/create");
        var created = await admin.PostAsync($"/endpoints/{Local}/stacks/create", PortFactory.Form(token, new()
        {
            ["Input.Name"] = "shop",
            ["Input.Compose"] = "services:\n  web:\n    image: nginx:1.27\n    volumes:\n      - /srv/shop/html:/usr/share/nginx/html\n",
            ["deploy"] = "false",
        }), Ct);
        Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
        return admin;
    }

    [Fact]
    public async Task The_page_says_why_nothing_can_be_done_while_offline()
    {
        var admin = await ArrangeAsync();

        var html = await admin.GetStringAsync(Page, Ct);

        Assert.Contains("Turn bind mounts into volumes", html);
        Assert.Contains("is offline, so the stack&#x27;s containers can&#x27;t be read", html);
        Assert.DoesNotContain("Copy into volumes and deploy", html);
    }

    [Fact]
    public async Task Converting_while_offline_is_refused_and_audited()
    {
        var admin = await ArrangeAsync();
        var token = await PortFactory.GetAntiforgeryTokenAsync(admin, Page);

        var post = await admin.PostAsync(Page, PortFactory.Form(token, new()
        {
            ["Rows[0].HostPath"] = "/srv/shop/html",
            ["Rows[0].Selected"] = "true",
            ["Rows[0].Volume"] = "html",
        }), Ct);

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.Contains("is offline", await post.Content.ReadAsStringAsync(Ct));
        await using var scope = _factory.Services.CreateAsyncScope();
        var audit = await scope.ServiceProvider.GetRequiredService<PortDbContext>().AuditEntries.Select(e => new { e.Action, e.Target, e.Outcome }).ToListAsync(Ct);
        Assert.Contains(audit, a => a.Action == "Stacks: bind mounts to volumes" && a.Target == "shop: /srv/shop/html into html" && a.Outcome == Sockless.Port.Audit.AuditOutcome.Failed);
    }

    [Fact]
    public async Task A_viewer_cant_open_the_page()
    {
        var admin = await ArrangeAsync();
        await PortFactory.CreateUserAsync(admin, "ann", Password, EndpointRole.Viewer);
        var viewer = await _factory.SignInAsync("ann", Password);

        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(Page, Ct)).StatusCode);
    }
}
