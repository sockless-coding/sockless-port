using System.Net;
using Sockless.Port.Access;
using Sockless.Port.Engines;

namespace Sockless.Port.Web.Tests;

/// <summary>Making a stack from containers, against a local engine where nothing listens.</summary>
public sealed class StackFromContainersPagesTests : IDisposable
{
    private const string Password = "another long password";
    private const string Page = "/endpoints/1/stacks/create/containers";

    private readonly PortFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<HttpClient> ArrangeAsync()
    {
        var browser = await _factory.CreateSignedInBrowserAsync();
        await _factory.WaitForStateAsync<EndpointOffline>();
        return browser;
    }

    [Fact]
    public async Task Create_stack_offers_it_as_a_tab_and_the_page_says_the_endpoint_is_offline()
    {
        var browser = await ArrangeAsync();

        var create = await browser.GetStringAsync("/endpoints/1/stacks/create", Ct);
        var html = await browser.GetStringAsync(Page, Ct);

        Assert.Contains($"href=\"{Page}\"", create);
        Assert.Contains("From containers", html);
        Assert.Contains("The engine is offline", html);
        Assert.DoesNotContain("Check and make the file", html);
    }

    [Fact]
    public async Task Converting_on_an_offline_endpoint_is_refused_and_audited()
    {
        var browser = await ArrangeAsync();
        var token = await PortFactory.GetAntiforgeryTokenAsync(browser, "/endpoints/1/stacks/create");

        var post = await browser.PostAsync(Page, PortFactory.Form(token, new()
        {
            ["name"] = "app",
            ["ids"] = "web",
            ["Input.Compose"] = "services:\n  web:\n    image: nginx:1.27\n",
        }), Ct);

        Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);
        Assert.Equal($"{Page}?ids=web&name=app", post.Headers.Location!.OriginalString);
        Assert.Contains("The engine is offline, so nothing was changed.", await browser.GetStringAsync(post.Headers.Location.OriginalString, Ct));
        var audit = await browser.GetStringAsync("/audit?outcome=Failed", Ct);
        Assert.Contains("Stacks: convert containers", audit);
    }

    [Fact]
    public async Task Make_a_stack_in_the_container_list_opens_the_page_with_the_selection()
    {
        var browser = await ArrangeAsync();
        var token = await PortFactory.GetAntiforgeryTokenAsync(browser, "/endpoints/1/stacks/create");

        var post = await browser.PostAsync("/endpoints/1/containers?handler=Bulk", new FormUrlEncodedContent(
        [
            new("__RequestVerificationToken", token),
            new("action", "stack"),
            new("ids", "web"),
            new("ids", "db"),
        ]), Ct);

        Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);
        Assert.Equal($"{Page}?ids=web&ids=db", post.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task A_viewer_cant_open_the_page()
    {
        var admin = await ArrangeAsync();
        await PortFactory.CreateUserAsync(admin, "ann", Password, EndpointRole.Viewer);
        var viewer = await _factory.SignInAsync("ann", Password);

        var response = await viewer.GetAsync(Page, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
