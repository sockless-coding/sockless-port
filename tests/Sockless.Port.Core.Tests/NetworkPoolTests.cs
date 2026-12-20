using System.Net;
using System.Text.Json.Nodes;
using Sockless.Port.Docker;
using Sockless.Port.Docker.Models;
using Sockless.Port.Engines;
using Sockless.Port.Networks;
using Sockless.Port.Stacks;

namespace Sockless.Port.Core.Tests;

/// <summary>Address ranges for new networks, and what a deploy adds to a stack's file for them.</summary>
public sealed class NetworkPoolTests
{
    private static NetworkPool Pool(string ranges, int size)
    {
        var (pool, errors) = NetworkPool.Parse(ranges, size);
        Assert.Empty(errors);
        return pool!;
    }

    private static NetworkSummary Network(string name, string? subnet, Dictionary<string, string>? labels = null) => new()
    {
        Id = name,
        Name = name,
        Driver = "bridge",
        Labels = labels,
        Ipam = new NetworkIpam { Config = subnet is null ? [] : [new NetworkIpamConfig { Subnet = subnet }] },
    };

    private static EngineConnection Connection(NetworkPool? pool)
    {
        var connection = new EngineConnection(1, "local", new UnixSocketAddress("/fake.sock"), EndpointKind.Local);
        connection.SetNetworkPool(pool);
        return connection;
    }

    [Fact]
    public void Ranges_are_read_one_per_line_or_separated()
    {
        var pool = Pool("10.200.0.0/16\r\n 192.168.128.0/20, 172.30.0.0/24", 26);

        Assert.Equal("10.200.0.0/16\n192.168.128.0/20\n172.30.0.0/24", pool.RangesText);
        Assert.Equal(1024 + 64 + 4, pool.Networks);
        Assert.Equal(253, NetworkPool.Containers(24));
        Assert.Equal((null, 0), (NetworkPool.Parse(" \n", 24).Pool, NetworkPool.Parse(" \n", 24).Errors.Count));
    }

    [Theory]
    [InlineData("10.200.0.0", 24, "Ranges", "prefix length")]
    [InlineData("10.200.0.1/16", 24, "Ranges", "10.200.0.0/16")]
    [InlineData("fd00::/48", 24, "Ranges", "IPv6")]
    [InlineData("10.0.0.0/8\n10.1.0.0/16", 24, "Ranges", "overlaps 10.0.0.0/8")]
    [InlineData("0.0.0.0/0", 24, "Ranges", "too large")]
    [InlineData("10.200.0.0/25", 24, "Size", "doesn't fit in 10.200.0.0/25")]
    [InlineData("10.200.0.0/16", 30, "Size", "/29")]
    public void Wrong_ranges_say_what_is_wrong(string ranges, int size, string field, string message)
    {
        var (pool, errors) = NetworkPool.Parse(ranges, size);

        Assert.Null(pool);
        var error = Assert.Single(errors);
        Assert.Equal(field, error.Field);
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "10.200.0.0/24")]
    [InlineData("10.200.0.0/24", "10.200.1.0/24")]
    [InlineData("10.200.1.0/24", "10.200.0.0/24")]
    // In the way: a larger network, a smaller one inside a block, one around everything before.
    [InlineData("10.200.0.0/22", "10.200.4.0/24")]
    [InlineData("10.200.0.64/26 10.200.1.128/25", "10.200.2.0/24")]
    [InlineData("10.200.0.0/17 10.200.3.0/24 10.200.128.0/24", "10.200.129.0/24")]
    [InlineData("10.200.0.0/16", "192.168.200.0/24")]
    [InlineData("10.0.0.0/8 192.168.200.0/24", null)]
    [InlineData("fd00::/64 172.17.0.0/16", "10.200.0.0/24")]
    public void The_first_free_block_is_chosen(string used, string? expected) =>
        Assert.Equal(expected, Pool("10.200.0.0/16 192.168.200.0/24", 24)
            .FirstFree([.. used.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(u => IPNetwork.Parse(u))])?.ToString());

    [Fact]
    public void Reserved_subnets_arent_given_twice_until_released()
    {
        var subnets = new NetworkSubnets();
        var connection = Connection(Pool("10.200.0.0/23", 24));

        var first = subnets.Reserve(connection, [])!;
        using var second = subnets.Reserve(connection, [])!;
        Assert.Equal(["10.200.0.0/24", "10.200.1.0/24"], [first.Subnets[0].ToString(), second.Subnets[0].ToString()]);
        Assert.Contains("No /24 is free", Assert.Throws<SubnetsExhaustedException>(() => subnets.Reserve(connection, [])).Message, StringComparison.Ordinal);

        first.Dispose();
        using var again = subnets.Reserve(connection, [])!;
        Assert.Equal("10.200.0.0/24", again.Subnets[0].ToString());
        Assert.Null(subnets.Reserve(Connection(null), []));
    }

    [Fact]
    public void Only_a_stacks_own_bridge_networks_without_addresses_get_a_subnet()
    {
        var declared = JsonNode.Parse("""
            {
              "default": {"name": "shop_default", "ipam": {}},
              "kept": {"name": "shop_kept", "ipam": {}, "driver": "bridge"},
              "old": {"name": "shop_old", "ipam": {}},
              "set": {"name": "shop_set", "ipam": {"config": [{"subnet": "10.1.0.0/24"}]}},
              "lan": {"name": "shop_lan", "driver": "macvlan", "ipam": {}},
              "six": {"name": "shop_six", "enable_ipv4": false, "ipam": {}},
              "proxy": {"name": "proxy", "external": true, "ipam": {}}
            }
            """)!.AsObject();
        NetworkSummary[] live =
        [
            Network("shop_kept", "10.200.7.0/24", new() { [StackSubnets.Label] = "10.200.7.0/24" }),
            Network("shop_old", "172.18.0.0/16"),
        ];

        var (kept, missing) = StackSubnets.Split(declared, live, choose: true);
        Assert.Equal([("kept", "10.200.7.0/24")], kept);
        Assert.Equal([("default", "shop_default")], missing);

        // Without ranges, what was chosen before stays: Compose would make the network again otherwise.
        (kept, missing) = StackSubnets.Split(declared, live, choose: false);
        Assert.Single(kept);
        Assert.Empty(missing);

        Assert.Equal("""{"networks":{"kept":{"ipam":{"config":[{"subnet":"10.200.7.0/24"}]},"labels":{"sockless-port.subnet":"10.200.7.0/24"}}}}""", StackSubnets.Render(kept));
    }
}
