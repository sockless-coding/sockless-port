using System.Formats.Tar;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Sockless.Port.Containers;
using Sockless.Port.Docker;
using Sockless.Port.Docker.Engine;
using Sockless.Port.Engines;
using Sockless.Port.Volumes;

namespace Sockless.Port.Core.Tests;

/// <summary>A container's own files against a real engine. Skipped unless <c>SOCKLESS_PORT_TEST_ENGINE</c> is set.</summary>
[Trait("Category", "Integration")]
public sealed class ContainerFilesIntegrationTests : IAsyncLifetime
{
    private const string Image = "busybox:1.37";
    private static readonly string? Address = Environment.GetEnvironmentVariable("SOCKLESS_PORT_TEST_ENGINE");
    private readonly string _name = $"sp-test-cfiles-{Guid.NewGuid():n}"[..28];
    private DockerClient _client = null!;
    private EngineConnection _connection = null!;
    private readonly ContainerFiles _files = new(TimeProvider.System, NullLogger<ContainerFiles>.Instance);
    private string _container = "";

    public async ValueTask InitializeAsync()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Address), "Set SOCKLESS_PORT_TEST_ENGINE to run engine integration tests.");
        var ct = TestContext.Current.CancellationToken;
        var address = DockerAddress.Parse(Address!);
        _client = await DockerClient.ConnectAsync(address, cancellationToken: ct);
        _connection = new EngineConnection(1, "test", address, EndpointKind.Local);
        _connection.SetOnline(_client, EngineDescriptor.Detect(_client.ServerVersion, await _client.GetInfoAsync(ct), _client.ApiVersion), DateTimeOffset.UtcNow);
        if (!await _client.ImageExistsAsync(Image, ct))
        {
            await foreach (var _ in _client.PullImageAsync(Image, cancellationToken: ct)) { }
        }

        // Runs as nobody, so listing as root is what lets it read /root.
        var created = await _client.CreateContainerAsync(_name, new JsonObject
        {
            ["Image"] = Image,
            ["User"] = "65534",
            ["Cmd"] = new JsonArray("sh", "-c", "sleep 300"),
            ["HostConfig"] = new JsonObject
            {
                ["Mounts"] = new JsonArray(new JsonObject { ["Type"] = "volume", ["Source"] = _name, ["Target"] = "/data" }),
            },
        }, ct);
        _container = created.Id;
        await _client.StartContainerAsync(_container, ct);
        var setup = await _client.RunExecAsync(_container, ["sh", "-c",
            "mkdir -p /etc/app && printf 'a: 1\\r\\nb: 2\\r\\n' > /etc/app/app.yml && chown 65534:65534 /etc/app/app.yml && chmod 640 /etc/app/app.yml" +
            " && ln -s /etc/app /applink && echo hello > /data/hello.txt && printf 'a\\0b' > /blob.bin && echo secret > /root/only-root && chmod 600 /root/only-root"],
            cancellationToken: ct, user: "0");
        Assert.True(setup.ExitCode is 0, setup.Stderr);
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is null)
            return;
        try { await _client.RemoveContainerAsync(_container, force: true); } catch (DockerApiException) { }
        try { await _client.RemoveVolumeAsync(_name, force: true); } catch (DockerApiException) { }
        _client.Dispose();
    }

    [Fact]
    public async Task Lists_the_container_as_it_sees_itself()
    {
        var ct = TestContext.Current.CancellationToken;

        var root = await _files.ListAsync(_client, _container, "/", ct);
        Assert.Equal(VolumeEntryKind.Directory, root.Self.Kind);
        Assert.Contains(root.Entries, e => e is { Name: "etc", Kind: VolumeEntryKind.Directory });
        Assert.Contains(root.Entries, e => e is { Name: "data", Kind: VolumeEntryKind.Directory });
        Assert.Contains(root.Entries, e => e is { Name: "applink", Kind: VolumeEntryKind.Link });

        var app = await _files.ListAsync(_client, _container, "/etc/app", ct);
        Assert.Equal(["app.yml"], app.Entries.Select(e => e.Name));
        Assert.Equal(("640", "nobody"), (app.Entries[0].Mode, app.Entries[0].Owner));

        // Listed as root: what only root may read is there too.
        Assert.Contains((await _files.ListAsync(_client, _container, "/root", ct)).Entries, e => e.Name == "only-root");

        // The volume's files, as the container sees them.
        Assert.Contains((await _files.ListAsync(_client, _container, "/data", ct)).Entries, e => e.Name == "hello.txt");

        // A link is described, and where it leads is resolved for the page to open.
        var link = await _files.ListAsync(_client, _container, "/applink", ct);
        Assert.Equal(VolumeEntryKind.Link, link.Self.Kind);
        Assert.Equal("/etc/app", await _files.ResolveLinkAsync(_client, _container, "/applink", ct));
        Assert.Null(await _files.ResolveLinkAsync(_client, _container, "/etc", ct));

        var missing = await Assert.ThrowsAsync<VolumeBrowseException>(() => _files.ListAsync(_client, _container, "/nope", ct));
        Assert.Contains("doesn't exist", missing.Message);

        string? downloaded = null;
        await _files.DownloadFileAsync(_client, _container, "/data/hello.txt", async (size, data) =>
        {
            Assert.Equal(6, size);
            downloaded = await new StreamReader(data).ReadToEndAsync(ct);
        }, ct);
        Assert.Equal("hello\n", downloaded);
        await Assert.ThrowsAsync<VolumeBrowseException>(() => _files.DownloadFileAsync(_client, _container, "/etc", (_, _) => Task.CompletedTask, ct));

        var names = new List<string>();
        await _files.DownloadArchiveAsync(_client, _container, "/etc/app", async archive =>
        {
            var tar = new TarReader(archive);
            while (await tar.GetNextEntryAsync(cancellationToken: ct) is { } entry)
                names.Add(entry.Name.TrimEnd('/'));
        }, ct);
        Assert.Contains("app/app.yml", names);
    }

    [Fact]
    public async Task Saves_text_files_keeping_owner_mode_and_line_endings()
    {
        var ct = TestContext.Current.CancellationToken;
        var file = (await _files.ListAsync(_client, _container, "/etc/app/app.yml", ct)).Self;
        var opened = await _files.ReadTextAsync(_client, _container, file, ct);
        Assert.Equal("a: 1\r\nb: 2\r\n", opened.Text);
        Assert.Contains("binary", (await _files.ReadTextAsync(_client, _container,
            (await _files.ListAsync(_client, _container, "/blob.bin", ct)).Self, ct)).NotEditable);

        // In the container's own filesystem: the browser sends CRLF, the file keeps its CRLF, owner and mode.
        await _files.SaveTextAsync(_connection, _client, _container, "/etc/app/app.yml", "a: 1\r\nb: 3", opened.Version, ct);
        var saved = (await _files.ListAsync(_client, _container, "/etc/app/app.yml", ct)).Self;
        Assert.Equal(("640", "nobody"), (saved.Mode, saved.Owner));
        var cat = await _client.RunExecAsync(_container, ["cat", "/etc/app/app.yml"], cancellationToken: ct, user: "0");
        Assert.Equal("a: 1\r\nb: 3", cat.Stdout);

        // A stale edit is refused unless overwriting.
        await Assert.ThrowsAsync<VolumeFileChangedException>(() =>
            _files.SaveTextAsync(_connection, _client, _container, "/etc/app/app.yml", "stale", opened.Version, ct));

        // In the volume, through the container.
        var hello = await _files.ReadTextAsync(_client, _container, (await _files.ListAsync(_client, _container, "/data/hello.txt", ct)).Self, ct);
        await _files.SaveTextAsync(_connection, _client, _container, "/data/hello.txt", "edited\r\n", hello.Version, ct);
        Assert.Equal("edited\n", (await _client.RunExecAsync(_container, ["cat", "/data/hello.txt"], cancellationToken: ct)).Stdout);

        // Links and folders aren't files; the link's target is untouched.
        await Assert.ThrowsAsync<VolumeBrowseException>(() => _files.SaveTextAsync(_connection, _client, _container, "/applink", "x", null, ct));
        await Assert.ThrowsAsync<VolumeBrowseException>(() => _files.SaveTextAsync(_connection, _client, _container, "/etc", "x", null, ct));
        Assert.Equal(VolumeEntryKind.Directory, (await _files.ListAsync(_client, _container, "/etc/app", ct)).Self.Kind);
    }

    private static FileUpload File(string name, byte[] content) => new(name, () => new MemoryStream(content));

    [Fact]
    public async Task Uploads_and_deletes_files()
    {
        var ct = TestContext.Current.CancellationToken;
        Task Upload(string folder, bool overwrite, params FileUpload[] files) =>
            _files.UploadAsync(_connection, _client, _container, folder, files, overwrite, ct);
        Task Delete(string path) => _files.DeleteAsync(_connection, _client, _container, path, ct);
        async Task<string> Sh(string command) => (await _client.RunExecAsync(_container, ["sh", "-c", command], cancellationToken: ct, user: "0")).Stdout;

        // A new file gets the folder's owner, in the container's own filesystem and in a volume.
        await Sh("chown 65534:65534 /etc/app /data");
        await Upload("/etc/app", false, File("cert.pfx", [0, 1, 2, 255]));
        await Upload("/data", false, File("cert.pfx", [3]));
        Assert.Equal("65534 65534 644 4\n65534 65534 644 1\n", await Sh("stat -c '%u %g %a %s' /etc/app/cert.pfx /data/cert.pfx"));

        // A replaced one keeps its owner and mode.
        await Assert.ThrowsAsync<VolumeBrowseException>(() => Upload("/etc/app", false, File("app.yml", [65])));
        await Upload("/etc/app", true, File("app.yml", [65]));
        Assert.Equal("65534 640 1\nA", await Sh("stat -c '%u %a %s' /etc/app/app.yml; cat /etc/app/app.yml"));

        // In a container a link is followed, as the container would.
        await Upload("/applink", false, File("via-link", [66]));
        Assert.Equal("B", await Sh("cat /etc/app/via-link"));
        await Delete("/applink/via-link");
        await Delete("/applink");
        await Delete("/data/cert.pfx");
        Assert.Equal("app.yml\ncert.pfx\n", await Sh("ls /etc/app; ls /data/cert.pfx /applink 2>/dev/null"));
        await Assert.ThrowsAsync<VolumeBrowseException>(() => Delete("/etc/app"));
        // The engine mounts this one itself.
        await Assert.ThrowsAsync<VolumeBrowseException>(() => Delete("/etc/hosts"));

        await _client.StopContainerAsync(_container, 1, ct);
        Assert.Contains("isn't running", (await Assert.ThrowsAsync<VolumeBrowseException>(() => Delete("/etc/app/app.yml"))).Message);
    }

    [Fact]
    public async Task Without_find_or_stat_only_downloads_work()
    {
        var ct = TestContext.Current.CancellationToken;

        // stat missing: find runs, but can't describe anything.
        Assert.Equal(0, (await _client.RunExecAsync(_container, ["rm", "/bin/stat"], cancellationToken: ct, user: "0")).ExitCode);
        await Assert.ThrowsAsync<ContainerFilesUnavailableException>(() => _files.ListAsync(_client, _container, "/", ct));

        // find missing too.
        Assert.Equal(0, (await _client.RunExecAsync(_container, ["rm", "/bin/find"], cancellationToken: ct, user: "0")).ExitCode);
        await Assert.ThrowsAsync<ContainerFilesUnavailableException>(() => _files.ListAsync(_client, _container, "/etc", ct));

        // The archive API needs neither, and works once the container stopped.
        await _client.StopContainerAsync(_container, 1, ct);
        var stopped = await Assert.ThrowsAsync<VolumeBrowseException>(() => _files.ListAsync(_client, _container, "/", ct));
        Assert.Contains("isn't running", stopped.Message);
        string? downloaded = null;
        await _files.DownloadFileAsync(_client, _container, "/data/hello.txt", async (_, data) => downloaded = await new StreamReader(data).ReadToEndAsync(ct), ct);
        Assert.Equal("hello\n", downloaded);
    }
}
