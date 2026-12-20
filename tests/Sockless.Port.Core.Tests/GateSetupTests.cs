using Sockless.Port.Docker.Models;
using Sockless.Port.Gate;
using Sockless.Port.Stacks;
using YamlDotNet.RepresentationModel;

namespace Sockless.Port.Core.Tests;

public sealed class GateSetupTests
{
    private static readonly NetworkSummary Lan = new()
    {
        Id = "1", Name = "ext_net", Driver = "macvlan",
        Ipam = new() { Config = [new() { Subnet = "192.0.2.0/24", Gateway = "192.0.2.1" }] },
        Containers = new Dictionary<string, NetworkContainer> { ["c"] = new() { Name = "printer", Ipv4Address = "192.0.2.9/24" } },
    };

    private static readonly IReadOnlyList<NetworkSummary> Networks =
        [Lan, Net("external_web"), Net("shop-a_default"), Net("control"), Net("bridge"), Net("closed") with { Internal = true }];

    private static NetworkSummary Net(string name) => new() { Id = name, Name = name, Driver = "bridge" };

    private static GateOptions Options(Action<GateOptions>? change = null)
    {
        var options = new GateOptions { Hostname = "gate.example.com", GateAddress = "192.0.2.10" };
        change?.Invoke(options);
        return options;
    }

    private static YamlMappingNode Parse(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        return (YamlMappingNode)stream.Documents[0].RootNode;
    }

    private static YamlNode At(YamlNode node, params string[] path) => path.Aggregate(node, (n, key) => n[key]);

    private static string[] Keys(YamlNode node) => [.. ((YamlMappingNode)node).Children.Keys.Select(k => k.ToString())];

