using System.Net;
using Sockless.Port.Docker;
using Sockless.Port.Docker.Engine;
using Sockless.Port.Docker.Models;
using Sockless.Port.Engines;
using Sockless.Port.Stacks;
using static Sockless.Port.Core.Tests.ResourceMonitorTests;

namespace Sockless.Port.Core.Tests;

/// <summary>A container's network change with its stack's file, against an engine kept in memory.</summary>
public sealed class StackNetworkTests : IAsyncLifetime
{
    private const string Compose = "services:\n  web:\n    image: nginx:1.27\n";
    private static readonly NetworkSummary Proxy = new() { Id = "p1", Name = "proxy" };
    private static readonly Dictionary<string, string> Labels = new()
    {
        ["com.docker.compose.project"] = "shop",
        ["com.docker.compose.service"] = "web",
    };

    private readonly List<(string Path, string Body)> _posts = [];
    private bool _refuse;
    private StackHarness _harness = null!;
    private DockerClient _client = null!;
    private EngineConnection _connection = null!;
    private StackNetworks _networks = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _harness = await StackHarness.CreateAsync();
        var handler = new FakeEngine(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/version")
                return Json("""{"ApiVersion":"1.51"}""");
            using var reader = new StreamReader(request.Content!.ReadAsStream(Ct));
            _posts.Add((request.RequestUri.AbsolutePath, reader.ReadToEnd()));
            return _refuse
                ? new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"message":"refused"}""") }
                : new HttpResponseMessage(HttpStatusCode.OK);
        });
        var address = new UnixSocketAddress("/fake.sock");
        _client = await DockerClient.ConnectAsync(handler, new Uri("http://docker/"), address, null, Ct);
        _connection = new EngineConnection(1, "local", address, EndpointKind.Local);
        _connection.SetOnline(_client, new EngineDescriptor(EngineKind.Docker, "29.0.0", new Version(1, 51), "linux", "amd64", EngineCapabilities.None), DateTimeOffset.UtcNow);
        _networks = new StackNetworks(_harness.Store, _harness.Jobs, _harness.Validator);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _harness.DisposeAsync();
    }

    private Task CreateStackAsync(string compose = Compose) =>
        _harness.Store.CreateAsync(1, "shop", new StackContent(compose, ""), adopted: false, StackKind.Compose, Ct);

    private async Task<string> FileAsync() => (await _harness.Store.Files.ReadAsync(1, "shop", Ct))!.Compose;

    private Task<NetworkChange> ConnectAsync(bool updateStack, Dictionary<string, string>? labels = null) =>
        _networks.ConnectAsync(_connection, _client, "c1", labels ?? Labels, Proxy, new NetworkConnectOptions(), updateStack, Ct);

    [Fact]
    public async Task Connecting_changes_the_container_and_the_file()
    {
        await CreateStackAsync();

        var change = await ConnectAsync(updateStack: true);

        Assert.Null(change.FileProblem);
        Assert.Contains("compose file of shop", change.Note, StringComparison.Ordinal);
        var post = Assert.Single(_posts);
        Assert.Equal("/v1.51/networks/p1/connect", post.Path);
        Assert.Contains("\"Aliases\":[\"web\"]", post.Body, StringComparison.Ordinal);
        Assert.Contains("      - proxy\n", await FileAsync(), StringComparison.Ordinal);

        await _networks.DisconnectAsync(_connection, _client, "c1", Labels, Proxy, force: false, updateStack: true, Ct);
        Assert.DoesNotContain("- proxy", await FileAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_the_option_only_the_container_changes()
    {
        await CreateStackAsync();

        Assert.Null((await ConnectAsync(updateStack: false)).Note);

        Assert.DoesNotContain("Aliases", Assert.Single(_posts).Body, StringComparison.Ordinal);
        Assert.Equal(Compose, await FileAsync());
    }

    [Fact]
    public async Task A_file_that_cant_follow_leaves_the_container_alone()
    {
        const string host = "services:\n  web:\n    image: nginx:1.27\n    network_mode: host\n";
        await CreateStackAsync(host);

        await Assert.ThrowsAsync<ComposeEditException>(() => ConnectAsync(updateStack: true));

        Assert.Empty(_posts);
        Assert.Equal(host, await FileAsync());
    }

    [Fact]
    public async Task A_refusal_by_the_engine_leaves_the_file_alone()
    {
        await CreateStackAsync();
        _refuse = true;

        await Assert.ThrowsAnyAsync<DockerApiException>(() => ConnectAsync(updateStack: true));

        Assert.Equal(Compose, await FileAsync());
    }

    [Fact]
    public async Task A_stack_managed_elsewhere_is_named_and_a_standalone_container_isnt()
    {
        var change = await ConnectAsync(updateStack: true);
        Assert.Contains("doesn't manage the stack shop", change.Note, StringComparison.Ordinal);
        Assert.Null((await ConnectAsync(updateStack: true, [])).Note);
        Assert.Equal(2, _posts.Count);
    }
}
