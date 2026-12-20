using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Sockless.Port.Docker;
using Sockless.Port.Docker.Engine;
using Sockless.Port.Engines;
using Sockless.Port.Networks;
using Sockless.Port.Stacks;
using static Sockless.Port.Core.Tests.ResourceMonitorTests;

namespace Sockless.Port.Core.Tests;

/// <summary>Editing a network against an engine kept in memory: the order of things, and what happens when the engine refuses.</summary>
public sealed class NetworkEditTests : IAsyncLifetime
{
    private const string Compose = "services:\n  web:\n    image: nginx:1.27\n";

    private readonly List<string> _calls = [];
    private readonly List<JsonObject> _created = [];
    private string _labels = "{}";
    private string _address = "null";
    private Func<string, bool> _refuse = _ => false;
    private StackHarness _harness = null!;
    private DockerClient _client = null!;
    private EngineConnection _connection = null!;
    private NetworkEdits _edits = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Network => $$$"""
        {"Id":"n1","Name":"backend","Driver":"bridge","Scope":"local","Internal":false,"Attachable":true,"EnableIPv4":true,"EnableIPv6":false,
         "IPAM":{"Driver":"default","Options":null,"Config":[{"Subnet":"172.18.0.0/16","Gateway":"172.18.0.1","AuxiliaryAddresses":{"nas":"172.18.0.9"}}]},
         "Options":{"com.docker.network.driver.mtu":"1400"},"Labels":{{{_labels}}}}
        """;

    public async ValueTask InitializeAsync()
    {
        _harness = await StackHarness.CreateAsync();
        var handler = new FakeEngine(request =>
        {
            var path = request.RequestUri!.AbsolutePath.Replace("/v1.51", "", StringComparison.Ordinal);
            if (path == "/version")
                return Json("""{"ApiVersion":"1.51"}""");
            if (request.Method == HttpMethod.Get)
            {
                return path switch
                {
                    "/networks" => Json($$$"""[{{{Network}}},{"Id":"n2","Name":"other","Driver":"bridge","IPAM":{"Config":[{"Subnet":"10.200.0.0/24"}]}}]"""),
                    "/networks/n1" => Json(Network),
                    "/containers/json" => Json("""
                        [{"Id":"c1","Names":["/web"],"State":"running","NetworkSettings":{"Networks":{"backend":{}}}},
                         {"Id":"c2","Names":["/db"],"State":"exited","NetworkSettings":{"Networks":{"backend":{}}}},
                         {"Id":"c3","Names":["/else"],"State":"running","NetworkSettings":{"Networks":{"other":{}}}}]
                        """),
                    "/containers/c1/json" => Json("""{"Id":"c1","Name":"/web","NetworkSettings":{"Networks":{"backend":{"Aliases":["web","www"],"IPAMConfig":null,"IPAddress":"172.18.0.2","GwPriority":5}}}}"""),
                    "/containers/c2/json" => Json("""{"Id":"c2","Name":"/db","NetworkSettings":{"Networks":{"backend":{"Aliases":["db"],"IPAMConfig":ADDRESS}}}}""".Replace("ADDRESS", _address, StringComparison.Ordinal)),
                    _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"message":"no such thing"}""") },
                };
            }
            var body = "";
            if (request.Content is not null)
            {
                using var reader = new StreamReader(request.Content.ReadAsStream(Ct));
                body = reader.ReadToEnd();
            }
            var call = $"{request.Method} {path}{(path.EndsWith("connect", StringComparison.Ordinal) ? $" {JsonNode.Parse(body)!["Container"]}" : "")}";
            _calls.Add(call);
            if (path == "/networks/create")
                _created.Add(JsonNode.Parse(body)!.AsObject());
            if (_refuse(call + body))
                return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"message":"refused"}""") };
            return path == "/networks/create" ? Json($$"""{"Id":"new{{_created.Count}}"}""") : new HttpResponseMessage(HttpStatusCode.OK);
        });
        var address = new UnixSocketAddress("/fake.sock");
        _client = await DockerClient.ConnectAsync(handler, new Uri("http://docker/"), address, null, Ct);
        _connection = new EngineConnection(1, "local", address, EndpointKind.Local);
        _connection.SetOnline(_client, new EngineDescriptor(EngineKind.Docker, "29.0.0", new Version(1, 51), "linux", "amd64", EngineCapabilities.None), DateTimeOffset.UtcNow);
        _edits = new NetworkEdits(new StackNetworks(_harness.Store, _harness.Jobs, _harness.Validator), _harness.Jobs, _harness.Subnets, NullLogger<NetworkEdits>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _harness.DisposeAsync();
    }

    private async Task<NetworkEditOutcome> EditAsync(Action<NetworkCreateSpec> change, bool updateStack = false)
    {
        var spec = NetworkEdits.SpecOf((await _client.InspectNetworkAsync("n1", Ct)).Network);
        change(spec);
        var (request, errors) = NetworkCreateSpecBuilder.Build(spec, ["bridge"]);
        Assert.Empty(errors);
        return await _edits.ApplyAsync(_connection, _client, "n1", request!, updateStack, cancellationToken: Ct);
    }

