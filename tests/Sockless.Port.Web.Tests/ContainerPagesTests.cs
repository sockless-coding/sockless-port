using System.Net;

namespace Sockless.Port.Web.Tests;

/// <summary>Container pages with no engine: they must explain, not fail.</summary>
public sealed class ContainerPagesTests : IDisposable
{
    private readonly PortFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Theory]
    [InlineData("/endpoints/1/containers")]
    [InlineData("/endpoints/1/containers/create")]
    [InlineData("/endpoints/1/containers/web")]
    [InlineData("/endpoints/1/containers/web/logs")]
    [InlineData("/endpoints/1/containers/web/stats")]
    [InlineData("/endpoints/1/containers/web/console")]
    [InlineData("/endpoints/1/containers/web/files")]
    [InlineData("/endpoints/1/containers/web/files?path=/etc")]
    [InlineData("/endpoints/1/containers/web/inspect")]
    public async Task Pages_render_the_offline_explanation(string path)
    {
        var browser = await _factory.CreateSignedInBrowserAsync();
        await _factory.WaitForStateAsync<Sockless.Port.Engines.EndpointOffline>();

        var response = await browser.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("The engine is offline", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("/endpoints/1/containers/-bad")]
    [InlineData("/endpoints/1/containers/a%20b/logs")]
    [InlineData("/endpoints/9/containers")]
    public async Task Invalid_container_or_endpoint_is_not_found(string path)
    {
        var browser = await _factory.CreateSignedInBrowserAsync();

        var response = await browser.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Containers_appear_in_the_navigation()
    {
        var browser = await _factory.CreateSignedInBrowserAsync();

        var html = await browser.GetStringAsync("/endpoints/1/containers", TestContext.Current.CancellationToken);

        Assert.Contains("href=\"/endpoints/1/containers\"", html);
        Assert.Matches("aria-current=\"page\"[^>]*>\\s*<svg[^>]*>.*?</svg>\\s*<span>Containers</span>", System.Text.RegularExpressions.Regex.Replace(html, "\\s+", " ").Replace("> <", "><"));
    }

    [Fact]
    public async Task Bulk_action_while_offline_says_nothing_changed()
    {
        var browser = await _factory.CreateSignedInBrowserAsync();
        var csrf = await PortFactory.GetAntiforgeryTokenAsync(browser, "/endpoints/1/containers");

        var post = await browser.PostAsync("/endpoints/1/containers?handler=Bulk", PortFactory.Form(csrf, new() { ["action"] = "stop", ["ids"] = "abc" }), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);

        var html = await browser.GetStringAsync(post.Headers.Location!.OriginalString, TestContext.Current.CancellationToken);
        Assert.Contains("The engine is offline, so nothing was changed.", html);
    }

    [Theory]
    [InlineData("/endpoints/1/containers")]
    [InlineData("/endpoints/1/stacks")]
    public async Task Update_checks_while_offline_say_the_engine_is_offline(string page)
    {
        var browser = await _factory.CreateSignedInBrowserAsync();
        var csrf = await PortFactory.GetAntiforgeryTokenAsync(browser, page);

        var post = await browser.PostAsync($"{page}?handler=CheckUpdates", PortFactory.Form(csrf, []), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);

        var html = await browser.GetStringAsync(post.Headers.Location!.OriginalString, TestContext.Current.CancellationToken);
        Assert.Contains("The engine is offline", html);
        Assert.DoesNotContain("Check for updates", html);
    }

    [Fact]
    public async Task Pages_carry_a_style_nonce_matching_the_policy()
    {
        var browser = await _factory.CreateSignedInBrowserAsync();

        var response = await browser.GetAsync("/endpoints/1/containers", TestContext.Current.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        var policy = response.Headers.GetValues("Content-Security-Policy").Single();
        var nonce = System.Text.RegularExpressions.Regex.Match(policy, "'nonce-([^']+)'").Groups[1].Value;
        Assert.NotEmpty(nonce);
        // Razor encodes '+' in the base64 nonce as &#x2B;; browsers decode attributes, so compare decoded.
        Assert.Contains($"name=\"csp-style-nonce\" content=\"{nonce}\"", System.Net.WebUtility.HtmlDecode(html));
        Assert.DoesNotContain("unsafe-inline", policy);
    }

    [Fact]
    public async Task A_file_save_while_offline_keeps_the_edits()
    {
        var browser = await _factory.CreateSignedInBrowserAsync();
        await _factory.WaitForStateAsync<Sockless.Port.Engines.EndpointOffline>();
        var csrf = await PortFactory.GetAntiforgeryTokenAsync(browser, "/registries");
        var ct = TestContext.Current.CancellationToken;

        var post = await browser.PostAsync("/endpoints/1/containers/web/files?handler=Save",
            PortFactory.Form(csrf, new() { ["path"] = "/etc/app.json", ["content"] = "{\"edited\": \"<yes>\"}", ["version"] = "abc" }), ct);

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        var html = WebUtility.HtmlDecode(await post.Content.ReadAsStringAsync(ct));
        Assert.Contains("The engine is offline, so nothing was saved.", html);
        Assert.Contains("{\"edited\": \"<yes>\"}</textarea>", html);
        Assert.Contains("data-code-editor=\"json\"", html);
        Assert.Contains("action=\"/endpoints/1/containers/web/files?handler=Save\"", html);

        var root = await browser.PostAsync("/endpoints/1/containers/web/files?handler=Save", PortFactory.Form(csrf, new() { ["path"] = "/", ["content"] = "" }), ct);
        Assert.Equal(HttpStatusCode.NotFound, root.StatusCode);
        var download = await browser.GetAsync("/endpoints/1/containers/web/files?handler=Download&path=/etc/hosts", ct);
        Assert.Equal(HttpStatusCode.NotFound, download.StatusCode);
    }

    [Theory]
    [InlineData("/endpoints/1/containers/web/files")]
    [InlineData("/endpoints/1/volumes/data/files")]
    public async Task File_uploads_and_deletes_while_offline_say_so(string url)
    {
        var browser = await _factory.CreateSignedInBrowserAsync();
        await _factory.WaitForStateAsync<Sockless.Port.Engines.EndpointOffline>();
        var csrf = await PortFactory.GetAntiforgeryTokenAsync(browser, "/registries");
        var ct = TestContext.Current.CancellationToken;

        var upload = await browser.PostAsync($"{url}?handler=Upload", PortFactory.UploadForm(csrf, "/conf", false, ("cert.pfx", [1, 2])), ct);
        Assert.Equal(HttpStatusCode.Redirect, upload.StatusCode);
        Assert.Contains("The engine is offline, so nothing was changed.", await browser.GetStringAsync(upload.Headers.Location!.OriginalString, ct));

        var delete = await browser.PostAsync($"{url}?handler=Delete", PortFactory.Form(csrf, new() { ["path"] = "/conf/cert.pfx" }), ct);
        Assert.Contains("The engine is offline, so nothing was changed.", await browser.GetStringAsync(delete.Headers.Location!.OriginalString, ct));

        Assert.Equal(HttpStatusCode.NotFound, (await browser.PostAsync($"{url}?handler=Delete", PortFactory.Form(csrf, new() { ["path"] = "/" }), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.PostAsync($"{url}?handler=Upload", PortFactory.UploadForm(csrf, "/../x", false, ("a", [1])), ct)).StatusCode);
    }

    [Fact]
    public async Task File_validation_answers_htmx_without_an_engine()
    {
        var browser = await _factory.CreateSignedInBrowserAsync();
        var csrf = await PortFactory.GetAntiforgeryTokenAsync(browser, "/registries");
        var ct = TestContext.Current.CancellationToken;

        var htmx = new HttpRequestMessage(HttpMethod.Post, "/endpoints/1/containers/web/files?handler=Validate")
        {
            Content = PortFactory.Form(csrf, new() { ["path"] = "/etc/app.yml", ["content"] = "a: 1\na: 2\n" }),
        };
        htmx.Headers.Add("HX-Request", "true");
        var fragment = WebUtility.HtmlDecode(await (await browser.SendAsync(htmx, ct)).Content.ReadAsStringAsync(ct));

        Assert.StartsWith("<div id=\"file-check\"", fragment.TrimStart());
        Assert.Contains("Not valid YAML", fragment);
    }
}
