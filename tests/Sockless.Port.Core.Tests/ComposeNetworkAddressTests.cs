using Sockless.Port.Docker.Models;
using Sockless.Port.Stacks;

namespace Sockless.Port.Core.Tests;

/// <summary>Writing a network's addresses into a compose file, in every form its declaration can have.</summary>
public sealed class ComposeNetworkAddressTests
{
    private const string Services = "services:\n  web:\n    image: nginx # kept\n";

    private static NetworkSummary Network(string key) => new()
    {
        Id = "n1",
        Name = $"shop_{key}",
        Labels = new Dictionary<string, string> { ["com.docker.compose.project"] = "shop", ["com.docker.compose.network"] = key },
    };

    private static string Set(string networks, string key = "backend", params NetworkIpamConfig[] configs) =>
        ComposeNetworkAddresses.Set(Services + networks, "shop", Network(key), configs.Length > 0 ? configs : [new() { Subnet = "10.200.1.0/24" }]);

    private const string Block = "ipam:\n      config:\n        - subnet: 10.200.1.0/24\n";
    private const string Inline = "ipam: {config: [{subnet: \"10.200.1.0/24\"}]}";

    [Theory]
    [InlineData("networks:\n  backend:\n", "networks:\n  backend: {" + Inline + "}\n")]
    [InlineData("networks:\n  backend: # ours\n  other:\n", "networks:\n  backend: {" + Inline + "} # ours\n  other:\n")]
    [InlineData("networks:\n  backend: null\n", "networks:\n  backend: {" + Inline + "}\n")]
    [InlineData("networks:\n  backend: {}\n", "networks:\n  backend: {" + Inline + "}\n")]
    [InlineData("networks:\n  backend: {driver: bridge}\n", "networks:\n  backend: {driver: bridge, " + Inline + "}\n")]
    [InlineData("networks: {backend: {internal: true}}\n", "networks: {backend: {internal: true, " + Inline + "}}\n")]
    [InlineData("networks:\n  backend:\n    driver: bridge # why\n", "networks:\n  backend:\n    " + Block + "    driver: bridge # why\n")]
    // Addresses that were there are replaced, and what's around them stays.
    [InlineData("networks:\n  backend:\n    driver: bridge\n    ipam:\n      driver: default\n      config:\n        - subnet: 172.20.0.0/16\n          gateway: 172.20.0.9\n    # next\n    internal: true\n",
        "networks:\n  backend:\n    driver: bridge\n    " + Block + "    # next\n    internal: true\n")]
    [InlineData("networks:\n  backend:\n    ipam:\n      config:\n      - subnet: 172.20.0.0/16\n\n  other: {}\n", "networks:\n  backend:\n    " + Block + "\n  other: {}\n")]
    [InlineData("networks:\n  backend:\n    ipam:\n      config: [{subnet: 172.20.0.0/16}]", "networks:\n  backend:\n    " + Block)]
    [InlineData("networks:\n  backend: {ipam: {config: [{subnet: 172.20.0.0/16}]}, internal: true}\n", "networks:\n  backend: {" + Inline + ", internal: true}\n")]
    public void Addresses_are_written_in_place(string before, string after) => Assert.Equal(Services + after, Set(before));

    [Theory]
    [InlineData("", "networks:\n  default:\n    " + Block)]
    [InlineData("networks:\n  backend:\n    internal: true\n", "networks:\n  default:\n    " + Block + "  backend:\n    internal: true\n")]
    [InlineData("networks: {backend: {}}\n", "networks: {backend: {}, default: {" + Inline + "}}\n")]
    public void The_default_network_is_declared_for_it(string before, string after) => Assert.Equal(Services + after, Set(before, "default"));

    [Fact]
    public void Every_address_is_written() =>
        Assert.Equal(Services + "networks:\n  backend:\n    ipam:\n      config:\n        - subnet: 10.200.1.0/24\n          ip_range: 10.200.1.128/25\n          gateway: 10.200.1.9\n"
                     + "        - subnet: \"fd00:1::/64\"\n    internal: true\n",
            Set("networks:\n  backend:\n    internal: true\n", "backend",
                new() { Subnet = "10.200.1.0/24", IpRange = "10.200.1.128/25", Gateway = "10.200.1.9" }, new() { Subnet = "fd00:1::/64" }));

    [Theory]
    [InlineData("networks:\n  backend:\n    ipam:\n      config:\n        - subnet: 172.20.0.0/16\n          aux_addresses: {router: 172.20.0.5}\n", "would lose")]
    [InlineData("networks:\n  backend:\n    ipam:\n      driver: custom\n", "would lose")]
    [InlineData("x-net: &net\n  internal: true\nnetworks:\n  backend: *net\n", "by hand")]
    [InlineData("x-net: &net\n  internal: true\nnetworks:\n  backend:\n    <<: *net\n", "by hand")]
    [InlineData("networks:\n  backend: &net\n    internal: true\n  other: *net\n", "by hand")]
    [InlineData("networks:\n  other: {}\n", "doesn't declare")]
    public void What_cant_be_changed_in_place_is_refused(string networks, string message) =>
        Assert.Contains(message, Assert.Throws<ComposeEditException>(() => Set(networks)).Message, StringComparison.Ordinal);
}
