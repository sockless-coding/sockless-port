using Sockless.Port.Docker.Models;
using Sockless.Port.Nexus;
using Sockless.Port.Stacks;
using YamlDotNet.RepresentationModel;

namespace Sockless.Port.Core.Tests;

public sealed class NexusSetupTests
{
    private static readonly IReadOnlyList<NetworkSummary> Networks = [Net("gate_edge"), Net("bridge"), Net("ext_net", "macvlan")];

    private static NetworkSummary Net(string name, string driver = "bridge") => new() { Id = name, Name = name, Driver = driver };

    private static YamlNode Parse(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        return stream.Documents[0].RootNode;
    }

    private static YamlNode At(YamlNode node, params string[] path) => path.Aggregate(node, (n, key) => n[key]);

    private static string[] Keys(YamlNode node) => [.. ((YamlMappingNode)node).Children.Keys.Select(k => k.ToString())];

    [Fact]
    public void Without_choices_it_is_only_open_on_the_host()
    {
        NexusOptions options = new();
        Assert.Empty(NexusSetup.Problems(options, networks: null));
        Assert.Equal("http://localhost:8090", NexusSetup.PageUrl(options));
        Assert.Null(NexusSetup.BackendUrl(options, "nexus"));

        var files = NexusSetup.Files(options, NexusKeys.Generate());
        var yaml = Parse(files.Compose);
        Assert.Equal(["nexus", "db"], Keys(yaml["services"]));
        Assert.Equal(["lan", "data"], Keys(yaml["networks"]));
        Assert.Equal(["keys", "db"], Keys(yaml["volumes"]));
        Assert.Equal("${NEXUS_ADDRESS:-127.0.0.1}:${NEXUS_PORT:-8090}:8080", At(yaml, "services", "nexus", "ports")[0].ToString());
        Assert.Equal("${NEXUS_HOSTNAME:-localhost};localhost", At(yaml, "services", "nexus", "environment", "AllowedHosts").ToString());
        Assert.Equal("true", At(yaml, "networks", "data", "internal").ToString());
        var env = StackEnv.Parse(files.Env);
        Assert.Equal("127.0.0.1", env["NEXUS_ADDRESS"]);
        Assert.Equal("latest", env["NEXUS_VERSION"]);
        Assert.Equal("", env["NEXUS_HOSTNAME"]);
    }

    [Fact]
    public void It_joins_the_proxys_network_instead_of_publishing_a_port()
    {
        NexusOptions options = new() { Hostname = " Nexus.example.com ", ProxyNetwork = "gate_edge", Port = "", Version = "2026.12.8" };
        Assert.Empty(NexusSetup.Problems(options, Networks));
        Assert.Equal("https://nexus.example.com", NexusSetup.PageUrl(options));
        Assert.Equal("http://inventory-nexus-1:8080", NexusSetup.BackendUrl(options, "inventory"));

        var files = NexusSetup.Files(options, NexusKeys.Generate(), new Version(1, 51));
        var yaml = Parse(files.Compose);
        var nexus = At(yaml, "services", "nexus");
        Assert.DoesNotContain("ports", Keys(nexus));
        Assert.Equal(["lan", "data", "proxy"], Keys(nexus["networks"]));
        Assert.Equal("100", At(nexus, "networks", "lan", "gw_priority").ToString());
        Assert.Equal("gate_edge", At(yaml, "networks", "proxy", "name").ToString());
        Assert.Equal("true", At(yaml, "networks", "proxy", "external").ToString());
        // The database stays off it.
        Assert.Equal("data", Assert.Single((YamlSequenceNode)At(yaml, "services", "db", "networks")).ToString());
        var env = StackEnv.Parse(files.Env);
        Assert.Equal("nexus.example.com", env["NEXUS_HOSTNAME"]);
        Assert.Equal("2026.12.8", env["NEXUS_VERSION"]);
        Assert.False(env.ContainsKey("NEXUS_PORT"));

        var older = NexusSetup.Files(options, NexusKeys.Generate(), new Version(1, 47)).Compose;
        Assert.DoesNotContain("gw_priority", older, StringComparison.Ordinal);
        Assert.Equal(["lan", "data", "proxy"], Keys(At(Parse(older), "services", "nexus", "networks")));
    }

    [Fact]
    public void The_password_and_setup_code_are_new_and_only_in_the_env_file()
    {
        var files = NexusSetup.Files(new(), NexusKeys.Generate());
        var env = StackEnv.Parse(files.Env);
        Assert.NotEqual(env["DB_PASSWORD"], env["NEXUS_SETUP_CODE"]);
        Assert.All(["DB_PASSWORD", "NEXUS_SETUP_CODE"], (string n) =>
        {
            Assert.Matches("^[0-9a-f]{64}$", env[n]);
            Assert.DoesNotContain(env[n], files.Compose, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData("Hostname", "nexus")]
    [InlineData("Hostname", "nexus.example.com;*")]
    [InlineData("Version", "1 2")]
    [InlineData("ProxyNetwork", "gone")]
    [InlineData("ProxyNetwork", "bridge")]
    [InlineData("ProxyNetwork", "ext_net")]
    [InlineData("Address", "")]
    [InlineData("Address", "0.0.0.0")]
    [InlineData("Address", "fd00::1")]
    [InlineData("Port", "")]
    [InlineData("Port", "70000")]
    public void Wrong_values_are_refused(string field, string value)
    {
        NexusOptions options = new() { Hostname = "nexus.example.com" };
        typeof(NexusOptions).GetProperty(field)!.SetValue(options, value);
        Assert.Equal(field, Assert.Single(NexusSetup.Problems(options, Networks)).Field);
    }

    [Fact]
    public void Other_machines_need_a_name_and_networks_need_the_engine()
    {
        Assert.Equal("Hostname", Assert.Single(NexusSetup.Problems(new() { Address = "192.0.2.10" }, Networks)).Field);
        Assert.Equal("Hostname", Assert.Single(NexusSetup.Problems(new() { ProxyNetwork = "gate_edge" }, Networks)).Field);
        Assert.Equal("ProxyNetwork", Assert.Single(NexusSetup.Problems(new() { Hostname = "nexus.example.com", ProxyNetwork = "gate_edge" }, networks: null)).Field);
    }
}