    [Fact]
    public async Task The_network_is_made_again_and_its_containers_come_back()
    {
        var outcome = await EditAsync(s => s.Subnet = "10.200.1.0/24");

        Assert.Equal(new NetworkEditOutcome("new1", "Changed the network backend. Its subnet is 10.200.1.0/24.", null), outcome);
        Assert.Equal(
        [
            "POST /networks/n1/disconnect c2", "POST /networks/n1/disconnect c1", "DELETE /networks/n1", "POST /networks/create",
            "POST /networks/new1/connect c2", "POST /networks/new1/connect c1",
        ], _calls);
        var body = Assert.Single(_created);
        Assert.Equal("""[{"Subnet":"10.200.1.0/24"}]""", body["IPAM"]!["Config"]!.ToJsonString());
        // What the form doesn't have, or wasn't changed, stays.
        Assert.True(body["Attachable"]!.GetValue<bool>());
        Assert.Equal("1400", body["Options"]!["com.docker.network.driver.mtu"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_refusal_puts_the_network_back()
    {
        _refuse = call => call.Contains("10.200.1.0/24", StringComparison.Ordinal);

        var outcome = await EditAsync(s => s.Subnet = "10.200.1.0/24");

        Assert.Equal("new2", outcome.NetworkId);
        Assert.Null(outcome.Message);
        Assert.Contains("It's back as it was.", outcome.Error, StringComparison.Ordinal);
        Assert.Equal("""[{"Subnet":"172.18.0.0/16","Gateway":"172.18.0.1","AuxiliaryAddresses":{"nas":"172.18.0.9"}}]""", _created[1]["IPAM"]!["Config"]!.ToJsonString());
        Assert.Equal(["POST /networks/new2/connect c2", "POST /networks/new2/connect c1"], _calls[^2..]);
    }

    [Fact]
    public async Task A_container_that_cant_leave_stops_the_edit()
    {
        _refuse = call => call.Contains("disconnect c1", StringComparison.Ordinal);

        var outcome = await EditAsync(s => s.Subnet = "10.200.1.0/24");

        Assert.Equal("n1", outcome.NetworkId);
        Assert.NotNull(outcome.Error);
        Assert.Empty(_created);
        Assert.Equal("POST /networks/n1/connect c2", _calls[^1]);
    }

    [Fact]
    public async Task Containers_that_dont_come_back_are_named()
    {
        _refuse = call => call.StartsWith("POST /networks/new1/connect c1", StringComparison.Ordinal);

        var outcome = await EditAsync(s => s.Subnet = "10.200.1.0/24");

        Assert.NotNull(outcome.Message);
        Assert.EndsWith("These containers couldn't be connected to it again: web.", outcome.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task What_the_engine_would_refuse_is_refused_before_anything_changes()
    {
        Assert.Contains("already", (await Assert.ThrowsAsync<NetworkEditException>(() => EditAsync(_ => { }))).Message, StringComparison.Ordinal);
        Assert.Contains("overlaps 10.200.0.0/24 of the network other",
            (await Assert.ThrowsAsync<NetworkEditException>(() => EditAsync(s => s.Subnet = "10.200.0.0/16"))).Message, StringComparison.Ordinal);
        var empty = await Assert.ThrowsAsync<NetworkEditException>(() => EditAsync(s => s.Subnet = ""));
        Assert.Equal("Subnet", empty.Field);

        _address = """{"IPv4Address":"172.18.0.50"}""";
        Assert.Contains("db has the fixed address 172.18.0.50", (await Assert.ThrowsAsync<NetworkEditException>(() => EditAsync(s => s.Subnet = "10.200.1.0/24"))).Message,
            StringComparison.Ordinal);
        Assert.Empty(_calls);

        // Inside the new subnet it comes along.
        Assert.Null((await EditAsync(s => s.Subnet = "172.18.0.0/24")).Error);
    }

    [Fact]
    public async Task An_empty_subnet_is_taken_from_the_endpoints_ranges()
    {
        _connection.SetNetworkPool(NetworkPool.Parse("10.200.0.0/16", 24).Pool);

        Assert.Equal("Changed the network backend. Its subnet is 10.200.1.0/24.", (await EditAsync(s => s.Subnet = "")).Message);
    }

    [Fact]
    public async Task A_stacks_file_follows()
    {
        _labels = """{"com.docker.compose.project":"shop","com.docker.compose.network":"default"}""";
        await _harness.Store.CreateAsync(1, "shop", new StackContent(Compose, ""), adopted: false, StackKind.Compose, Ct);
        async Task<string> FileAsync() => (await _harness.Store.Files.ReadAsync(1, "shop", Ct))!.Compose;

        _refuse = call => call.Contains("10.200.1.0/24", StringComparison.Ordinal);
        Assert.NotNull((await EditAsync(s => s.Subnet = "10.200.1.0/24", updateStack: true)).Error);
        Assert.Equal(Compose, await FileAsync());

        _refuse = _ => false;
        var outcome = await EditAsync(s => (s.Subnet, s.Internal, s.Labels) = ("10.200.1.0/24", true, ""), updateStack: true);
        Assert.Null(outcome.Error);
        Assert.Contains("compose file of shop", outcome.Message, StringComparison.Ordinal);
        Assert.Contains("- subnet: 10.200.1.0/24\n", await FileAsync(), StringComparison.Ordinal);
        // Its other settings are the file's: Compose's labels above all.
        Assert.False(_created[^1]["Internal"]!.GetValue<bool>());
        Assert.Equal("shop", _created[^1]["Labels"]!["com.docker.compose.project"]!.GetValue<string>());
    }
}
