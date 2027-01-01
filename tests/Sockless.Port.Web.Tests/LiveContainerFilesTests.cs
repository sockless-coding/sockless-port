using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Sockless.Port.Docker;
using Sockless.Port.Engines;

namespace Sockless.Port.Web.Tests;

/// <summary>
/// A container's Files tab against a real engine, end to end through forms. Skipped unless
/// <c>SOCKLESS_PORT_TEST_ENGINE</c> is set.
/// </summary>
[Trait("Category", "Integration")]
public sealed partial class LiveContainerFilesTests : IAsyncLifetime
{
    private const string Image = "busybox:1.37";
    private static readonly string? Address = Environment.GetEnvironmentVariable("SOCKLESS_PORT_TEST_ENGINE");
    private readonly string _name = $"sp-webfiles-{Guid.NewGuid():n}"[..24];
    private PortFactory _factory = null!;
    private HttpClient _browser = null!;
    private string _container = "";

    private DockerClient Client => _factory.LocalEndpoint.Client!;

    public async ValueTask InitializeAsync()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Address), "Set SOCKLESS_PORT_TEST_ENGINE to run live engine tests.");
        var ct = TestContext.Current.CancellationToken;
        _factory = new PortFactory(Address!);
        _browser = await _factory.CreateSignedInBrowserAsync();
        await _factory.WaitForStateAsync<EndpointOnline>();
        if (!await Client.ImageExistsAsync(Image, ct))
        {
            await foreach (var _ in Client.PullImageAsync(Image, cancellationToken: ct)) { }
        }
        var created = await Client.CreateContainerAsync(_name, new JsonObject
        {
            ["Image"] = Image,
            ["Cmd"] = new JsonArray("sh", "-c", "mkdir -p /etc/app && echo 'port: 1' > /etc/app/app.yml && echo hi > /data/hello.txt && sleep 300"),
            ["HostConfig"] = new JsonObject
            {
                ["Mounts"] = new JsonArray(
                    new JsonObject { ["Type"] = "volume", ["Source"] = _name, ["Target"] = "/data" },
                    new JsonObject { ["Type"] = "volume", ["Source"] = _name, ["Target"] = "/ro", ["ReadOnly"] = true }),
            },
        }, ct);
        _container = created.Id;
        await Client.StartContainerAsync(_container, ct);
        for (var i = 0; i < 50 && (await Client.RunExecAsync(_container, ["test", "-f", "/data/hello.txt"], cancellationToken: ct)).ExitCode is not 0; i++)
            await Task.Delay(100, ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_factory is null)
            return;
        try
        {
            await Client.RemoveContainerAsync(_container, force: true);
            await Client.RemoveVolumeAsync(_name, force: true);
        }
        catch (Exception ex) when (ex is DockerApiException or NullReferenceException)
        {
        }
        _factory.Dispose();
    }

    private async Task<HttpResponseMessage> PostAsync(string formPage, string action, Dictionary<string, string> fields)
    {
        var csrf = await PortFactory.GetAntiforgeryTokenAsync(_browser, formPage);
        return await _browser.PostAsync(action, PortFactory.Form(csrf, fields), TestContext.Current.CancellationToken);
    }

    [GeneratedRegex("name=\"version\" value=\"([0-9a-f]{64})\"")]
    private static partial Regex VersionField();

    [Fact]
    public async Task Browses_edits_and_downloads_a_containers_files()
    {
        var ct = TestContext.Current.CancellationToken;
        var url = $"/endpoints/1/containers/{_name}/files";

        // The tab, the root with its mounts badged, and the mounts with links to the volume's own browser.
        var root = WebUtility.HtmlDecode(await _browser.GetStringAsync(url, ct));
        Assert.Contains($"href=\"{url}\"", root);
        Assert.Contains(">etc/<", root);
        Assert.Contains(">data/<", root);
        Assert.Contains("Volume</span>", root);
        Assert.Contains($"/endpoints/1/volumes/{_name}/files", root);
        Assert.Contains("In the container's own filesystem", root);

        // A file in the container's own layer opens in the editor and saves.
        var fileUrl = $"{url}?path=/etc/app/app.yml";
        var opened = WebUtility.HtmlDecode(await _browser.GetStringAsync(fileUrl, ct));
        Assert.Contains("port: 1\n</textarea>", opened);
        Assert.Contains("writable layer", opened);
        var version = VersionField().Match(opened).Groups[1].Value;
        var invalid = WebUtility.HtmlDecode(await (await PostAsync(fileUrl, $"{url}?handler=Save",
            new() { ["path"] = "/etc/app/app.yml", ["content"] = "a: 1\na: 2\n", ["version"] = version })).Content.ReadAsStringAsync(ct));
        Assert.Contains("It isn't valid YAML, so it wasn't saved.", invalid);
        var saved = await PostAsync(fileUrl, $"{url}?handler=Save", new() { ["path"] = "/etc/app/app.yml", ["content"] = "port: 2\r\n", ["version"] = version });
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.Contains("Saved /etc/app/app.yml.", await _browser.GetStringAsync(saved.Headers.Location!.OriginalString, ct));
        Assert.Equal("port: 2\n", await (await _browser.GetAsync($"{url}?handler=Download&path=/etc/app/app.yml", ct)).Content.ReadAsStringAsync(ct));

        // The stale version is refused, with the draft kept.
        var stale = WebUtility.HtmlDecode(await (await PostAsync(fileUrl, $"{url}?handler=Save",
            new() { ["path"] = "/etc/app/app.yml", ["content"] = "mine", ["version"] = version })).Content.ReadAsStringAsync(ct));
        Assert.Contains("changed after you opened it", stale);
        Assert.Contains("mine</textarea>", stale);

        // A read-only mount is shown, not editable, and a save is refused before the engine sees it.
        var readOnly = WebUtility.HtmlDecode(await _browser.GetStringAsync($"{url}?path=/ro/hello.txt", ct));
        Assert.Contains("read-only mount (/ro)", readOnly);
        Assert.DoesNotContain(">Save hello.txt<", Regex.Replace(readOnly, "\\s+", " ").Replace("> ", ">").Replace(" <", "<"));
        var refused = WebUtility.HtmlDecode(await (await PostAsync($"{url}?path=/ro/hello.txt", $"{url}?handler=Save",
            new() { ["path"] = "/ro/hello.txt", ["content"] = "x" })).Content.ReadAsStringAsync(ct));
        Assert.Contains("/ro/hello.txt is in a read-only mount", refused);

        // Through the volume mount, the volume changes.
        var data = WebUtility.HtmlDecode(await _browser.GetStringAsync($"{url}?path=/data/hello.txt", ct));
        Assert.Contains($"In the volume", data);
        var dataVersion = VersionField().Match(data).Groups[1].Value;
        Assert.Equal(HttpStatusCode.Redirect, (await PostAsync($"{url}?path=/data/hello.txt", $"{url}?handler=Save",
            new() { ["path"] = "/data/hello.txt", ["content"] = "edited\n", ["version"] = dataVersion })).StatusCode);
        Assert.Equal("edited\n", await (await _browser.GetAsync($"{url}?handler=Download&path=/ro/hello.txt", ct)).Content.ReadAsStringAsync(ct));

        // Uploading: offered where it can work, refused over an existing file unless asked, and audited.
        Assert.Contains("handler=Upload", await _browser.GetStringAsync($"{url}?path=/data", ct));
        Assert.DoesNotContain("name=\"uploads\"", await _browser.GetStringAsync($"{url}?path=/ro", ct));
        async Task<string> UploadAsync(string folder, bool overwrite, params byte[] content)
        {
            var csrf = await PortFactory.GetAntiforgeryTokenAsync(_browser, url);
            var post = await _browser.PostAsync($"{url}?handler=Upload", PortFactory.UploadForm(csrf, folder, overwrite, ("cert.pfx", content)), ct);
            return WebUtility.HtmlDecode(await _browser.GetStringAsync(post.Headers.Location!.OriginalString, ct));
        }
        Assert.Contains("Uploaded cert.pfx to /data.", await UploadAsync("/data", false, 0, 1));
        Assert.Contains("cert.pfx already exists in /data", await UploadAsync("/data", false, 2));
        Assert.Contains("Uploaded cert.pfx to /data.", await UploadAsync("/data", true, 0, 255, 3));
        Assert.Equal([0, 255, 3], await _browser.GetByteArrayAsync($"{url}?handler=Download&path=/data/cert.pfx", ct));
        Assert.Contains("/ro is in a read-only mount", await UploadAsync("/ro", false, 1));
        Assert.Contains($"Delete /data/cert.pfx from {_name}?", WebUtility.HtmlDecode(await _browser.GetStringAsync($"{url}?path=/data", ct)));
        var deleted = await PostAsync(url, $"{url}?handler=Delete", new() { ["path"] = "/data/cert.pfx" });
        var after = WebUtility.HtmlDecode(await _browser.GetStringAsync(deleted.Headers.Location!.OriginalString, ct));
        Assert.Contains("Deleted /data/cert.pfx.", after);
        Assert.DoesNotContain(">cert.pfx<", after);

        // Any path as a tar, and the audit names the file.
        var archive = await _browser.GetAsync($"{url}?handler=Archive&path=/etc/app", ct);
        Assert.Equal("application/x-tar", archive.Content.Headers.ContentType!.MediaType);
        Assert.Equal("app.tar", archive.Content.Headers.ContentDisposition!.FileNameStar);
        var missing = await _browser.GetAsync($"{url}?handler=Archive&path=/nope", ct);
        Assert.Equal(HttpStatusCode.Redirect, missing.StatusCode);
        Assert.Contains("/nope doesn't exist in the container.", WebUtility.HtmlDecode(await _browser.GetStringAsync(missing.Headers.Location!.OriginalString, ct)));
        var audit = WebUtility.HtmlDecode(await _browser.GetStringAsync("/audit", ct));
        Assert.Contains("Containers: save file", audit);
        Assert.Contains($"{_name}:/etc/app/app.yml", audit);
        Assert.Contains("Containers: upload files, replacing", audit);
        Assert.Contains("Containers: delete file", audit);
        Assert.Contains($"{_name}:/data/cert.pfx", audit);

        // Stopped: no listing, but downloads still work.
        await Client.StopContainerAsync(_container, 1, ct);
        Assert.Contains("The container isn't running", await _browser.GetStringAsync(url, ct));
        Assert.Equal("port: 2\n", await (await _browser.GetAsync($"{url}?handler=Download&path=/etc/app/app.yml", ct)).Content.ReadAsStringAsync(ct));
    }
}