    [Fact]
    public void Traefik_joins_an_existing_edge_network_with_a_fixed_address_and_the_apps_networks()
    {
        var options = Options(o => { o.EdgeNetwork = "ext_net"; o.EdgeAddress = "192.0.2.26"; o.GateAddress = null; o.Networks = ["external_web", "shop-a_default", "control", "ext_net"]; });
        Assert.Empty(GateSetup.Problems(options, Networks, Lan));

        var files = GateSetup.Files(options, GateKeys.Generate(), Lan, new Version(1, 51));
        var yaml = Parse(files.Compose);
        var traefik = At(yaml, "services", "traefik");
        // A network of the user's that's called like one of ours gets another key, and the edge network isn't joined twice.
        Assert.Equal(["edge", "control", "external_web", "shop-a_default", "control-external"], Keys(traefik["networks"]));
        Assert.Equal("192.0.2.26", At(traefik, "networks", "edge", "ipv4_address").ToString());
        Assert.Equal("100", At(traefik, "networks", "edge", "gw_priority").ToString());
        Assert.Equal("ext_net", At(yaml, "networks", "edge", "name").ToString());
        Assert.Equal("true", At(yaml, "networks", "edge", "external").ToString());
        Assert.Equal("true", At(yaml, "networks", "external_web", "external").ToString());
        Assert.Equal("control", At(yaml, "networks", "control-external", "name").ToString());
        Assert.Equal("true", At(yaml, "networks", "control", "internal").ToString());

        // Its own address on the LAN needs no ports of the host, and CrowdSec mustn't take another one.
        Assert.DoesNotContain("ports", Keys(traefik));
        Assert.Equal(["outbound", "control"], ((YamlSequenceNode)At(yaml, "services", "crowdsec", "networks")).Select(n => n.ToString()));
        Assert.DoesNotContain("HTTP_PORT", files.Env, StringComparison.Ordinal);
        Assert.DoesNotContain("GATE_ADDRESS", files.Env, StringComparison.Ordinal);
        Assert.Equal("https://gate.example.com:8444", GateSetup.PageUrl(options, Lan));

        Assert.DoesNotContain("gw_priority", GateSetup.Files(options, GateKeys.Generate(), Lan, new Version(1, 47)).Compose, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_choices_the_stack_has_its_own_edge_network_and_publishes_ports()
    {
        var files = GateSetup.Files(Options(o => o.HttpsPort = "8443"), GateKeys.Generate());
        var yaml = Parse(files.Compose);
        Assert.Equal(["edge", "control", "data"], Keys(yaml["networks"]));
        Assert.Equal(["edge", "control"], Keys(At(yaml, "services", "traefik", "networks")));
        Assert.Equal(["${HTTP_PORT:-80}:80", "${HTTPS_PORT:-443}:443", "${GATE_ADDRESS:?}:${GATE_PORT:-8444}:8444"],
            ((YamlSequenceNode)At(yaml, "services", "traefik", "ports")).Select(p => p.ToString()));
        Assert.Equal("192.0.2.10", StackEnv.Parse(files.Env)["GATE_ADDRESS"]);
        Assert.Equal("8443", StackEnv.Parse(files.Env)["HTTPS_PORT"]);
        Assert.DoesNotContain("#{", files.Compose, StringComparison.Ordinal);
        // The same image isn't pulled twice at once, which can fail.
        Assert.Equal(At(yaml, "services", "traefik", "image"), At(yaml, "services", "prepare", "image"));
        Assert.Equal("never", At(yaml, "services", "prepare", "pull_policy").ToString());
    }

    [Fact]
    public void Gates_page_has_a_port_of_its_own()
    {
        var options = Options(o => o.GatePort = "9444");
        var files = GateSetup.Files(options, GateKeys.Generate());
        var yaml = Parse(files.Compose);
        var routers = At(Parse(At(yaml, "configs", "traefik-gate.yml", "content").ToString().Replace("{{ env \"GATE_HOSTNAME\" }}", "x", StringComparison.Ordinal)), "http", "routers");
        Assert.Equal(["admin"], ((YamlSequenceNode)At(routers, "gate", "entryPoints")).Select(n => n.ToString()));
        Assert.Equal(":8444", At(Parse(At(yaml, "configs", "traefik.yml", "content").ToString()), "entryPoints", "admin", "address").ToString());
        Assert.Equal("9444", StackEnv.Parse(files.Env)["GATE_PORT"]);
        Assert.Equal("https://gate.example.com:9444", GateSetup.PageUrl(options));
    }

    [Fact]
    public void Every_key_is_new_and_only_in_the_env_file()
    {
        var files = GateSetup.Files(Options(o => o.EnrollKey = " abcdefgh12345678 "), GateKeys.Generate());
        var env = StackEnv.Parse(files.Env);
        string[] names = ["DB_PASSWORD", "TRAEFIK_CONFIG_KEY", "CROWDSEC_BOUNCER_KEY", "CROWDSEC_PASSWORD", "GATE_SETUP_CODE"];
        Assert.Equal(names.Length, names.Select(n => env[n]).Distinct().Count());
        Assert.All(names, n => Assert.Matches("^[0-9a-f]{64}$", env[n]));
        Assert.All(names, n => Assert.DoesNotContain(env[n], files.Compose, StringComparison.Ordinal));
        Assert.Equal("abcdefgh12345678", env["CROWDSEC_ENROLL_KEY"]);
    }

    [Fact]
    public void Every_config_is_declared_and_used_and_keeps_its_content()
    {
        var files = GateSetup.Files(Options(o => o.LanRanges = "192.0.2.0/24 fd00::/8"), GateKeys.Generate());
        var yaml = Parse(files.Compose);
        var declared = Keys(yaml["configs"]);
        var used = new[] { "traefik", "crowdsec" }.SelectMany(s => (YamlSequenceNode)At(yaml, "services", s, "configs")).ToList();
        Assert.Equal(declared.Order(StringComparer.Ordinal), used.Select(c => c["source"].ToString()).Order(StringComparer.Ordinal));
        Assert.Contains(used, c => c["target"].ToString() == "/gate/files/parsers/s02-enrich/gate-refused.yaml");
        Assert.Contains(used, c => c["target"].ToString() == "/gate/files/appsec-rules/gate-no-exceptions.yaml");

        // A variable, since Compose replaces the container for a changed one but not for changed content.
        Assert.Equal("192.0.2.0/24, fd00::/8", StackEnv.Parse(files.Env)["LAN_RANGES"]);
        Assert.Equal("${LAN_RANGES:?}", At(yaml, "services", "traefik", "environment", "LAN_RANGES").ToString());
        Assert.Contains("(env \"LAN_RANGES\")", At(yaml, "configs", "traefik-middlewares.yml", "content").ToString(), StringComparison.Ordinal);
        Assert.Contains("X-Gate-Key: \"${TRAEFIK_CONFIG_KEY:?}\"", At(yaml, "configs", "traefik.yml", "content").ToString(), StringComparison.Ordinal);
        Assert.Contains("kill -TERM \"$$child\"", At(yaml, "configs", "traefik-run.sh", "content").ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Hostname", "gate")]
    [InlineData("Hostname", "gate.example.com`) || Host(`x")]
    [InlineData("Version", "1 2")]
    [InlineData("EnrollKey", "sudo cscli console enroll abc")]
    [InlineData("EdgeNetwork", "nope")]
    [InlineData("EdgeNetwork", "closed")]
    [InlineData("EdgeNetwork", "bridge")]
    [InlineData("EdgeAddress", "192.0.3.26")]
    [InlineData("EdgeAddress", "192.0.2.1")]
    [InlineData("EdgeAddress", "192.0.2.255")]
    [InlineData("EdgeAddress", "192.0.2.9")]
    [InlineData("EdgeAddress", "fd00::1")]
    [InlineData("HttpPort", "443")]
    [InlineData("HttpsPort", "70000")]
    [InlineData("GateAddress", "")]
    [InlineData("GateAddress", "0.0.0.0")]
    [InlineData("GateAddress", "fd00::1")]
    [InlineData("GatePort", "443")]
    [InlineData("GatePort", "")]
    [InlineData("LanRanges", "")]
    [InlineData("LanRanges", "192.0.2.7")]
    [InlineData("LanRanges", "0.0.0.0/0")]
    public void Wrong_values_are_refused(string field, string value)
    {
        var options = Options(o => o.EdgeNetwork = field == "EdgeAddress" ? "ext_net" : null);
        typeof(GateOptions).GetProperty(field)!.SetValue(options, value);
        var problem = Assert.Single(GateSetup.Problems(options, Networks, field == "EdgeAddress" ? Lan : null));
        Assert.Equal(field == "HttpPort" ? "HttpsPort" : field, problem.Field);
    }

    [Fact]
    public void A_fixed_address_needs_an_existing_network_and_networks_need_the_engine()
    {
        Assert.Equal("EdgeAddress", Assert.Single(GateSetup.Problems(Options(o => o.EdgeAddress = "192.0.2.26"), Networks)).Field);
        Assert.Equal("Networks", Assert.Single(GateSetup.Problems(Options(o => o.Networks = ["external_web"]), networks: null)).Field);
        Assert.Equal("Networks", Assert.Single(GateSetup.Problems(Options(o => o.Networks = ["gone"]), Networks)).Field);
        Assert.Empty(GateSetup.Problems(Options(), networks: null));
    }
}
