using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Sockless.Port.Web.Tests;

/// <summary>What a phone or computer needs to install it as an app.</summary>
public sealed partial class InstallTests : IDisposable
{
    private readonly PortFactory _factory = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Everything_it_needs_is_there_without_signing_in()
    {
        var browser = _factory.CreateBrowser();
        var manifest = await browser.GetAsync("/manifest.webmanifest", Ct);
        Assert.Equal("application/manifest+json", manifest.Content.Headers.ContentType?.MediaType);
        var icons = JsonNode.Parse(await manifest.Content.ReadAsStringAsync(Ct))!["icons"]!.AsArray().Select(icon => (string)icon!["src"]!);
        foreach (var icon in icons.Append("/icons/apple-touch-icon.png"))
            Assert.Equal("image/png", (await browser.GetAsync(icon, Ct)).Content.Headers.ContentType?.MediaType);

        // One file that is missing, and the browser doesn't install the service worker at all.
        var worker = await browser.GetStringAsync("/sw.js", Ct);
        var files = FilePattern().Matches(worker.Split("];")[0]).Select(m => m.Groups[1].Value).ToList();
        Assert.Contains("/offline.html", files);
        foreach (var file in files)
            Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync(file, Ct)).StatusCode);
    }

    [Fact]
    public async Task The_service_worker_keeps_no_pages()
    {
        var worker = await _factory.CreateBrowser().GetStringAsync("/sw.js", Ct);
        Assert.DoesNotContain("cache.put", worker);
        Assert.All(FilePattern().Matches(worker.Split("];")[0]).Select(m => m.Groups[1].Value), file => Assert.Matches(@"^/(offline\.html|favicon\.svg|css/.+|fonts/.+)$", file));
    }

    [GeneratedRegex("'(/[^']+)'")]
    private static partial Regex FilePattern();
}
